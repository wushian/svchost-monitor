using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SvchostMonitor;

/// <summary>One Telegram message in both forms: MarkdownV2 and the plain-text fallback.</summary>
internal sealed record TelegramMessage(string Markdown, string Plain);

public static class TelegramNotifier
{
    /// <summary>
    /// Telegram rejects messages over 4096 characters. Stay well below, and measure after
    /// escaping even though Telegram counts before it, so the limit holds either way.
    /// </summary>
    internal const int MaxMessageLength = 3500;

    // Caps on free-length values. Escaping at most doubles them, so the header plus any single
    // process line always fits in one message and splitting between lines is enough.
    private const int MaxProcessNameLength = 260;
    private const int MaxRemarkLength      = 500;
    private const int MaxDetailLength      = 600;

    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>
    /// Characters Telegram requires escaping in MarkdownV2 body text. The backslash is
    /// included deliberately: it is MarkdownV2's own escape character, so an unescaped
    /// one (e.g. a Windows path in Remark) produces an invalid sequence and a 400.
    /// </summary>
    private const string ReservedV2 = "\\_*[]()~`>#+-=|{}.!";

    internal static string EscMd(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;

        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            if (ReservedV2.Contains(c)) sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Inside a MarkdownV2 code entity only backtick and backslash are special.</summary>
    internal static string EscCode(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;

        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            if (c is '`' or '\\') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string GetLocalIp()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect("8.8.8.8", 80);
            return ((IPEndPoint)socket.LocalEndPoint!).Address.ToString();
        }
        catch
        {
            // Fallback: first non-loopback IPv4
            foreach (var addr in Dns.GetHostAddresses(Dns.GetHostName()))
                if (addr.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr))
                    return addr.ToString();

            return "unknown";
        }
    }

    /// <summary>
    /// Builds the alert as one or more messages. Each repeats the header and keeps its
    /// MarkdownV2 text (the longer of the two forms) within <paramref name="maxLength"/>.
    /// </summary>
    internal static IReadOnlyList<TelegramMessage> BuildMessages(
        MonitorOptions monitor,
        IReadOnlyList<ProcessReport> reports,
        string hostName,
        string hostIp,
        string timestamp,
        int maxLength = MaxMessageLength)
    {
        var title = monitor.DryRun ? "Process Memory Alert [DryRun]" : "Process Memory Alert";

        TelegramMessage Header(string titleSuffix)
        {
            var name   = Truncate(monitor.ProcessName, MaxProcessNameLength);
            var remark = Truncate(monitor.Remark, MaxRemarkLength);

            var md    = new StringBuilder();
            var plain = new StringBuilder();

            // Preferred: MarkdownV2 with every interpolated value escaped.
            md.Append($"\U0001f6a8 *{EscMd(title + titleSuffix)}*\n");
            md.Append($"\U0001f5a5 Host: `{EscCode(hostName)}`\n");
            md.Append($"\U0001f4e1 IP:   `{EscCode(hostIp)}`\n");
            md.Append($"\U0001f550 Time: `{EscCode(timestamp)}`\n");
            md.Append($"\U0001f4cb Process: `{EscCode(name)}`\n");

            // Fallback: no parse_mode at all, so no input can ever make Telegram reject it.
            plain.Append($"\U0001f6a8 {title}{titleSuffix}\n");
            plain.Append($"\U0001f5a5 Host: {hostName}\n");
            plain.Append($"\U0001f4e1 IP:   {hostIp}\n");
            plain.Append($"\U0001f550 Time: {timestamp}\n");
            plain.Append($"\U0001f4cb Process: {name}\n");

            if (!string.IsNullOrWhiteSpace(remark))
            {
                md.Append($"\U0001f4dd Remark: {EscMd(remark)}\n");
                plain.Append($"\U0001f4dd Remark: {remark}\n");
            }

            return new TelegramMessage(md.ToString(), plain.ToString());
        }

        // The part count is only known after splitting, so reserve room for a suffix wider
        // than any real one
        var room = maxLength - Header(" (part 9999/9999)").Markdown.Length;

        var parts  = new List<List<TelegramMessage>> { new() };
        var length = 0;
        foreach (var report in reports)
        {
            var line = BuildLine(report);
            if (parts[^1].Count > 0 && length + line.Markdown.Length > room)
            {
                parts.Add(new());
                length = 0;
            }
            parts[^1].Add(line);
            length += line.Markdown.Length;
        }

        return parts.Select((lines, i) =>
        {
            var header = Header(parts.Count > 1 ? $" (part {i + 1}/{parts.Count})" : string.Empty);
            return new TelegramMessage(
                header.Markdown + string.Concat(lines.Select(l => l.Markdown)),
                header.Plain    + string.Concat(lines.Select(l => l.Plain)));
        }).ToList();
    }

    /// <summary>One process, with a leading line break.</summary>
    private static TelegramMessage BuildLine(ProcessReport report)
    {
        var memory = $"{report.MemoryGb:F2} GB";
        var status = StatusText(report);

        return new TelegramMessage(
            $"\n• PID `{report.Pid}` \\| `{EscCode(memory)}` → {EscMd(status)}",
            $"\n• PID {report.Pid} | {memory} → {status}");
    }

    private static string StatusText(ProcessReport report) => report.Outcome switch
    {
        ProcessOutcome.Killed           => "KILLED",
        ProcessOutcome.WouldKill        => "WOULD KILL (DryRun)",
        ProcessOutcome.ProtectedSkipped =>
            $"PROTECTED, not killed (hosts: {Truncate(string.Join(", ", report.Services), MaxDetailLength)})",
        ProcessOutcome.KillFailed       =>
            $"KILL FAILED ({Truncate(report.FailureReason ?? "unknown reason", MaxDetailLength)})",
        _ => throw new ArgumentOutOfRangeException(nameof(report), report.Outcome, "Unknown outcome")
    };

    private static string Truncate(string? s, int max) =>
        s is null || s.Length <= max ? s ?? string.Empty : s[..(max - 1)] + "…";

    /// <summary>Counts per outcome for the log, e.g. "1 killed, 2 protected".</summary>
    internal static string Summarize(IReadOnlyList<ProcessReport> reports) =>
        string.Join(", ", reports
            .GroupBy(r => r.Outcome)
            .OrderBy(g => g.Key)
            .Select(g => $"{g.Count()} " + g.Key switch
            {
                ProcessOutcome.Killed           => "killed",
                ProcessOutcome.WouldKill        => "would kill (DryRun)",
                ProcessOutcome.ProtectedSkipped => "protected",
                ProcessOutcome.KillFailed       => "kill failed",
                _                               => g.Key.ToString()
            }));

    /// <returns>True only if every part of the alert was delivered.</returns>
    public static async Task<bool> SendAsync(
        TelegramOptions opts,
        MonitorOptions monitor,
        IReadOnlyList<ProcessReport> reports,
        ILogger logger,
        CancellationToken ct = default)
    {
        // Treat the shipped placeholders as "unset": they are non-empty, so without this
        // check an unconfigured install silently POSTs to a bogus URL and logs a 404 every cycle.
        static bool Unset(string v) =>
            string.IsNullOrWhiteSpace(v) || v.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase);

        if (Unset(opts.BotToken) || Unset(opts.ChatId))
        {
            logger.LogWarning(
                "Telegram not configured (BotToken/ChatId missing or still the sys.ini.example "
                + "placeholder) — skipping notification. {Count} process(es) went unreported.",
                reports.Count);
            return false;
        }

        var url      = $"https://api.telegram.org/bot{opts.BotToken}/sendMessage";
        var messages = BuildMessages(
            monitor, reports, Environment.MachineName, GetLocalIp(),
            DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"));

        // Keep going after a failed part: the others may carry kills that are never re-reported
        var delivered = 0;
        foreach (var message in messages)
            if (await SendPartAsync(url, opts.ChatId, message, logger, ct))
                delivered++;

        if (delivered < messages.Count)
        {
            logger.LogError(
                "Telegram notification not fully delivered: {Delivered} of {Total} message(s) sent ({Summary})",
                delivered, messages.Count, Summarize(reports));
            return false;
        }

        logger.LogInformation("Telegram notification sent ({Summary})", Summarize(reports));
        return true;
    }

    private static async Task<bool> SendPartAsync(
        string url,
        string chatId,
        TelegramMessage message,
        ILogger logger,
        CancellationToken ct)
    {
        var (ok, status, body) = await PostAsync(url, chatId, message.Markdown, "MarkdownV2", logger, ct);
        if (ok)
            return true;

        // 400 means Telegram rejected the formatting. Resend unformatted rather than
        // lose the alert — the kill already happened and must not go unreported.
        if (status == (int)HttpStatusCode.BadRequest)
        {
            logger.LogWarning(
                "Telegram rejected the MarkdownV2 message ({Body}) — retrying as plain text", body);

            var (okPlain, statusPlain, bodyPlain) =
                await PostAsync(url, chatId, message.Plain, null, logger, ct);

            if (!okPlain)
                logger.LogError("Telegram plain-text fallback also failed {Code}: {Body}", statusPlain, bodyPlain);
            return okPlain;
        }

        logger.LogError("Telegram API returned {Code}: {Body}", status, body);
        return false;
    }

    private static async Task<(bool Ok, int Status, string Body)> PostAsync(
        string url,
        string chatId,
        string text,
        string? parseMode,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            object payload = parseMode is null
                ? new { chat_id = chatId, text }
                : new { chat_id = chatId, text, parse_mode = parseMode };

            var json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            var resp = await _http.PostAsync(url, content, ct);

            if (resp.IsSuccessStatusCode)
                return (true, (int)resp.StatusCode, string.Empty);

            return (false, (int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send Telegram notification");
            return (false, 0, ex.Message);
        }
    }
}
