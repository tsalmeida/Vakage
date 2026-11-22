using Vakage.Core.Library;
using Vakage.Core.Sources.WhatsApp;

namespace Vakage.Tests;

public sealed class ConversationMarkdownTests
{
    private static StoredMessage Said(long id, DateTime at, string sender, string body, MessageKind kind = MessageKind.Text)
        => new(id, 1, at, sender, body, kind, null, null, null, null);

    [Fact]
    public void A_range_keeps_the_days_it_names_and_leaves_the_rest()
    {
        var now = new DateTime(2026, 11, 18, 15, 0, 0);
        var day = ConversationMarkdown.Range.Past(now, days: 1);
        Assert.True(day.Contains(now));
        Assert.True(day.Contains(now.AddDays(-1)));
        Assert.False(day.Contains(now.AddDays(-1).AddTicks(-1)));

        var month = ConversationMarkdown.Range.Past(new DateTime(2026, 3, 31, 12, 0, 0), months: 1);
        Assert.Equal(new DateTime(2026, 2, 28, 12, 0, 0), month.From);

        var days = ConversationMarkdown.Range.Days(new DateTime(2020, 3, 14), new DateTime(2020, 3, 12));
        Assert.True(days.Contains(new DateTime(2020, 3, 12, 0, 0, 0)));
        Assert.True(days.Contains(new DateTime(2020, 3, 14, 23, 59, 59)));
        Assert.False(days.Contains(new DateTime(2020, 3, 15, 0, 0, 0)));
        Assert.False(days.Contains(new DateTime(2020, 3, 11, 23, 0, 0)));
    }

    [Fact]
    public void Writes_the_messages_inside_the_range_as_markdown()
    {
        var messages = new StoredMessage[]
        {
            Said(1, new DateTime(2020, 3, 11, 9, 0, 0), "Tiago", "too old"),
            new(2, 1, new DateTime(2020, 3, 12, 9, 0, 0), null, "Messages are private.", MessageKind.System, null, null, null, null),
            new(3, 1, new DateTime(2020, 3, 12, 14, 22, 0), "Tiago", "# not a heading\n- not a list\n\nBom dia!", MessageKind.Text, null, null, null, null),
            new(4, 1, new DateTime(2020, 3, 12, 14, 23, 0), "Ana", "look", MessageKind.Text, "photo.jpg", 9, @"C:\files\photo.jpg", 1200,
                Forwarded: true, Starred: true, QuotedSender: "Bruno", QuotedBody: "oi"),
            Said(5, new DateTime(2020, 3, 15, 8, 0, 0), "Ana", "later"),
        };

        var range = ConversationMarkdown.Range.Days(new DateTime(2020, 3, 12), new DateTime(2020, 3, 12));
        var markdown = ConversationMarkdown.Write("Ana", "Tiago", messages, range, savedAt: new DateTime(2026, 11, 18, 15, 4, 0));

        Assert.StartsWith("# Ana", markdown);
        Assert.Contains("Tiago's archive", markdown);
        Assert.Contains("3 messages", markdown);
        Assert.DoesNotContain("too old", markdown);
        Assert.DoesNotContain("later", markdown);
        Assert.Contains("*09:00 — Messages are private.*", markdown);
        Assert.Contains("**Tiago** · 14:22", markdown);
        Assert.Contains("\\# not a heading", markdown);
        Assert.Contains("\\- not a list", markdown);
        Assert.Contains("Bom dia!", markdown);
        Assert.Contains("**Ana** · 14:23 · forwarded · ★", markdown);
        Assert.Contains("> **Bruno:** oi", markdown);
        Assert.Contains("look", markdown);
        Assert.Contains("*File:* photo.jpg (1.2 KB)", markdown);
        Assert.Contains(@"`C:\files\photo.jpg`", markdown);

        var all = ConversationMarkdown.Write("Ana", "Tiago", messages, ConversationMarkdown.Range.All, savedAt: new DateTime(2026, 11, 18, 15, 4, 0));
        Assert.Contains("5 messages", all);
        Assert.Contains("too old", all);

        var none = ConversationMarkdown.Write("Ana", "Tiago", messages,
            ConversationMarkdown.Range.Days(new DateTime(2019, 1, 1), new DateTime(2019, 1, 2)),
            savedAt: new DateTime(2026, 11, 18, 15, 4, 0));
        Assert.Contains("no messages in this range", none);
    }
}
