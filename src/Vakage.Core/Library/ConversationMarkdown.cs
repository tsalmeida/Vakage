using System.Globalization;
using System.Text;
using Vakage.Core.Sources.WhatsApp;

namespace Vakage.Core.Library;

/// <summary>
/// One conversation written as Markdown, oldest first: a heading, then each day,
/// then each message as it reads in the archive. A range keeps only the messages inside it.
/// </summary>
public static class ConversationMarkdown
{
    /// <param name="From">Inclusive. Null starts at the first message.</param>
    /// <param name="To">Inclusive. Null runs through the last message.</param>
    public readonly record struct Range(DateTime? From, DateTime? To)
    {
        public static Range All => new(null, null);

        /// <summary>From <paramref name="now"/> back by a day, a week, a month or a year, and on through the latest message.</summary>
        public static Range Past(DateTime now, int days = 0, int months = 0, int years = 0)
            => new(now.AddYears(-years).AddMonths(-months).AddDays(-days), null);

        /// <summary>Both calendar days, the whole of each, whichever way round they were picked.</summary>
        public static Range Days(DateTime start, DateTime end)
        {
            var a = start.Date;
            var b = end.Date;
            if (b < a) (a, b) = (b, a);
            return new(a, b.AddDays(1).AddTicks(-1));
        }

        public bool Contains(DateTime sent) => (From is null || sent >= From) && (To is null || sent <= To);
    }

    /// <summary>
    /// <paramref name="chatTitles"/>, when a person has several histories, names which one a message came from.
    /// Dates follow the computer's language; the words around them stay English, as the rest of Vakage does.
    /// </summary>
    public static string Write(string title, string? account, IReadOnlyList<StoredMessage> messages, Range range,
        IReadOnlyDictionary<long, string>? chatTitles = null, DateTime? savedAt = null)
    {
        var kept = messages.Where(m => range.Contains(m.SentAt)).OrderBy(m => m.SentAt).ThenBy(m => m.Id).ToList();
        var culture = CultureInfo.CurrentCulture;
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(OneLine(title));
        sb.AppendLine();

        var saved = savedAt ?? DateTime.Now;
        if (!string.IsNullOrWhiteSpace(account))
            sb.Append(OneLine(account)).Append("'s archive · ");
        sb.Append("saved ").Append(saved.ToString("d MMMM yyyy HH:mm", culture)).Append(" · ");
        if (kept.Count == 0)
        {
            sb.AppendLine("no messages in this range.");
            sb.AppendLine();
            return sb.ToString();
        }
        sb.Append(kept.Count == 1 ? "1 message · " : $"{kept.Count.ToString("N0", culture)} messages · ");
        sb.Append(kept[0].SentAt.ToString("d MMMM yyyy HH:mm", culture));
        sb.Append(" to ");
        sb.Append(kept[^1].SentAt.ToString("d MMMM yyyy HH:mm", culture));
        sb.AppendLine(".");
        sb.AppendLine();

        DateTime? day = null;
        foreach (var message in kept)
        {
            if (day != message.SentAt.Date)
            {
                day = message.SentAt.Date;
                sb.Append("## ").AppendLine(day.Value.ToString("dddd, d MMMM yyyy", culture));
                sb.AppendLine();
            }
            WriteMessage(sb, message, chatTitles);
        }
        return sb.ToString();
    }

