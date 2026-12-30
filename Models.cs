using Microsoft.Extensions.Options;

namespace SvchostMonitor;

/// <summary>What a monitoring pass did with a process that was over the limit.</summary>
public enum ProcessOutcome
{
    /// <summary>Killed, and confirmed to have exited.</summary>
    Killed,

    /// <summary>DryRun: would have been killed.</summary>
    WouldKill,

    /// <summary>Left alone because it hosts a protected service.</summary>
    ProtectedSkipped,

    /// <summary>The kill threw, or the process did not exit in time.</summary>
    KillFailed
}

/// <param name="Services">Names of all Windows services the process hosts. Empty if none, or if the guard is disabled.</param>
/// <param name="FailureReason">Set only for <see cref="ProcessOutcome.KillFailed"/>.</param>
public record ProcessReport(
    int Pid,
    double MemoryGb,
    ProcessOutcome Outcome,
    IReadOnlyList<string> Services,
    string? FailureReason = null);

public sealed class MonitorOptions
{
    public const string SectionName = "Monitor";

    public string ProcessName { get; set; } = "svchost";
    public double MemThresholdGb { get; set; } = 2.0;
    public int CheckIntervalSeconds { get; set; } = 300;
    public string Remark { get; set; } = string.Empty;

    /// <summary>
    /// Minutes before a process that is still over the limit and still not killed (DryRun,
    /// protected, or kill failed) is reported to Telegram again. 0 = report it every pass.
    /// </summary>
    public int RepeatAlertMinutes { get; set; } = 60;

    /// <summary>
    /// When true, over-limit processes are logged and reported but never killed.
    /// </summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// Comma-separated Windows service names. A process hosting any of these is never
    /// killed, regardless of memory use. Empty disables the guard entirely.
    /// </summary>
    public string ProtectedServices { get; set; } =
        // Tier 1 — killing these triggers CRITICAL_PROCESS_DIED (bugcheck + reboot)
        "DcomLaunch,RPCSS,LSM,BrokerInfrastructure,PlugPlay,Power,SamSs," +
        // Tier 2 — no bugcheck, but the machine is left badly degraded
        "LanmanServer,LanmanWorkstation,EventLog,Winmgmt,Schedule,CryptSvc," +
        "Dnscache,Dhcp,nsi,NlaSvc,ProfSvc,UserManager,gpsvc,Themes,AudioEndpointBuilder";

    public IReadOnlySet<string> ParseProtectedServices() =>
        ProtectedServices
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns one message per invalid value; empty when all are valid.</summary>
    public static IReadOnlyList<string> GetValidationFailures(MonitorOptions o)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(o.ProcessName))
            failures.Add("Monitor:ProcessName must not be empty");

        if (!double.IsFinite(o.MemThresholdGb) || o.MemThresholdGb <= 0)
            failures.Add("Monitor:MemThresholdGb must be a finite number greater than 0");

        // Upper bound: Task.Delay's limit of int.MaxValue milliseconds, in whole seconds
        if (o.CheckIntervalSeconds is < 1 or > 2_147_483)
            failures.Add("Monitor:CheckIntervalSeconds must be between 1 and 2147483");

        // Upper bound: one year. Anything longer is a typo rather than a reminder interval
        if (o.RepeatAlertMinutes is < 0 or > 525_600)
            failures.Add("Monitor:RepeatAlertMinutes must be between 0 and 525600");

        return failures;
    }
}

/// <summary>Plugs <see cref="MonitorOptions.GetValidationFailures"/> into the options pipeline.</summary>
public sealed class MonitorOptionsValidator : IValidateOptions<MonitorOptions>
{
    public ValidateOptionsResult Validate(string? name, MonitorOptions options)
    {
        var failures = MonitorOptions.GetValidationFailures(options);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

public sealed class TelegramOptions
{
    public const string SectionName = "Telegram";

    public string BotToken { get; set; } = string.Empty;
    public string ChatId { get; set; } = string.Empty;
}
