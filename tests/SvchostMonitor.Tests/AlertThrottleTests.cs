namespace SvchostMonitor.Tests;

public class AlertThrottleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static ProcessReport Report(int pid, ProcessOutcome outcome) => new(pid, 2.5, outcome, []);

    public static TheoryData<ProcessOutcome> PersistentOutcomes => new()
    {
        ProcessOutcome.WouldKill, ProcessOutcome.ProtectedSkipped, ProcessOutcome.KillFailed
    };

    [Theory]
    [MemberData(nameof(PersistentOutcomes))]
    public void Persistent_outcome_is_due_first_then_only_after_the_window(ProcessOutcome outcome)
    {
        var throttle = new AlertThrottle(60);
        ProcessReport[] pass = [Report(1, outcome)];

        Assert.Equal(pass, throttle.SelectDue(pass, T0));
        throttle.MarkNotified(pass, T0);

        Assert.Empty(throttle.SelectDue(pass, T0.AddMinutes(5)));
        Assert.Empty(throttle.SelectDue(pass, T0.AddMinutes(60).AddTicks(-1)));
        Assert.Equal(pass, throttle.SelectDue(pass, T0.AddMinutes(60)));
    }

    [Fact]
    public void Window_restarts_after_a_repeat()
    {
        var throttle = new AlertThrottle(60);
        ProcessReport[] pass = [Report(1, ProcessOutcome.ProtectedSkipped)];
        throttle.MarkNotified(pass, T0);
        throttle.MarkNotified(pass, T0.AddMinutes(60));

        Assert.Empty(throttle.SelectDue(pass, T0.AddMinutes(119)));
        Assert.Single(throttle.SelectDue(pass, T0.AddMinutes(120)));
    }

    [Fact]
    public void Killed_is_always_due()
    {
        var throttle = new AlertThrottle(60);
        ProcessReport[] pass = [Report(1, ProcessOutcome.Killed)];
        throttle.MarkNotified(pass, T0);

        Assert.Equal(pass, throttle.SelectDue(pass, T0.AddSeconds(1)));
    }

    [Fact]
    public void Key_missing_from_a_pass_is_forgotten()
    {
        var throttle = new AlertThrottle(60);
        ProcessReport[] pass = [Report(1, ProcessOutcome.ProtectedSkipped)];
        throttle.MarkNotified(pass, T0);

        Assert.Empty(throttle.SelectDue([], T0.AddMinutes(5)));
        Assert.Equal(pass, throttle.SelectDue(pass, T0.AddMinutes(10)));
    }

    [Fact]
    public void Zero_means_every_pass()
    {
        var throttle = new AlertThrottle(0);
        ProcessReport[] pass = [Report(1, ProcessOutcome.WouldKill)];
        throttle.MarkNotified(pass, T0);

        Assert.Equal(pass, throttle.SelectDue(pass, T0));
    }

    [Fact]
    public void Unmarked_report_stays_due_because_the_send_failed()
    {
        var throttle = new AlertThrottle(60);
        ProcessReport[] pass = [Report(1, ProcessOutcome.KillFailed)];

        Assert.Equal(pass, throttle.SelectDue(pass, T0));
        Assert.Equal(pass, throttle.SelectDue(pass, T0.AddMinutes(5)));
    }

    [Fact]
    public void Same_pid_with_another_outcome_and_new_pids_are_due()
    {
        var throttle = new AlertThrottle(60);
        throttle.MarkNotified([Report(1, ProcessOutcome.ProtectedSkipped), Report(2, ProcessOutcome.WouldKill)], T0);

        var changed = Report(1, ProcessOutcome.KillFailed);
        var added   = Report(3, ProcessOutcome.WouldKill);
        var due = throttle.SelectDue([changed, Report(2, ProcessOutcome.WouldKill), added], T0.AddMinutes(5));

        Assert.Equal([changed, added], due);
    }

    [Fact]
    public void Clock_set_back_does_not_silence_the_alert()
    {
        var throttle = new AlertThrottle(60);
        ProcessReport[] pass = [Report(1, ProcessOutcome.ProtectedSkipped)];
        throttle.MarkNotified(pass, T0);

        Assert.Equal(pass, throttle.SelectDue(pass, T0.AddHours(-8)));
    }
}
