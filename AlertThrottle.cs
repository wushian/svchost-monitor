namespace SvchostMonitor;

/// <summary>
/// Decides which of a pass's reports are worth notifying, so a process that stays over the
/// limit is not re-sent every pass. Holds no clock and does no I/O: the caller supplies the
/// time and reports back whether the send succeeded.
/// </summary>
public sealed class AlertThrottle
{
    private readonly TimeSpan _repeatAfter;
    private readonly Dictionary<(int Pid, ProcessOutcome Outcome), DateTimeOffset> _lastNotified = new();

    /// <param name="repeatAlertMinutes">Minutes before an unchanged report is repeated; 0 = every pass.</param>
    public AlertThrottle(int repeatAlertMinutes) =>
        _repeatAfter = TimeSpan.FromMinutes(repeatAlertMinutes);

    /// <summary>
    /// Returns the reports to notify now. Must be called with every pass's reports, including
    /// an empty list: keys missing from the pass are forgotten here, so that a new process
    /// reusing the PID later is reported straight away.
    /// </summary>
    public IReadOnlyList<ProcessReport> SelectDue(IReadOnlyList<ProcessReport> reports, DateTimeOffset now)
    {
        var seen = reports.Select(KeyOf).ToHashSet();
        foreach (var stale in _lastNotified.Keys.Where(k => !seen.Contains(k)).ToList())
            _lastNotified.Remove(stale);

        return reports.Where(r => IsDue(r, now)).ToList();
    }

    /// <summary>
    /// Starts the repeat window for these reports. Call only after a successful send, so that
    /// a failed one is tried again on the next pass.
    /// </summary>
    public void MarkNotified(IEnumerable<ProcessReport> reports, DateTimeOffset now)
    {
        // A kill happens once and is always notified, so there is nothing to remember for it
        foreach (var report in reports.Where(r => r.Outcome != ProcessOutcome.Killed))
            _lastNotified[KeyOf(report)] = now;
    }

    private bool IsDue(ProcessReport report, DateTimeOffset now)
    {
        if (report.Outcome == ProcessOutcome.Killed || !_lastNotified.TryGetValue(KeyOf(report), out var last))
            return true;

        // now < last: the system clock was set back. Without this check the alert would stay
        // silent until the clock caught up again.
        return now < last || now - last >= _repeatAfter;
    }

    private static (int, ProcessOutcome) KeyOf(ProcessReport report) => (report.Pid, report.Outcome);
}