    private static void WriteMessage(StringBuilder sb, StoredMessage m, IReadOnlyDictionary<long, string>? chatTitles)
    {
        if (m.Kind == MessageKind.System)
        {
            sb.Append('*').Append(m.SentAt.ToString("HH:mm", CultureInfo.InvariantCulture)).Append(" — ")
                .Append(OneLine(m.Body)).AppendLine("*");
            sb.AppendLine();
            return;
        }

        sb.Append("**").Append(OneLine(string.IsNullOrWhiteSpace(m.Sender) ? "Unknown" : m.Sender)).Append("** · ")
            .Append(m.SentAt.ToString("HH:mm", CultureInfo.InvariantCulture));
        if (m.Forwarded) sb.Append(m.ForwardScore >= 5 ? " · forwarded many times" : " · forwarded");
        if (m.Starred) sb.Append(" · ★");
        if (chatTitles is not null && chatTitles.TryGetValue(m.ChatId, out var from))
            sb.Append(" · ").Append(OneLine(from));
        sb.AppendLine();
        sb.AppendLine();

        if (m.QuotedSender is not null || m.QuotedBody is not null)
        {
            sb.Append("> ");
            if (m.QuotedSender is { } who)
                sb.Append("**").Append(OneLine(who)).Append(":** ");
            sb.AppendLine(OneLine(m.QuotedBody ?? ""));
            sb.AppendLine();
        }

        if (m.Body.Length > 0)
        {
            foreach (var line in EscapeLines(m.Body))
                sb.AppendLine(line);
            sb.AppendLine();
        }

        WriteAttachment(sb, m);

        if (m.LinkTitle is { } link)
        {
            sb.AppendLine(m.LinkUrl is { } url ? $"[{OneLine(link)}]({url.Replace(" ", "%20", StringComparison.Ordinal).Replace(")", "%29", StringComparison.Ordinal)})" : OneLine(link));
            sb.AppendLine();
        }
        if (m.VCard is { } card && card.Split('\n').FirstOrDefault(l => l.StartsWith("FN:", StringComparison.OrdinalIgnoreCase)) is { } fn)
        {
            sb.Append("*Contact card:* ").AppendLine(OneLine(fn[3..].Trim()));
            sb.AppendLine();
        }
    }

    private static void WriteAttachment(StringBuilder sb, StoredMessage m)
    {
        if (m.Kind == MessageKind.MediaOmitted)
        {
            sb.AppendLine("*A file that never reached this archive (the phone had not downloaded it).*");
            sb.AppendLine();
            return;
        }
        if (m.MediaDeleted)
        {
            sb.Append("*The media of this message");
            if (m.AttachmentName is { } gone) sb.Append(" (").Append(OneLine(gone)).Append(')');
            sb.AppendLine(" was deleted.*");
            sb.AppendLine();
            return;
        }
        if (m.Reduced is { } reduced && m.AttachmentName is { } let)
        {
            var how = reduced switch
            {
                "text" => "the text it contained is kept",
                "thumbnail" => "a thumbnail is kept",
                _ => "nothing of it was kept",
            };
            sb.Append("*The original ").Append(OneLine(let)).Append(" was deleted as irrelevant; ").Append(how).AppendLine(".*");
            sb.AppendLine();
            if (reduced == "text" && !string.IsNullOrWhiteSpace(m.FileText))
            {
                foreach (var line in EscapeLines(m.FileText))
                    sb.AppendLine(line);
                sb.AppendLine();
            }
            return;
        }
        if (m.AttachmentName is not { } name) return;

        sb.Append("*File:* ").Append(OneLine(name));
        if (m.FileSize is { } size) sb.Append(" (").Append(Bytes(size)).Append(')');
        if (m.Duration is { } seconds)
        {
            var span = TimeSpan.FromSeconds(Math.Round(seconds));
            sb.Append(" · ").Append(span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : span.ToString(@"m\:ss", CultureInfo.InvariantCulture));
        }
        sb.AppendLine();
        if (m.FilePath is { } path)
            sb.Append('`').Append(path.Replace('`', '\'')).AppendLine("`");
        else
            sb.AppendLine("*Not in the export.*");
        sb.AppendLine();
    }

    /// <summary>A line that Markdown would treat as a heading, a list, a quote or a rule is escaped, so the message stays a message.</summary>
    private static IEnumerable<string> EscapeLines(string text)
    {
        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
            yield return EscapeLine(line);
    }

    private static string EscapeLine(string line)
    {
        var trimmed = line.TrimStart();
        var structural = trimmed.StartsWith('#') || trimmed.StartsWith('>') || trimmed.StartsWith("```", StringComparison.Ordinal)
            || IsRule(trimmed) || IsList(trimmed);
        return structural ? "\\" + line : line;
    }

    private static bool IsRule(string trimmed)
        => trimmed.Length >= 3 && trimmed.All(c => c is '-' or '*' or '_');

    private static bool IsList(string trimmed)
    {
        if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal) || trimmed.StartsWith("+ ", StringComparison.Ordinal))
            return true;
        var dot = trimmed.IndexOf(". ", StringComparison.Ordinal);
        return dot > 0 && dot <= 3 && trimmed[..dot].All(char.IsDigit);
    }

    private static string OneLine(string text)
        => text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ').Replace("*", "\\*", StringComparison.Ordinal);

    private static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{size.ToString("0.#", CultureInfo.InvariantCulture)} {units[unit]}";
    }
}
