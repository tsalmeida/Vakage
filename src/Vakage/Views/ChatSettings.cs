using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Vakage.Core.Library;
using Vakage.Design;

namespace Vakage.Views;

/// <summary>What the settings of a conversation asked for.</summary>
internal enum ChatSettingsChoice
{
    None,
    ToggleNoisy,
    Separate,
    Delete,
}

/// <summary>
/// A conversation's settings: the things done to it once, if ever (noisy,
/// separate a person's chats, delete), kept off the conversation's header.
/// </summary>
internal static class ChatSettings
{
    public static async Task<ChatSettingsChoice> Show(Window owner, Conversation conversation, IReadOnlyList<Chat> chats, ArchiveLibrary library, string accountName)
    {
        var choice = ChatSettingsChoice.None;
        var noisy = chats.Count > 0 && chats.All(c => c.Noisy);
        var window = new Window
        {
            Title = $"{conversation.Title} · settings",
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var stack = new StackPanel { Spacing = 16, MaxWidth = 560 };
        var heading = new TextBlock { Text = conversation.Title };
        heading.Classes.Add("heading");
        stack.Children.Add(heading);
        var facts = new TextBlock
        {
            Text = $"{conversation.MessageCount:N0} messages, {conversation.First:d MMM yyyy} to {conversation.Last:d MMM yyyy}" +
                   (conversation.IsJoined ? $", in {chats.Count} chat histories: " + string.Join(", ", chats.Select(c => c.Title)) : "") + ".",
            TextWrapping = TextWrapping.Wrap,
        };
        facts.Classes.Add("caption");
        stack.Children.Add(facts);

        stack.Children.Add(Setting(
            noisy ? "This conversation is noisy" : "Noisy",
            "For a chat of daily forwards (greetings, quotes, memes). Its pictures are pruned hard: what looks like a real photo (a camera's shape, no words) is kept as important, voice notes too, and the rest suggested irrelevant.",
            ActionIcons.VolumeHigh, noisy ? "Not noisy" : "Mark noisy", "orange", noisy,
            () => { choice = ChatSettingsChoice.ToggleNoisy; window.Close(); }));

        if (conversation.IsJoined)
            stack.Children.Add(Setting(
                "The same person",
                "These chat histories are tied together as one person. Separate lists them apart again; nothing in them changes.",
                ActionIcons.LinkSlash, "Separate", "blue", false,
                () => { choice = ChatSettingsChoice.Separate; window.Close(); }));

        stack.Children.Add(Setting(
            "Delete",
            "Removes the conversation from the archive for good, with every file no other conversation uses (files marked important stay). Later imports leave it out.",
            ActionIcons.TrashCan, "Delete conversation", "orange", false,
            () => { choice = ChatSettingsChoice.Delete; window.Close(); }));

        stack.Children.Add(Export(window, conversation, chats, library, accountName));

        var close = new Button { HorizontalAlignment = HorizontalAlignment.Right, Content = ActionIcons.Label(ActionIcons.Xmark, "Close", "slate") };
        close.Classes.Add("pill");
        close.Classes.Add("slate");
        close.Click += (_, _) => window.Close();
        stack.Children.Add(close);

        var scroll = new ScrollViewer
        {
            Content = stack,
            MaxHeight = 640,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        var section = new Border { Child = scroll, Margin = new Thickness(12) };
        section.Classes.Add("section");
        var page = new Border { Child = section };
        page.Classes.Add("page");
        window.Content = page;
        await window.ShowDialog(owner);
        return choice;
    }

    private static Control Setting(string title, string text, string glyph, string action, string hue, bool active, Action act)
    {
        var name = new TextBlock { Text = title };
        name.Classes.Add("subheading");
        var about = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        about.Classes.Add("caption");
        var button = new Button { HorizontalAlignment = HorizontalAlignment.Left, Content = ActionIcons.Label(glyph, action, hue) };
        button.Classes.Add("pill");
        button.Classes.Add(hue);
        button.Classes.Set("active", active);
        button.Click += (_, _) => act();
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(name);
        panel.Children.Add(about);
        panel.Children.Add(button);
        return panel;
    }

    private enum ExportSpan { PastDay, PastWeek, PastMonth, PastYear, AllTime, Dates }

    private sealed record ExportChoice(string Label, ExportSpan Span)
    {
        public override string ToString() => Label;
    }

    /// <summary>
    /// Saves the conversation as Markdown. The dialog stays open, so a range can be tried
    /// and the other settings are still there.
    /// </summary>
    private static Control Export(Window window, Conversation conversation, IReadOnlyList<Chat> chats, ArchiveLibrary library, string accountName)
    {
        var name = new TextBlock { Text = "Save as Markdown" };
        name.Classes.Add("subheading");
        var about = new TextBlock
        {
            Text = (conversation.IsJoined
                    ? "Writes this person's chat histories as one file, oldest first. "
                    : "Writes this conversation as one file, oldest first. ") +
                   "Past day, week, month and year count back from now. Choose dates includes both days, from the start of the first to the end of the last.",
            TextWrapping = TextWrapping.Wrap,
        };
        about.Classes.Add("caption");

        var choices = new ExportChoice[]
        {
            new("Past day", ExportSpan.PastDay),
            new("Past week", ExportSpan.PastWeek),
            new("Past month", ExportSpan.PastMonth),
            new("Past year", ExportSpan.PastYear),
            new("All time", ExportSpan.AllTime),
            new("Choose dates", ExportSpan.Dates),
        };
        var range = new ComboBox { ItemsSource = choices, SelectedIndex = 4, MinWidth = 200, HorizontalAlignment = HorizontalAlignment.Left };
        var from = new CalendarDatePicker { SelectedDate = Day(conversation.First), MinWidth = 160 };
        var to = new CalendarDatePicker { SelectedDate = Day(conversation.Last ?? conversation.First), MinWidth = 160 };
        var dates = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, IsVisible = false };
        dates.Children.Add(DateField("From", from));
        dates.Children.Add(DateField("To", to));
        range.SelectionChanged += (_, _) => dates.IsVisible = range.SelectedItem is ExportChoice { Span: ExportSpan.Dates };

        var note = new TextBlock { TextWrapping = TextWrapping.Wrap };
        note.Classes.Add("caption");
        var save = new Button { HorizontalAlignment = HorizontalAlignment.Left, Content = ActionIcons.Label(ActionIcons.FileLines, "Save Markdown", "lime") };
        save.Classes.Add("pill");
        save.Classes.Add("lime");
        save.Click += async (_, _) =>
        {
            if (range.SelectedItem is not ExportChoice choice) return;
            if (!TryRange(choice.Span, from, to, out var windowRange, out var why))
            {
                note.Text = why;
                return;
            }
            save.IsEnabled = false;
            note.Text = "Saving…";
            try
            {
                var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = $"Save {conversation.Title} as Markdown",
                    SuggestedFileName = FileName(conversation.Title, choice),
                    DefaultExtension = "md",
                    FileTypeChoices = [new FilePickerFileType("Markdown") { Patterns = ["*.md"] }],
                });
                var path = file?.TryGetLocalPath();
                if (path is null)
                {
                    note.Text = "";
                    return;
                }
                var titles = chats.Count > 1 ? chats.ToDictionary(c => c.Id, c => c.Title) : null;
                var messages = await Task.Run(() => library.Messages(conversation.ChatIds));
                var markdown = ConversationMarkdown.Write(conversation.Title, accountName, messages, windowRange, titles, DateTime.Now);
                var count = messages.Count(m => windowRange.Contains(m.SentAt));
                await File.WriteAllTextAsync(path, markdown, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                note.Text = count == 0
                    ? $"Saved to {path}. No messages fall in that range."
                    : $"Saved {count:N0} messages to {path}.";
            }
            catch (Exception ex)
            {
                note.Text = $"Could not save: {ex.Message}";
            }
            finally
            {
                save.IsEnabled = true;
            }
        };

        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(name);
        panel.Children.Add(about);
        panel.Children.Add(range);
        panel.Children.Add(dates);
        panel.Children.Add(save);
        panel.Children.Add(note);
        return panel;
    }

