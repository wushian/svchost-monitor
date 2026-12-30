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
4. Over the limit, but hosting a service in `ProtectedServices` → log a warning, **do not kill**,
   report as `PROTECTED`
5. Otherwise → `Kill()`, then `WaitForExit(3000)`; report as `KILLED`. If the kill throws or the
   process does not exit within 3 s → log an error and report as `KILL FAILED` with the reason
6. Pick what to notify: a kill always; anything else the first time it is seen, then again only
   every `RepeatAlertMinutes` (see [Repeated alerts](#repeated-alerts))
7. If anything is left → one Telegram alert listing all of it, split into several messages if long
8. Sleep, repeat

With `DryRun=true`, step 5 is skipped entirely: over-limit processes are logged and reported as
`WOULD KILL (DryRun)`, but nothing is killed.

If a pass throws, the exception is logged and the loop continues. A pass that finds nothing over the
limit sends nothing. **If the WMI lookup fails while the guard is enabled, the whole pass is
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
hosts a protected service? ──yes─────▶ WRN log, no Kill() ──── PROTECTED ────────┐
              │ no                                                               │
              ▼                                                                  │
DryRun? ──yes────────────────────────▶ WRN log, no Kill() ──── WOULD KILL ───────┤
              │ no                                                               │
              ▼                                                                  │
Kill() + WaitForExit(3 s) ──failed───▶ ERR log ─────────────── KILL FAILED ──────┤
              │ exited                                                           │
              ▼ KILLED                                                           │
List<ProcessReport> ◀────────────────────────────────────────────────────────────┘
              │
              ▼
AlertThrottle.SelectDue                KILLED always passes; the rest once per
              │                        RepeatAlertMinutes for each PID + outcome
              │ at least one entry
              ▼
TelegramNotifier.SendAsync             POST api.telegram.org, MarkdownV2, split if long
              │                        HTTP 400 → one plain-text resend; otherwise no retry
              │ every message delivered
              ▼
AlertThrottle.MarkNotified             after a failed send this is skipped, so everything
                                       except KILLED is sent again on the next pass

Every log line goes to Serilog: console + logs\monitor-YYYYMMDD.log (rolls daily, keeps 30)
```

## Project Structure

| File | Responsibility |
|------|----------------|
| `Program.cs` | Serilog bootstrap, `--test` short-circuit path, generic host + `UseWindowsService`, config chain, startup validation of `[Monitor]` |
| `Worker.cs` | `BackgroundService` polling loop; catches per-cycle exceptions, calls monitor → throttle → notifier |
| `ProcessMonitor.cs` | Enumerates processes by name, applies the protected-service guard, compares `WorkingSet64`, kills, returns a report for every over-limit process |
| `AlertThrottle.cs` | Decides which reports are due for notification; no clock or I/O of its own |
| `ServiceHostLookup.cs` | One WMI `Win32_Service` query → PID-to-hosted-service-names map |
| `TelegramNotifier.cs` | Builds the MarkdownV2 alert with escaping, splits long ones, resolves host IP, POSTs to the Telegram Bot API, falls back to plain text on 400 |
| `Models.cs` | `MonitorOptions` and its validation, `TelegramOptions`, `ProcessReport` record, `ProcessOutcome` enum |
| `sys.ini.example` | Tracked configuration template |
| `sys.ini` | Real local configuration — **gitignored**; if it exists it is copied to the build output, never to publish output |
| `install_service.bat` | Admin-only: create `sys.ini` from the template if missing, `sc create` the service as `LocalSystem`, auto-start, set failure recovery, then `net start` |
| `uninstall_service.bat` | Admin-only: `net stop` + `sc delete` |
| `SvchostMonitor.csproj` | `net8.0-windows`, Worker SDK, nullable + implicit usings enabled; keeps `sys.ini` out of publish output |
| `SvchostMonitor.sln` | Visual Studio solution: the program and its test project |
| `Properties/PublishProfiles/FolderProfile.pubxml` | Visual Studio folder-publish profile; not used by the release workflow |
| `.github/workflows/release.yml` | Tag-triggered tests + build + GitHub Release with one portable zip |
| `.github/workflows/ci.yml` | Build (warnings as errors) + tests on pushes to `master` and pull requests |
| `.github/dependabot.yml` | Weekly update PRs for NuGet packages and GitHub Actions; keeps the .NET packages on 8.x |
| `tests/SvchostMonitor.Tests/` | xUnit tests, see [Tests](#tests) |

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
; Minutes before a process that is still over the limit but was not killed is reported again;
; 0 = every pass
RepeatAlertMinutes=60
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
| `RepeatAlertMinutes` | 0 to 525600 (one year) |

An invalid value stops the service from starting: the log gets a `[FTL] Host terminated unexpectedly`
entry with a message naming the key and its allowed range, and the process exits with code 1.
Verified 2026-12-30 in console mode for each rule: no pass ran. `--test` does not run these checks.

### Repeated alerts

`RepeatAlertMinutes` (default 60, also when the key is missing) keeps a process that stays over the
limit from being sent to Telegram every pass. It applies to the three outcomes that can persist:
`WOULD KILL`, `PROTECTED`, and `KILL FAILED`. For each PID and outcome:

- The first occurrence is sent at once, then again only after `RepeatAlertMinutes` have passed since
  the last *successful* send. A failed send does not count, so it is tried again on the next pass.
- If a pass no longer reports it (the process exited or dropped below the threshold), it is
  forgotten. The next occurrence is sent at once.
- `0` turns this off: everything is sent every pass.

`KILLED` is never held back. The log file is not affected either: it gets a line for each over-limit
process on every pass. The state is in memory only, so restarting the service sends everything
again.

### Keeping secrets out of the file

Environment variables outrank `sys.ini`, so the token never has to be written to disk:

```bat
setx Telegram__BotToken "123456:ABC..." /M
setx Telegram__ChatId   "-1001234567890" /M
```

(Double underscore is the .NET configuration separator; `/M` sets it machine-wide so the
`LocalSystem` service account sees it.)

- **Do not drop the `/M`.** Without it `setx` sets a per-user variable that the `LocalSystem` service
  never sees.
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

Values are read **once at startup**; `sys.ini` is registered with `reloadOnChange: false` and not
watched. **Editing `sys.ini` while the service runs has no effect** — restart it.

### Telegram setup

1. Create a bot via [@BotFather](https://t.me/BotFather) and copy the **Bot Token**
2. Get the **Chat ID** via [@userinfobot](https://t.me/userinfobot) (group chat IDs are negative)
3. Fill in `BotToken` and `ChatId`

If either is blank *or still the `YOUR_…` placeholder from `sys.ini.example`*, the notifier logs a
warning saying `N process(es) went unreported` and returns — the kill still happens.

## Download a release

Pushing a `v*` tag runs `.github/workflows/release.yml` (`windows-latest`, .NET 8 SDK), which runs the
tests and, if they pass, publishes a GitHub Release with one zip,
`SvchostMonitor-<version>-portable.zip`. It is a framework-dependent build: **the target machine must
have the .NET 8 Runtime installed.**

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
it creates no Release (verified 2026-12-30, before the test step was added).

Pushes to `master` and pull requests run `.github/workflows/ci.yml`: restore, Release build with
warnings as errors, tests. It never creates a release. The commands of `ci.yml` and of the updated
`release.yml` were run locally on 2026-12-30; neither file has run on GitHub yet.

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

### Tests

```bat
dotnet test SvchostMonitor.sln
```

Verified 2026-12-30: 51 passed, 0 failed, 0 skipped. They cover MarkdownV2 escaping, message building
and splitting, parsing of `ProtectedServices`, validation of `[Monitor]`, and the alert throttle. They
use no network or WMI and kill nothing, so `ProcessMonitor`, `ServiceHostLookup`, the `Worker` loop,
and the actual Telegram POST are not covered.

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
`1 killed`; that is the fixed test payload, not a real kill.

```
11:08:44 [INF] Sending test Telegram notification …
11:08:46 [INF] Telegram notification sent (1 killed)
```

With `DryRun=true` in `sys.ini` (the template's setting) the line ends
`(1 would kill (DryRun))` instead, and the alert title carries `[DryRun]`.

| Exit code | Meaning |
|-----------|---------|
| 0 | Telegram accepted the alert |
| 2 | Not delivered: `sys.ini` is missing, Telegram is unconfigured or still has the placeholders, or the send failed. The log line says which |

Verified 2026-12-30: code 2 for placeholder values and for a missing `sys.ini`. A real delivery (0)
and a failed POST (2) were not run with this version. `--test` needs `sys.ini` even if the values come
from environment variables; before the first install, copy it manually as in Step 2.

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
2026-05-15 10:00:01 [INF] Telegram notification sent (1 killed, 1 protected)
```

## Telegram alert example

```
🚨 Process Memory Alert
🖥 Host: DESKTOP-ABC123
📡 IP:   192.168.1.50
🕐 Time: 2026-05-15 10:00:00 +08:00
📋 Process: svchost
📝 Remark: 產線A機台

• PID 1408 | 2.50 GB → PROTECTED, not killed (hosts: DcomLaunch, PlugPlay)
• PID 1234 | 2.31 GB → KILLED
• PID 5678 | 2.12 GB → KILL FAILED (did not exit within 3 s)
```

With `DryRun=true` the title reads `Process Memory Alert [DryRun]`, and processes that would have been
killed end with `→ WOULD KILL (DryRun)`. `hosts:` lists every service in the process, not only the
protected ones.

Telegram rejects messages over 4096 characters, so a long alert is split into messages of at most
3500. Each repeats the header and adds `(part 1/3)` to the title. Very long values are cut off with
`…`: `Remark` at 500 characters, a service list or failure reason at 600.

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
- **Config is not hot-reloaded.** Restart the service after editing `sys.ini`.
- **A failed `KILLED` alert is not sent again.** If the POST fails (timeout, 429, 5xx), the kill is
  only in the log: the process is gone, so the next pass has nothing to report. The other outcomes are
  sent again on the next pass. The plain-text fallback covers *formatting* rejections (400) only.
- **If one message of a split alert fails, the next pass resends the whole alert** except the kills,
  so some lines can arrive twice.
- **A process hovering around the threshold can alert more often than `RepeatAlertMinutes`.** Each
  pass below the threshold makes the program forget it. The same happens to every process when a pass
  is skipped because WMI failed.
- **An empty, placeholder, or wrong `BotToken`/`ChatId` is visible only in the log** — processes are
  still killed. Blank or `YOUR_…` values log a warning; wrong ones log the Telegram API error.
- **Killed services are not restarted by this tool.** Whether a service hosted in the killed
  `svchost` comes back depends on that service's own recovery settings in the Service Control
  Manager (inferred — a real kill has not been executed here).
- **WMI is queried every pass.** On a machine with ~100 `svchost` instances this is one extra
  round trip per `CheckIntervalSeconds` — negligible at the 300 s default, wasteful if you set
  the interval to a few seconds.
- **Running the exe switches its console to UTF-8** so that `—` and `…` print correctly. In a `cmd`
  window that code page may stay active after the program exits; `chcp 950` (or your usual code page)
  sets it back.
- **Service installation and the real kill path are unverified here.** Verified 2026-12-30: the
  Debug build in console mode with `--Monitor:DryRun true --Monitor:MemThresholdGb 0.05` and Telegram
  disabled, on a machine with 101 `svchost` instances. The WMI map covered all of them, the instance
  hosting `BrokerInfrastructure, DcomLaunch, PlugPlay, Power` was skipped by the guard, and 3 others
  were listed as "would kill". Still **not** executed: `sc create` installation, the
  `sc failure` recovery settings, a real `Kill()` (successful or failed), and a live Telegram delivery
  with this version.
  The `sys.ini` creation step of `install_service.bat` was tested on its own, without the `sc`
  commands.
