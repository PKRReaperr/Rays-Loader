using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using RaysLoader.Services;

namespace RaysLoader.Views;

/// <summary>Draws parsed release notes with the app's own text styles. It loads nothing from the network.</summary>
internal static class ReleaseNotesView
{
    private const double BlockSpacing = 12;
    private const double ListItemSpacing = 6;
    private const double ListIndent = 20;

    public static void Fill(StackPanel panel, ReleaseNotes notes)
    {
        panel.Children.Clear();
        ReleaseNoteBlock? previous = null;
        foreach (var block in notes.Blocks)
        {
            var element = Create(block);
            element.Margin = new Thickness(
                block.Kind is ReleaseNoteBlockKind.ListItem ? block.Level * ListIndent : 0,
                TopMargin(previous, block), 0, 0);
            panel.Children.Add(element);
            previous = block;
        }

        if (notes.IsEmpty) panel.Children.Add(CreateText("RlCaptionTextStyle", "This version has no release notes."));
        else if (notes.IsTruncated)
        {
            var more = CreateText("RlCaptionTextStyle", "The rest of the release notes is on GitHub.");
            more.Margin = new Thickness(0, BlockSpacing, 0, 0);
            panel.Children.Add(more);
        }
    }

    private static double TopMargin(ReleaseNoteBlock? previous, ReleaseNoteBlock block) => (previous?.Kind, block.Kind) switch
    {
        (null, _) => 0,
        (_, ReleaseNoteBlockKind.Heading) => 20,
        (ReleaseNoteBlockKind.ListItem, ReleaseNoteBlockKind.ListItem) => ListItemSpacing,
        (ReleaseNoteBlockKind.Heading, _) => 8,
        _ => BlockSpacing,
    };

    private static FrameworkElement Create(ReleaseNoteBlock block)
    {
        switch (block.Kind)
        {
            case ReleaseNoteBlockKind.Heading:
                var heading = CreateText("RlSectionTitleTextStyle", block.Spans);
                if (block.Level > 2)
                {
                    heading.FontSize = 14;
                    heading.LineHeight = 20;
                }
                // The window has a level 1 heading and a level 2 heading above the notes.
                AutomationProperties.SetHeadingLevel(heading, block.Level > 2 ? AutomationHeadingLevel.Level4 : AutomationHeadingLevel.Level3);
                return heading;
            case ReleaseNoteBlockKind.ListItem:
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 12 });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(CreateText("RlCaptionTextStyle", block.Marker));
                var item = CreateBody(block.Spans);
                Grid.SetColumn(item, 1);
                row.Children.Add(item);
                return row;
            case ReleaseNoteBlockKind.Code:
                var code = CreateText("RlMonoTextStyle", block.Spans);
                code.TextWrapping = TextWrapping.Wrap;
                code.TextTrimming = TextTrimming.None;
                return new Border { Style = Resource<Style>("RlPanelStyle"), Padding = new Thickness(12), Child = code };
            case ReleaseNoteBlockKind.Rule:
                // A panel with a style, so that its colour follows the theme of the dialog.
                return new Border { Style = Resource<Style>("RlPanelStyle"), Padding = new Thickness(0), CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(0, 1, 0, 0), Height = 1 };
            default:
                return CreateBody(block.Spans);
        }
    }

    private static TextBlock CreateBody(IReadOnlyList<ReleaseNoteSpan> spans)
    {
        var text = CreateText("RlBodyTextStyle", spans);
        text.FontSize = 14;
        text.LineHeight = 22;
        return text;
    }

    private static TextBlock CreateText(string style, string text) => new() { Style = Resource<Style>(style), Text = text };

    private static TextBlock CreateText(string style, IReadOnlyList<ReleaseNoteSpan> spans)
    {
        var text = new TextBlock { Style = Resource<Style>(style), IsTextSelectionEnabled = true };
        foreach (var span in spans)
        {
            if (span.Link is null)
            {
                AddLines(text.Inlines, span);
                continue;
            }
            var link = new Hyperlink { NavigateUri = span.Link };
            AddLines(link.Inlines, span);
            text.Inlines.Add(link);
        }
        return text;
    }

    private static void AddLines(InlineCollection inlines, ReleaseNoteSpan span)
    {
        var lines = span.Text.Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            if (index > 0) inlines.Add(new LineBreak());
            if (lines[index].Length == 0) continue;
            var run = new Run { Text = lines[index] };
            if (span.Bold) run.FontWeight = FontWeights.SemiBold;
            if (span.Italic) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
            if (span.Code) run.FontFamily = Resource<FontFamily>("RlMonoFont");
            inlines.Add(run);
        }
    }

    private static T Resource<T>(string key) => (T)Application.Current.Resources[key];
}
