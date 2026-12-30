using System.Diagnostics;

namespace SvchostMonitor;

public static class ProcessMonitor
{
    /// <summary>
    /// Finds all instances of <c>options.ProcessName</c> that exceed the configured
    /// working-set threshold, kills them (unless <c>DryRun</c>), and returns what happened to
    /// each, including those that were skipped or could not be killed.
    /// Processes hosting a protected Windows service are never killed.
    /// </summary>
    public static IReadOnlyList<ProcessReport> KillOverLimit(
        MonitorOptions options,
        ILogger logger)
    {
        var thresholdBytes = (long)(options.MemThresholdGb * 1024L * 1024L * 1024L);
        var protectedServices = options.ParseProtectedServices();
        var reports = new List<ProcessReport>();

        // Resolve PID → hosted services once per pass. If the guard is enabled and the
        // lookup fails we abort rather than kill blind: an unguarded kill of a process
        // hosting a critical service bugchecks the machine.
        IReadOnlyDictionary<int, List<string>> servicesByPid;
        if (protectedServices.Count == 0)
        {
            servicesByPid = new Dictionary<int, List<string>>();
        }
        else
        {
            try
            {
                servicesByPid = ServiceHostLookup.GetServicesByPid();
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Could not resolve hosted services via WMI — skipping this pass. " +
                    "No process will be killed while the protection guard cannot be evaluated. " +
                    "Set Monitor:ProtectedServices to an empty value to disable the guard.");
                return reports;
            }
        }

        var processes = Process.GetProcessesByName(options.ProcessName);
        logger.LogDebug("Found {Count} {Name} instance(s)", processes.Length, options.ProcessName);

        foreach (var proc in processes)
        {
            // Set once the process is known to be over the limit, so the catch block can tell a
            // failed kill (worth an alert) from a failure to read the process at all
            double? overLimitGb = null;
            var hosted = servicesByPid.GetValueOrDefault(proc.Id) ?? [];

            try
            {
                proc.Refresh();
                var memBytes = proc.WorkingSet64;
                var memGb = memBytes / (1024.0 * 1024.0 * 1024.0);

                if (memBytes <= thresholdBytes)
                    continue;

                overLimitGb = memGb;

                var blocking = hosted.Where(protectedServices.Contains).ToList();
                if (blocking.Count > 0)
                {
                    logger.LogWarning(
                        "{Name} PID={Pid} WorkingSet={MemGb:F2} GB is over the limit but hosts "
                        + "protected service(s) {Services} — NOT killing",
                        options.ProcessName, proc.Id, memGb, string.Join(", ", blocking));
                    reports.Add(new ProcessReport(proc.Id, memGb, ProcessOutcome.ProtectedSkipped, hosted));
                    continue;
                }

                if (options.DryRun)
                {
                    logger.LogWarning(
                        "[DryRun] {Name} PID={Pid} WorkingSet={MemGb:F2} GB > {Threshold} GB "
                        + "threshold — would kill (hosts: {Services})",
                        options.ProcessName, proc.Id, memGb, options.MemThresholdGb,
                        hosted.Count > 0 ? string.Join(", ", hosted) : "none");
                    reports.Add(new ProcessReport(proc.Id, memGb, ProcessOutcome.WouldKill, hosted));
                    continue;
                }

                logger.LogWarning(
                    "{Name} PID={Pid} WorkingSet={MemGb:F2} GB > {Threshold} GB threshold "
                    + "— killing (hosts: {Services})",
                    options.ProcessName, proc.Id, memGb, options.MemThresholdGb,
                    hosted.Count > 0 ? string.Join(", ", hosted) : "none");

                proc.Kill();

                if (!proc.WaitForExit(3_000))
                {
                    logger.LogError(
                        "{Name} PID={Pid} did not exit within 3 s of Kill() — not reporting it as killed",
                        options.ProcessName, proc.Id);
                    reports.Add(new ProcessReport(
                        proc.Id, memGb, ProcessOutcome.KillFailed, hosted, "did not exit within 3 s"));
                    continue;
                }

                logger.LogInformation("{Name} PID={Pid} killed successfully", options.ProcessName, proc.Id);
                reports.Add(new ProcessReport(proc.Id, memGb, ProcessOutcome.Killed, hosted));
            }
            catch (InvalidOperationException)
            {
                // Process already exited before we could kill it — safe to ignore
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to kill {Name} PID={Pid}", options.ProcessName, proc.Id);
                if (overLimitGb is { } gb)
                    reports.Add(new ProcessReport(
                        proc.Id, gb, ProcessOutcome.KillFailed, hosted, ex.Message));
            }
            finally
            {
                proc.Dispose();
            }
        }

        return reports;
    }
}
