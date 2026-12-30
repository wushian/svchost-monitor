using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;

namespace SvchostMonitor.Tests;

public class TelegramNotifierTests
{
    private static IReadOnlyList<TelegramMessage> Build(MonitorOptions monitor, params ProcessReport[] reports) =>
        TelegramNotifier.BuildMessages(monitor, reports, "HOST-1", "10.0.0.1", "2026-01-01 00:00:00 +08:00");

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("abc 123 中文", "abc 123 中文")]
    [InlineData(@"C:\Temp\a_b.log", @"C:\\Temp\\a\_b\.log")]
    public void EscMd_escapes_text(string? input, string expected) =>
        Assert.Equal(expected, TelegramNotifier.EscMd(input));

    [Fact]
    public void EscMd_escapes_every_reserved_character()
    {
        foreach (var c in "\\_*[]()~`>#+-=|{}.!")
            Assert.Equal($"\\{c}", TelegramNotifier.EscMd(c.ToString()));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(@"C:\a`b", @"C:\\a\`b")]
    [InlineData("_*[]()~>#+-=|{}.!", "_*[]()~>#+-=|{}.!")]
    public void EscCode_escapes_only_backtick_and_backslash(string? input, string expected) =>
        Assert.Equal(expected, TelegramNotifier.EscCode(input));

    [Theory]
    [InlineData(ProcessOutcome.Killed, "→ KILLED", "→ KILLED")]
    [InlineData(ProcessOutcome.WouldKill, "→ WOULD KILL (DryRun)", @"→ WOULD KILL \(DryRun\)")]
    [InlineData(ProcessOutcome.ProtectedSkipped,
        "→ PROTECTED, not killed (hosts: Svc_A, B)", @"→ PROTECTED, not killed \(hosts: Svc\_A, B\)")]
    [InlineData(ProcessOutcome.KillFailed,
        "→ KILL FAILED (Access denied.)", @"→ KILL FAILED \(Access denied\.\)")]
    public void Each_outcome_has_its_own_status_text(ProcessOutcome outcome, string plain, string markdown)
    {
        var reason  = outcome == ProcessOutcome.KillFailed ? "Access denied." : null;
        var message = Assert.Single(Build(new MonitorOptions(),
            new ProcessReport(42, 2.5, outcome, ["Svc_A", "B"], reason)));

        Assert.EndsWith($"\n• PID 42 | 2.50 GB {plain}", message.Plain);
        Assert.EndsWith($"\n• PID `42` \\| `2.50 GB` {markdown}", message.Markdown);
    }

    [Theory]
    [InlineData(false, "Process Memory Alert\n", @"*Process Memory Alert*")]
    [InlineData(true, "Process Memory Alert [DryRun]\n", @"*Process Memory Alert \[DryRun\]*")]
    public void Title_is_tagged_only_in_DryRun(bool dryRun, string plain, string markdown)
    {
        var message = Assert.Single(Build(new MonitorOptions { DryRun = dryRun },
            new ProcessReport(1, 2.5, ProcessOutcome.ProtectedSkipped, ["A"])));

        Assert.Contains(plain, message.Plain);
        Assert.Contains(markdown, message.Markdown);
        Assert.DoesNotContain("(part", message.Plain);
        Assert.DoesNotContain("(part", message.Markdown);
    }

    [Fact]
    public void Remark_is_escaped_and_omitted_when_blank()
    {
        var report = new ProcessReport(1, 2.5, ProcessOutcome.Killed, []);

        var with = Assert.Single(Build(new MonitorOptions { Remark = "line-A" }, report));
        Assert.Contains("Remark: line-A\n", with.Plain);
        Assert.Contains("Remark: line\\-A\n", with.Markdown);

        var without = Assert.Single(Build(new MonitorOptions { Remark = "  " }, report));
        Assert.DoesNotContain("Remark", without.Plain);
        Assert.DoesNotContain("Remark", without.Markdown);
    }

    [Fact]
    public void Long_report_is_split_and_every_pid_appears_once()
    {
        var pids  = Enumerable.Range(1000, 300).ToArray();
        var parts = Build(new MonitorOptions { Remark = "R" },
            pids.Select(p => new ProcessReport(p, 2.5, ProcessOutcome.ProtectedSkipped, ["DcomLaunch"])).ToArray());

        Assert.True(parts.Count > 1);
        for (var i = 0; i < parts.Count; i++)
        {
            Assert.InRange(parts[i].Markdown.Length, 1, TelegramNotifier.MaxMessageLength);
            Assert.InRange(parts[i].Plain.Length, 1, TelegramNotifier.MaxMessageLength);
            Assert.Contains($"(part {i + 1}/{parts.Count})", parts[i].Plain);
            Assert.Contains($@"\(part {i + 1}/{parts.Count}\)", parts[i].Markdown);
            Assert.Contains("Host: HOST-1", parts[i].Plain);
        }

        Assert.Equal(pids, PidsIn(parts.Select(p => p.Plain), @"PID (\d+)"));
        Assert.Equal(pids, PidsIn(parts.Select(p => p.Markdown), @"PID `(\d+)`"));
    }

    [Fact]
    public void Worst_case_values_still_fit_in_one_message_each()
    {
        // Every character here doubles when escaped
        var monitor = new MonitorOptions { ProcessName = new string('\\', 5000), Remark = new string('.', 5000) };
        var report  = new ProcessReport(1, 2.5, ProcessOutcome.KillFailed, [], new string('.', 5000));

        var parts = Build(monitor, report, report with { Pid = 2 });

        Assert.Equal(2, parts.Count);
        Assert.All(parts, p => Assert.InRange(p.Markdown.Length, 1, TelegramNotifier.MaxMessageLength));
    }

    [Fact]
    public void Summary_counts_per_outcome()
    {
        ProcessReport Of(ProcessOutcome o) => new(1, 2.5, o, []);

        Assert.Equal("2 killed, 1 protected, 1 kill failed", TelegramNotifier.Summarize(
        [
            Of(ProcessOutcome.KillFailed), Of(ProcessOutcome.Killed),
            Of(ProcessOutcome.ProtectedSkipped), Of(ProcessOutcome.Killed)
        ]));
    }

    // Unconfigured returns before any network access
    [Theory]
    [InlineData("", "")]
    [InlineData("YOUR_BOT_TOKEN_HERE", "123")]
    [InlineData("123:abc", "YOUR_CHAT_ID_HERE")]
    public async Task Unconfigured_send_reports_failure(string token, string chatId) =>
        Assert.False(await TelegramNotifier.SendAsync(
            new TelegramOptions { BotToken = token, ChatId = chatId }, new MonitorOptions(),
            [new ProcessReport(1, 2.5, ProcessOutcome.Killed, [])], NullLogger.Instance));

    private static IEnumerable<int> PidsIn(IEnumerable<string> texts, string pattern) =>
        texts.SelectMany(t => Regex.Matches(t, pattern)).Select(m => int.Parse(m.Groups[1].Value));
}
