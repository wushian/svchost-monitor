# Svchost Monitor

A .NET 8 Windows Service that polls a target process by name, kills every instance whose
**working set** exceeds a configured threshold, then sends a Telegram alert and writes to a
daily rolling log file.

> ⚠ **Read [Known Limitations](#known-limitations) before pointing this at `svchost`.**
> Killing the wrong `svchost` can bugcheck the machine. A protected-service guard is enabled
> by default, but the list is a starting point — run with `DryRun=true` first.

## What it actually does

Every `CheckIntervalSeconds` the worker runs one pass:

1. Query WMI once for a PID → hosted-service map (skipped if the guard is disabled)
2. `Process.GetProcessesByName(ProcessName)` — name only, no `.exe`, no path or user filter
3. For each instance, compare `WorkingSet64` against `MemThresholdGb`
4. Over the limit, but hosting a service in `ProtectedServices` → log a warning and **skip**
5. Otherwise → `Kill()`, then `WaitForExit(3000)`; a process that does not exit within 3 s is
   logged as an error and *not* reported as killed
6. If the pass killed ≥ 1 process → one Telegram message listing all of them
7. Sleep, repeat

With `DryRun=true`, step 5 is skipped entirely: over-limit processes are logged and still
reported via Telegram (tagged `[DryRun]`), but nothing is killed.

If a pass throws, the exception is logged and the loop continues. A pass that kills nothing
sends nothing. **If the WMI lookup fails while the guard is enabled, the whole pass is
skipped** — the tool refuses to kill blind rather than risk killing a critical service.

### Data flow

```
sys.ini  <  env vars  <  CLI args      (read once at startup into IOptions<T>)
              │
              ▼
Worker.ExecuteAsync                    one pass at startup, then every CheckIntervalSeconds
              │
              ▼
ProcessMonitor.KillOverLimit
              │
              ▼
ServiceHostLookup.GetServicesByPid ──failed──▶ ERR log, whole pass skipped
WMI Win32_Service: PID → services              (not queried if ProtectedServices is empty)
              │ ok
              ▼
Process.GetProcessesByName             then, for each instance:
              │
              ▼
WorkingSet64 over threshold? ──no────▶ ignored
              │ yes
              ▼
hosts a protected service? ──yes─────▶ WRN log only, skipped (no Telegram)
              │ no
              ▼
DryRun? ──yes────────────────────────▶ WRN log, added to the report, no Kill() ──┐
              │ no                                                               │
              ▼                                                                  │
Kill() + WaitForExit(3 s) ──failed───▶ ERR log only (no Telegram)                │
              │ exited                                                           │
              ▼                                                                  │
List<KilledProcessInfo> ◀────────────────────────────────────────────────────────┘
              │ at least one entry
              ▼
TelegramNotifier.SendAsync             POST api.telegram.org, MarkdownV2
                                       HTTP 400 → one plain-text resend; otherwise no retry

Every log line goes to Serilog: console + logs\monitor-YYYYMMDD.log (rolls daily, keeps 30)
```

## Project Structure

| File | Responsibility |
|------|----------------|
| `Program.cs` | Serilog bootstrap, `--test` short-circuit path, generic host + `UseWindowsService`, config chain, startup validation of `[Monitor]` |
| `Worker.cs` | `BackgroundService` polling loop; catches per-cycle exceptions, calls monitor + notifier |
| `ProcessMonitor.cs` | Enumerates processes by name, applies the protected-service guard, compares `WorkingSet64`, kills, returns what was killed |
| `ServiceHostLookup.cs` | One WMI `Win32_Service` query → PID-to-hosted-service-names map |
| `TelegramNotifier.cs` | Builds the MarkdownV2 alert with escaping, resolves host IP, POSTs to the Telegram Bot API, falls back to plain text on 400 |
| `Models.cs` | `MonitorOptions`, `TelegramOptions`, `KilledProcessInfo` record |
| `sys.ini.example` | Tracked configuration template |
| `sys.ini` | Real local configuration — **gitignored**; if it exists it is copied to the build output, never to publish output |
| `install_service.bat` | Admin-only: create `sys.ini` from the template if missing, `sc create` the service as `LocalSystem`, auto-start, set failure recovery, then `net start` |
| `uninstall_service.bat` | Admin-only: `net stop` + `sc delete` |
| `SvchostMonitor.csproj` | `net8.0-windows`, Worker SDK, nullable + implicit usings enabled; keeps `sys.ini` out of publish output |
| `SvchostMonitor.sln` | Visual Studio solution containing the one project |
| `Properties/PublishProfiles/FolderProfile.pubxml` | Visual Studio folder-publish profile; not used by the release workflow |
| `.github/workflows/release.yml` | Tag-triggered build + GitHub Release with one portable zip |

## Requirements

- Windows 10 / 11 or Windows Server 2019+
- **Build:** .NET 8 SDK or newer. Verified 2026-12-30: `dotnet build` → 0 warnings, 0 errors on a
  machine whose newest SDK is 10.0.405 (there is no `global.json`, so the newest installed SDK is
  used). The release workflow installs the 8.0.x SDK
- **Run:** the plain **.NET 8 Runtime** (`Microsoft.NETCore.App` 8.0, verified in the generated
  `runtimeconfig.json`) on the target — the Desktop Runtime is not needed.
  The release zip requires it; the only way to run without it is a self-contained build you
  [make yourself](#self-contained-variant-optional)
- Administrator privileges to install the service
- The WMI service (`Winmgmt`) must be running — the protected-service guard queries
  `Win32_Service` through it

## Configuration

`sys.ini` is **not tracked in git** — it holds real credentials. The tracked template is
`sys.ini.example`; copy it to `sys.ini` and fill it in, or supply secrets via environment
variables (see below). `install_service.bat` makes that copy for you if `sys.ini` is missing.

`sys.ini` must sit **next to the executable** — it is resolved from `AppContext.BaseDirectory`,
not the working directory. It is loaded with `optional: false`, so **a missing `sys.ini` throws
at startup and the service will not start.**

```ini
[Monitor]
; Process name WITHOUT .exe
ProcessName=svchost
; Working-set ceiling in GB; strictly greater than this is killed
MemThresholdGb=2.0
; Seconds between passes
CheckIntervalSeconds=300
; Free-text label shown in the Telegram alert; omitted from the message when blank
Remark=
; true = log and notify what would be killed, but kill nothing.
; The template ships with true; set to false to really kill
DryRun=true
; Comma-separated service names; a process hosting any of them is never killed.
; Empty disables the guard. See sys.ini.example for the full default list.
ProtectedServices=DcomLaunch,RPCSS,LSM,...

[Telegram]
BotToken=YOUR_BOT_TOKEN_HERE
ChatId=YOUR_CHAT_ID_HERE
```

### Validation

The `[Monitor]` values are checked at startup, before the first pass:

| Key | Allowed |
|-----|---------|
| `ProcessName` | not empty or whitespace |
| `MemThresholdGb` | finite number greater than 0 |
| `CheckIntervalSeconds` | 1 to 2147483 |

An invalid value stops the service from starting: the log gets a `[FTL] Host terminated unexpectedly`
entry with a message naming the key and its allowed range, and the process exits with code 1.
Verified 2026-12-30 in console mode for each rule: no pass ran. `--test` does not run these checks.

### Keeping secrets out of the file

Environment variables outrank `sys.ini`, so the token never has to be written to disk:

```bat
setx Telegram__BotToken "123456:ABC..." /M
setx Telegram__ChatId   "-1001234567890" /M
```

(Double underscore is the .NET configuration separator; `/M` sets it machine-wide so the
`LocalSystem` service account sees it.)

- **Do not drop the `/M`.** The header of `sys.ini.example` shows `setx` without it, which sets a
  per-user variable that the `LocalSystem` service never sees.
- **Reboot after changing a machine-wide variable.** A plain service restart does not pick it up:
  Windows services inherit the Service Control Manager's environment, which is refreshed at reboot
  (known Windows behaviour, not verified here).

### The protected-service guard

`ProtectedServices` is matched case-insensitively against the services each PID hosts, resolved
through WMI. The default list has two tiers:

- **Bugcheck tier** — `DcomLaunch`, `RPCSS`, `LSM`, `BrokerInfrastructure`, `PlugPlay`, `Power`,
  `SamSs`. Killing these is a critical process death: instant bluescreen and reboot.
- **Degradation tier** — `LanmanServer`, `LanmanWorkstation`, `EventLog`, `Winmgmt`, `Schedule`,
  `CryptSvc`, `Dnscache`, `Dhcp`, `nsi`, `NlaSvc`, `ProfSvc`, `UserManager`, `gpsvc`, `Themes`,
  `AudioEndpointBuilder`. No bluescreen, but logon, networking, scheduling, or event logging
  break.

**This list is a starting point, not a complete one.** Which services share an `svchost` varies
by machine and Windows build. Run once with `DryRun=true` and read the `would kill (hosts: …)`
lines before trusting it.

`MemThresholdGb` is compared against **`Process.WorkingSet64`** — resident physical memory,
including pages shared with other processes. It is *not* private bytes and *not* commit size,
so it reads lower than the "Commit size" column and roughly matches Task Manager's "Memory
(active private working set)" only for processes with little sharing.

### Configuration priority (low → high)

```
sys.ini  <  Environment Variables  <  CLI Arguments
```

Values are bound **once at startup** into `IOptions<T>`. Although `sys.ini` is registered with
`reloadOnChange: true`, the worker captures `.Value` in its constructor, so **editing `sys.ini`
while the service runs has no effect** — restart it.

### Telegram setup

1. Create a bot via [@BotFather](https://t.me/BotFather) and copy the **Bot Token**
2. Get the **Chat ID** via [@userinfobot](https://t.me/userinfobot) (group chat IDs are negative)
3. Fill in `BotToken` and `ChatId`

If either is blank *or still the `YOUR_…` placeholder from `sys.ini.example`*, the notifier logs a
warning saying `N process(es) went unreported` and returns — the kill still happens.

## Download a release

Pushing a `v*` tag runs `.github/workflows/release.yml` (`windows-latest`, .NET 8 SDK) and publishes
a GitHub Release with one zip, `SvchostMonitor-<version>-portable.zip`. It is a framework-dependent
build: **the target machine must have the .NET 8 Runtime installed.**

The zip (~1.2 MB) contains:

- `SvchostMonitor.exe` with its DLLs, `.deps.json`, `.runtimeconfig.json`, `.pdb`, and a `runtimes\`
  subfolder — the exe does not run without them, so keep the whole folder together
- `sys.ini.example`
- `install_service.bat` and `uninstall_service.bat`

It does not contain `sys.ini` — the workflow fails if one is present — so:

- On a fresh install, `install_service.bat` creates `sys.ini` from the template (see
  [Step 2](#step-2--configure-sysini)).
- Unzipping an upgrade over an existing install keeps your `sys.ini`. Stop the service first
  (`net stop ProcessMemMonitor`), because Windows locks a running exe, then start it again.

> **v0.1.0 and v0.1.1 use the old layout**: two zips each, `SvchostMonitor-<version>-win-x64.zip`
> (framework-dependent) and `SvchostMonitor-<version>-win-x64-self-contained.zip` (single exe, no
> runtime needed). v0.1.2 is the first release with the single portable zip.

Verified 2026-12-30 by downloading `SvchostMonitor-0.1.2-portable.zip` (1,224,027 bytes, 50 files):
it has the files listed above and no `sys.ini`, the exe reports version `0.1.2`, and it starts in
console mode with `DryRun=true` once the template is copied to `sys.ini`. Not executed anywhere yet:
`install_service.bat` with admin rights (`sc create`, `sc failure`).

Running the workflow manually from a branch (`workflow_dispatch`) only uploads a workflow artifact;
it creates no Release (verified 2026-12-30). There is no CI on ordinary pushes or pull requests — the
build is only checked when a tag is pushed.

## Build

This is the command the release workflow uses (which also passes `--no-restore` and
`-p:Version=…`). The output needs the .NET 8 Runtime on the target:

```bat
dotnet publish SvchostMonitor.csproj -c Release -o publish
```

Verified 2026-12-30: 0 warnings, 0 errors, 48 files including the `runtimes\` subfolder. Copy the
whole folder. The two `.bat` files are not part of the publish output; the workflow adds them to the
zip, and after a local publish you copy them from the repo root.

A publish never includes your real `sys.ini`, only `sys.ini.example`. Verified 2026-12-30 by
publishing into an empty folder with a `sys.ini` present in the project folder. Publishing does not
delete old files, though: a `publish\` folder left from before this change can still hold a
`sys.ini`, so check it before handing the folder out. `dotnet build` and `dotnet run` still copy
`sys.ini` to `bin\`.

### Self-contained variant (optional)

For a machine where the .NET 8 Runtime cannot be installed, build a single-file exe that carries the
runtime. The releases do not include this variant. Empty `publish\` first if it holds a portable
build, so the two do not mix:

```bat
dotnet publish SvchostMonitor.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

`publish\` then contains `SvchostMonitor.exe` (~67 MB), `SvchostMonitor.pdb`, and
`sys.ini.example`. Without `-p:PublishSingleFile=true`, the same command emits **225 files /
~73 MB**, and you must copy the whole folder. (The 225-file figure is from an earlier
build, not re-checked.)

## Installation

### Step 1 — Deploy

Unzip a release, or copy the **whole** folder of a local publish, to a folder on the target machine,
e.g. `C:\Tools\SvchostMonitor\`:

| File | Source | Notes |
|------|--------|-------|
| `SvchostMonitor.exe`, its DLLs and `.json` files, `runtimes\` | release zip or `publish\` | Keep them together; the exe alone does not run. Needs the .NET 8 Runtime |
| `sys.ini.example` | release zip or `publish\` | Template that `install_service.bat` copies |
| `install_service.bat`, `uninstall_service.bat` | release zip or repo root | **Not produced by `dotnet publish`** — after a local publish, copy them from the repo |
| `sys.ini` | created in Step 2 | Must be beside the exe; not in git or in the zip |

Pick a folder the `LocalSystem` account can write to — the service creates a `logs\`
subdirectory next to the exe. Serilog's file sink fails silently if it cannot, so under
`C:\Program Files\` you get a running service with no log file.

### Step 2 — Configure `sys.ini`

Copy `sys.ini.example` to `sys.ini` and fill in `BotToken`, `ChatId`, and the `Monitor` values
for this machine. The template ships with `DryRun=true`; **leave it that way for the first run.**

If you skip the copy, `install_service.bat` creates `sys.ini` from the template when it is missing;
it never overwrites an existing one. The created file still holds the Telegram placeholders, so no
alert is sent until you edit it and restart the service (or supply them via environment variables).

### Step 3 — Test Telegram (recommended)

```bat
SvchostMonitor.exe --test
```

This sends **one dummy alert** and exits — it does not enumerate or kill anything. The payload
is hard-coded as `PID 9999 | 2.55 GB`. With `DryRun=false` the success line says
`1 process(es) KILLED`; that is the fixed test payload, not a real kill.

```
11:08:44 [INF] Sending test Telegram notification …
11:08:46 [INF] Telegram notification sent (1 process(es) KILLED)
```

With `DryRun=true` in `sys.ini` (the template's setting) the line ends
`(1 process(es) WOULD KILL (DryRun))` instead, and the alert title carries `[DryRun]`.

**Read the log line, not the exit code.** `--test` exits with code 0 even when Telegram is
unconfigured or the POST fails. The exception is a missing `sys.ini`: `--test` requires the file and
throws without it. Before the first install, copy it manually as in Step 2.

### Step 4 — Install as a Windows Service

Run `install_service.bat` **as Administrator**. It verifies the exe is present, creates
`sys.ini` from `sys.ini.example` if it is missing (and stops with an error if neither exists),
deletes any existing `ProcessMemMonitor` service, creates a new one, sets its recovery options, and
starts it.

> ⚠ **The service starts immediately with whatever `sys.ini` currently says.** With the shipped
> template that is a dry run: nothing is killed. An existing `sys.ini` with `DryRun=false` starts
> killing the moment installation finishes.

Once the `would kill` lines in the log show the right targets, set `DryRun=false` in `sys.ini` and
restart the service.

```
Service name : ProcessMemMonitor
Display name : Process Memory Monitor
Start type   : Automatic
Log on as    : LocalSystem
```

`LocalSystem` is required to kill `svchost.exe` instances owned by `SYSTEM`.

Recovery is set with `sc failure`: restart after 60 s on the first and second failure, no action on
the third; the failure count resets after one day without failures. A bad config therefore cannot
restart-loop forever.

### Step 5 — Verify

```bat
sc query ProcessMemMonitor
type logs\monitor-%date:~0,4%%date:~5,2%%date:~8,2%.log
```

Expected first lines:

```
2026-12-30 11:01:11 [INF] ========== Process Memory Monitor starting ==========
2026-12-30 11:01:11 [INF] Worker started — Process=svchost Threshold=2 GB Interval=300 s DryRun=true ProtectedServices=DcomLaunch, RPCSS, LSM, …
2026-12-30 11:01:12 [INF] Application started. Press Ctrl+C to shut down.
```

The `ProtectedServices` list is shortened here; the real line prints every name. The first pass runs
immediately at startup, before the first sleep, so its `[WRN]` lines can appear before
`Application started`.

## Uninstall

```bat
uninstall_service.bat
```

Stops and removes the service. The executable, `sys.ini`, and `logs\` are left in place.

## Reconfigure

Edit `sys.ini`, then restart — config is not hot-reloaded:

```bat
net stop ProcessMemMonitor & net start ProcessMemMonitor
```

To override via startup arguments instead:

```bat
sc config ProcessMemMonitor binPath= "\"C:\Tools\SvchostMonitor\SvchostMonitor.exe\" --Monitor:MemThresholdGb 3.0"
net stop ProcessMemMonitor & net start ProcessMemMonitor
```

## CLI argument override

```bat
SvchostMonitor.exe --Monitor:ProcessName notepad --Monitor:MemThresholdGb 0.5 --Monitor:CheckIntervalSeconds 60
```

Running the exe directly (not as a service) runs the same loop in the console until Ctrl+C.

Dry run against the real target — safe, kills nothing, prints which services each candidate
hosts:

```bat
SvchostMonitor.exe --Monitor:MemThresholdGb 0.001 --Monitor:DryRun true
```

## Log file

`logs\monitor-YYYYMMDD.log`, beside the executable. Rolls daily, keeps 30 files. Minimum level
is `Information`, so the per-pass `Found N instance(s)` line (logged at `Debug`) never appears.

```
2026-05-15 10:00:00 [WRN] svchost PID=1408 WorkingSet=2.50 GB is over the limit but hosts protected service(s) DcomLaunch, PlugPlay — NOT killing
2026-05-15 10:00:00 [WRN] svchost PID=1234 WorkingSet=2.31 GB > 2 GB threshold — killing (hosts: DiagTrack)
2026-05-15 10:00:00 [INF] svchost PID=1234 killed successfully
2026-05-15 10:00:01 [INF] Telegram notification sent (1 process(es) KILLED)
```

## Telegram alert example

```
🚨 Process Memory Alert
🖥 Host: DESKTOP-ABC123
📡 IP:   192.168.1.50
🕐 Time: 2026-05-15 10:00:00 +08:00
📋 Process: svchost
📝 Remark: 產線A機台

• PID 1234 | 2.31 GB → KILLED
```

With `DryRun=true` the title reads `Process Memory Alert [DryRun]` and each line ends
`→ WOULD KILL (DryRun)`.

The message is sent as `MarkdownV2` with every interpolated value escaped, so a `Remark`
containing `_ * [ ] ( ) \` or a Windows path is safe. If Telegram still rejects the formatting
with a 400, the notifier immediately resends the same content as unformatted plain text — a
formatting problem must never cost you the alert.

### Host IP detection

1. Open a UDP socket toward `8.8.8.8:80` (no packet is sent) and read the local endpoint the OS
   picked — this yields the interface used for outbound traffic on multi-NIC machines
2. Fallback: first non-loopback IPv4 from `Dns.GetHostAddresses()`
3. Final fallback: `unknown`

Note this reports the **outbound-route** IP, which on a machine behind a VPN is the VPN
adapter's address, not the LAN address.

## Known Limitations

- **The protected-service list is not exhaustive.** It covers the services that bugcheck or
  cripple a standard Windows install, but service-to-`svchost` grouping varies by machine and
  build, and third-party services are not covered at all. `DryRun=true` is the only way to see
  the real grouping on a given host.
- **Processes match by name only.** Any process named `svchost` anywhere on disk — including
  one dropped in a user-writable directory — is a candidate. There is no path or signature
  check.
- **A process hosting no service at all is never protected.** The guard only knows about
  services; a non-service process that happens to share the name is killed on sight.
- **`DryRun` defaults to `false` when the key is missing.** Only the template ships with `true`; the
  C# default is still `false`, so a `sys.ini` that omits `DryRun` kills for real.
- **Config is not hot-reloaded** despite `reloadOnChange: true`; `IOptions<T>` binds once at
  startup. Restart the service after editing `sys.ini`.
- **No retry on the Telegram POST.** A transient failure (timeout, 429, 5xx) loses that alert —
  logged, never resent. The plain-text fallback covers *formatting* rejections (400) only.
- **An empty, placeholder, or wrong `BotToken`/`ChatId` is visible only in the log** — processes are
  still killed. Blank or `YOUR_…` values log a warning; wrong ones log the Telegram API error.
- **An over-limit process that is protected is never reported to Telegram.** It produces a WRN log
  line every pass and nothing else, so a leaking critical `svchost` — the case you most want to hear
  about — is visible only in the log file. The same goes for a `Kill()` that fails (access denied,
  or no exit within 3 s): ERR in the log each pass, no alert.
- **DryRun re-reports every pass.** The same over-limit processes are re-sent to Telegram every
  `CheckIntervalSeconds` for as long as they stay over the threshold.
- **Very long reports can be rejected.** Telegram limits a message to 4096 characters. If a pass
  reports enough processes to exceed that, both the MarkdownV2 send and the plain-text fallback get
  a 400 and the alert is lost (inferred, not tested).
- **Killed services are not restarted by this tool.** Whether a service hosted in the killed
  `svchost` comes back depends on that service's own recovery settings in the Service Control
  Manager (inferred — a real kill has not been executed here).
- **WMI is queried every pass.** On a machine with ~100 `svchost` instances this is one extra
  round trip per `CheckIntervalSeconds` — negligible at the 300 s default, wasteful if you set
  the interval to a few seconds.
- **Console output is garbled on non-UTF-8 consoles.** Log messages contain `—` and `…`; verified on
  a cp950 (Traditional Chinese) console, they print as `�X`. The log file is unaffected.
- **`dotnet list package --vulnerable --include-transitive` flags transitive `System.Text.Json`
  8.0.0** (GHSA-hh2w-p6rv-4g7w and GHSA-8g4q-xg66-9fp4, both High). Both concern deserializing
  untrusted JSON; this program only serializes its own payload. The pinned `8.0.0` package versions
  are what pull it in.
- **No tests.** The repository contains no test project.
- **Service installation and the real kill path are unverified here.** Verified 2026-12-30: the
  Debug build in console mode with `--Monitor:DryRun true --Monitor:MemThresholdGb 0.05` and Telegram
  disabled, on a machine with 101 `svchost` instances. The WMI map covered all of them, the instance
  hosting `BrokerInfrastructure, DcomLaunch, PlugPlay, Power` was skipped by the guard, and 3 others
  were listed as "would kill". Still **not** executed: `sc create` installation, the
  `sc failure` recovery settings, a real `Kill()`, and a live Telegram delivery in this pass.
  The `sys.ini` creation step of `install_service.bat` was tested on its own, without the `sc`
  commands.
