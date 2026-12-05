using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Tekhnexos.CompanionKit;
using Vakage.Core.Library;
using Vakage.Design;

namespace Vakage.Views;

/// <summary>Where to open the conversation: the file's own message, or a reply to it.</summary>
internal readonly record struct FileJump(long MessageId, long ChatId);

/// <summary>
/// The messages around one file, and the messages that quote it.
/// Open in chat closes this and returns the message to show.
/// </summary>
internal static class FileContextView
{
    public static async Task<FileJump?> Show(
        Window owner,
        string fileName,
        IReadOnlyList<FileUse> uses,
        Func<int, MediaContext?> load,
        Func<StoredMessage, Control> bubble,
        bool acrossHistories)
    {
        if (uses.Count == 0) return null;
        FileJump? result = null;
        var index = 0;
        var request = 0;
        var closed = false;

        var heading = new TextBlock { Text = fileName, TextWrapping = TextWrapping.Wrap };
        heading.Classes.Add("heading");
        var place = new TextBlock { TextWrapping = TextWrapping.Wrap };
        place.Classes.Add("caption");
        var aroundCaption = new TextBlock
        {
            Text = acrossHistories
                ? "The ten messages before this file and the ten after, across these chat histories."
                : "The ten messages before this file and the ten after.",
            TextWrapping = TextWrapping.Wrap,
        };
        aroundCaption.Classes.Add("caption");

        var newer = Pill(ActionIcons.ChevronLeft, "Newer", "amber");
        var older = Pill(ActionIcons.ChevronRight, "Older", "amber");
        var which = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4) };
        which.Classes.Add("caption");
        var pager = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = uses.Count > 1 };
        pager.Children.Add(newer);
        pager.Children.Add(which);
        pager.Children.Add(older);

        var body = new StackPanel { Spacing = 8 };
        var scroll = new ScrollViewer
        {
            Content = body,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };

        var open = Pill(ActionIcons.Comments, "Open in chat", "purple");
        var close = Pill(ActionIcons.Xmark, "Close", "slate");
        var buttons = new ActionRow();
        buttons.Children.Add(close);
        buttons.Children.Add(open);

        // A stack would give the scroller infinite height, so the messages would never scroll.
        var header = new StackPanel { Spacing = 8 };
        header.Children.Add(heading);
        header.Children.Add(place);
        header.Children.Add(pager);
        var frame = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        frame.Children.Add(header);
        frame.Children.Add(buttons);
        frame.Children.Add(scroll);

        var section = new Border { Child = frame, Margin = new Thickness(12) };
        section.Classes.Add("section");
        var page = new Border { Child = section };
        page.Classes.Add("page");

        var window = new Window
        {
            Title = $"{fileName} · context",
            Content = page,
            Width = 760,
            Height = 720,
            MinWidth = 560,
            MinHeight = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Icon = null,
            ShowInTaskbar = false,
        };
        window.Closed += (_, _) => closed = true;
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) window.Close();
        };
        close.Click += (_, _) => window.Close();

        MediaContext? current = null;
        void Fill(FileUse use, MediaContext? ctx)
        {
            current = ctx;
            place.Text = $"{use.Sender ?? "Unknown"} · {use.SentAt.ToString("d MMMM yyyy, HH:mm", CultureInfo.CurrentCulture)} · in {use.ChatTitle}";
            which.Text = $"{index + 1} of {uses.Count:N0}, most recent first";
            newer.IsEnabled = index > 0;
            older.IsEnabled = index < uses.Count - 1;
            open.IsEnabled = ctx is not null;
            body.Children.Clear();
            if (ctx is null)
            {
                body.Children.Add(Note("This message is no longer in the archive."));
                return;
            }

            var aroundHead = new TextBlock { Text = "Around it" };
            aroundHead.Classes.Add("subheading");
            body.Children.Add(aroundHead);
            body.Children.Add(aroundCaption);
            AddRun(body, ctx.Before.Append(ctx.Message).Concat(ctx.After), ctx.Message.Id, bubble);

            var replyHead = new TextBlock { Text = "Replies", Margin = new Thickness(0, 12, 0, 0) };
            replyHead.Classes.Add("subheading");
            body.Children.Add(replyHead);
            body.Children.Add(Note(ctx.Replies.Count == 0
                ? "No message replies to this one."
                : "Messages that quote this one, most recent first."));
            foreach (var reply in ctx.Replies)
            {
                body.Children.Add(bubble(reply));
                var go = Pill(ActionIcons.Comments, "Open this reply", "purple");
                var message = reply;
                go.Click += (_, _) =>
                {
                    result = new FileJump(message.Id, message.ChatId);
                    window.Close();
                };
                go.HorizontalAlignment = HorizontalAlignment.Left;
                go.Margin = new Thickness(0, 0, 0, 8);
                body.Children.Add(go);
            }
            scroll.Offset = new Vector(0, 0);
        }

        async Task ShowUse(int next)
        {
            index = next;
            var mine = ++request;
            newer.IsEnabled = older.IsEnabled = open.IsEnabled = false;
            place.Text = "Reading the messages around this file…";
            var use = uses[index];
            var ctx = await Task.Run(() => load(index));
            if (closed || mine != request) return;
            Fill(use, ctx);
        }

        newer.Click += async (_, _) => { if (index > 0) await ShowUse(index - 1); };
        older.Click += async (_, _) => { if (index < uses.Count - 1) await ShowUse(index + 1); };
        open.Click += (_, _) =>
        {
            if (current is null) return;
            result = new FileJump(current.Message.Id, current.Message.ChatId);
            window.Close();
        };

        Fill(uses[0], await Task.Run(() => load(0)));
        if (closed) return null;
        await window.ShowDialog(owner);
        return result;
    }

    private static void AddRun(StackPanel body, IEnumerable<StoredMessage> messages, long anchorId, Func<StoredMessage, Control> bubble)
    {
        DateTime? day = null;
        foreach (var m in messages)
        {
            if (day != m.SentAt.Date)
            {
                day = m.SentAt.Date;
                var line = new TextBlock
                {
                    Text = day.Value.ToString("dddd, d MMMM yyyy", CultureInfo.CurrentCulture),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 8, 0, 0),
                };
                line.Classes.Add("caption");
                body.Children.Add(line);
            }
            body.Children.Add(m.Id == anchorId ? Anchor(bubble(m)) : bubble(m));
        }
    }

    /// <summary>The message that carries the file, marked in the files colour.</summary>
    private static Control Anchor(Control bubble)
    {
        var mark = new TextBlock { Text = "This file", HorizontalAlignment = HorizontalAlignment.Left };
        mark.Classes.Add("caption");
        mark.Foreground = Palette.Amber.Brush600;
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(mark);
        stack.Children.Add(bubble);
        return new Border
        {
            Child = stack,
            BorderBrush = Palette.Amber.Brush500,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(8, 2),
            Margin = new Thickness(0, 4),
        };
    }

    private static TextBlock Note(string text)
    {
        var note = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        note.Classes.Add("caption");
        return note;
    }

    private static Button Pill(string glyph, string text, string hue)
    {
        var button = new Button { Content = ActionIcons.Label(glyph, text, hue), Margin = new Thickness(0, 4) };
        button.Classes.Add("pill");
        button.Classes.Add(hue);
        return button;
    }
}