    private static DateTime? Day(DateTime? day) => day?.Date;

    private static Control DateField(string caption, CalendarDatePicker picker)
    {
        var label = new TextBlock { Text = caption, VerticalAlignment = VerticalAlignment.Center };
        label.Classes.Add("caption");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(label);
        row.Children.Add(picker);
        return row;
    }

    private static bool TryRange(ExportSpan span, CalendarDatePicker from, CalendarDatePicker to, out ConversationMarkdown.Range range, out string why)
    {
        var now = DateTime.Now;
        switch (span)
        {
            case ExportSpan.PastDay:
                range = ConversationMarkdown.Range.Past(now, days: 1);
                why = "";
                return true;
            case ExportSpan.PastWeek:
                range = ConversationMarkdown.Range.Past(now, days: 7);
                why = "";
                return true;
            case ExportSpan.PastMonth:
                range = ConversationMarkdown.Range.Past(now, months: 1);
                why = "";
                return true;
            case ExportSpan.PastYear:
                range = ConversationMarkdown.Range.Past(now, years: 1);
                why = "";
                return true;
            case ExportSpan.AllTime:
                range = ConversationMarkdown.Range.All;
                why = "";
                return true;
            default:
                if (from.SelectedDate is not { } start || to.SelectedDate is not { } end)
                {
                    range = default;
                    why = "Choose a starting day and an ending day.";
                    return false;
                }
                range = ConversationMarkdown.Range.Days(start, end);
                why = "";
                return true;
        }
    }

    private static string FileName(string title, ExportChoice choice)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(title.Select(c => invalid.Contains(c) ? ' ' : c).ToArray());
        var name = string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (name.Length == 0) name = "conversation";
        if (name.Length > 60) name = name[..60].Trim();
        var span = choice.Span switch
        {
            ExportSpan.PastDay => "past day",
            ExportSpan.PastWeek => "past week",
            ExportSpan.PastMonth => "past month",
            ExportSpan.PastYear => "past year",
            ExportSpan.Dates => "dates",
            _ => "all time",
        };
        return $"{name} {span}.md";
    }
}
