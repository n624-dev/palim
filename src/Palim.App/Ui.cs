using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Palim.Core;

namespace Palim.App;

/// <summary>Small helpers so the views read as a description of the screen.</summary>
internal static class Ui
{
    public static Style Style(string key) => (Style)Application.Current.Resources[key];

    public static TextBlock Text(string text, string? style = null, bool center = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (style != null) block.Style = Style(style);
        if (center) { block.HorizontalAlignment = HorizontalAlignment.Center; block.TextAlignment = TextAlignment.Center; }
        return block;
    }

    public static StackPanel Stack(double spacing, params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = spacing };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    public static StackPanel Row(double spacing, params UIElement[] children)
    {
        var panel = Stack(spacing, children);
        panel.Orientation = Orientation.Horizontal;
        return panel;
    }

    /// <summary>One row; a width of zero takes the rest of the space, a negative one sizes to the content.</summary>
    public static Grid Columns(double spacing, params (FrameworkElement Element, double Width)[] cells)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        for (var i = 0; i < cells.Length; i++)
        {
            var (element, width) = cells[i];
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new GridLength(1, GridUnitType.Star) : width < 0 ? GridLength.Auto : new GridLength(width) });
            element.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(element, i);
            grid.Children.Add(element);
        }
        return grid;
    }

    public static Border Card(UIElement child) => new() { Style = Style("Card"), Child = child };

    public static FontIcon Icon(string glyph, double size = 20, string? style = null)
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = size };
        if (style != null) icon.Style = Style(style);
        return icon;
    }

    public static Button Button(string text, Action click, bool accent = false)
    {
        var button = new Button { Content = text };
        if (accent) button.Style = Style("AccentButtonStyle");
        button.Click += (_, _) => click();
        return button;
    }

    public static HyperlinkButton Link(string text, Action click)
    {
        var link = new HyperlinkButton { Content = text };
        link.Click += (_, _) => click();
        return link;
    }

    public static ScrollViewer Scroll(UIElement content, double maxWidth = 680) => new()
    {
        Content = new Grid { Padding = new Thickness(32, 16, 32, 24), Children = { new Border { MaxWidth = maxWidth, Child = content, VerticalAlignment = VerticalAlignment.Center } } }
    };

    /// <summary>The path as the user knows it: the OneDrive folder's own location is left out.</summary>
    public static string ShortPath(string path)
    {
        foreach (var variable in new[] { "OneDriveCommercial", "OneDrive", "OneDriveConsumer" })
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } root && path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return "OneDrive" + path[root.Length..];
        return path;
    }

    /// <summary>A path on one line that loses its middle when the space is short; the tooltip has all of it.</summary>
    public static FrameworkElement PathText(string path, string? style = null, string? tooltip = null)
    {
        var shown = ShortPath(path);
        var block = new TextBlock { Text = shown, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(block, tooltip ?? path);
        // The holder takes the column's width, which does not change with the text inside it.
        var holder = new Grid { Children = { block } };
        var probe = new TextBlock();
        if (style != null) block.Style = probe.Style = Style(style);
        probe.TextWrapping = TextWrapping.NoWrap;
        holder.SizeChanged += (_, args) => block.Text = Core.PathText.ShortenMiddle(shown, candidate =>
        {
            probe.Text = candidate;
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return probe.DesiredSize.Width <= args.NewSize.Width;
        });
        return holder;
    }

    /// <summary>One line of a pending list. Most reasons already name the file.</summary>
    public static string Pending(PendingFile file) => file.Reason.Contains(file.RelativePath, StringComparison.OrdinalIgnoreCase)
        ? file.Reason : $"{file.RelativePath} — {file.Reason}";

    /// <summary>A screen title for one folder. A shared name gets its destination on a second line.</summary>
    public static FrameworkElement Heading(FolderSession session, TextBlock title) =>
        session.Name == session.FolderName ? title : Stack(2, title, PathText(session.Profile.BackupDirectory, "Sub"));

    public static string Describe(FolderSession session) => session.Health switch
    {
        FolderHealth.UpToDate when session.PendingCount > 0 => FolderSession.WaitingText(session.PendingCount),
        FolderHealth.Copying when session.Progress is { Total: > 0 } p => L.F($"コピー中 {Math.Min(p.Done + 1, p.Total)} / {p.Total}"),
        FolderHealth.Copying => L.T("確認中…"),
        FolderHealth.UpToDate => session.Status!.LastScanUtc is { } at
            ? L.F($"最新です ・ {session.Status.TrackedFiles}ファイル ・ {at.ToLocalTime():H:mm}") : L.T("最新です"),
        FolderHealth.Paused => L.T("一時停止中"),
        FolderHealth.Restoring => L.T("復元の途中です"),
        FolderHealth.NotReady => L.T("最初のコピーが終わっていません"),
        _ => session.Problem ?? L.T("確認が必要です")
    };
}

/// <summary>Spinner while copying, a check when up to date, and a distinct mark for everything else.</summary>
internal sealed class StatusMark : Grid
{
    private readonly ProgressRing ring;
    private readonly FontIcon icon;
    private readonly double size;

    public StatusMark(double size)
    {
        this.size = size;
        Width = Height = size;
        ring = new ProgressRing { IsActive = false, Width = size, Height = size, MinWidth = 0, MinHeight = 0 };
        icon = new FontIcon { FontSize = size * 0.85 };
        Children.Add(ring);
        Children.Add(icon);
    }

    public void Show(FolderHealth? health)
    {
        var busy = health == FolderHealth.Copying;
        ring.IsActive = busy;
        ring.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        icon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        var (glyph, style) = health switch
        {
            FolderHealth.UpToDate => (size > 40 ? "\uE930" : "\uE73E", "Good"),
            FolderHealth.Paused => ("\uE769", "Warn"),
            FolderHealth.Restoring => ("\uE7A7", "Warn"),
            null => ("\uE8B7", null),
            _ => ("\uE7BA", "Warn")
        };
        icon.Glyph = glyph;
        icon.Style = style == null ? null : Ui.Style(style);
    }
}
