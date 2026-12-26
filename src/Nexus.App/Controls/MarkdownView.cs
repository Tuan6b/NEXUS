using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Media;

namespace Nexus.App.Controls;

// What agents actually send: paragraphs, headings, lists, fenced code, `code`, **bold**, links.
// ponytail: tables, images and nested lists show as their plain text; swap in a markdown
// library if agents start leaning on them.
public sealed partial class MarkdownView : StackPanel
{
    public static readonly StyledProperty<string> TextProperty = AvaloniaProperty.Register<MarkdownView, string>(nameof(Text), "");
    public string Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    public sealed record Block(string Kind, string Text); // p | h | li | code

    private List<Block> _shown = [];

    public MarkdownView() => Spacing = 10;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property != TextProperty) return;
        var blocks = Parse(Text ?? "");
        // While a reply streams in only its last block changes: keep the rest (and any selection).
        var same = 0;
        while (same < blocks.Count && same < _shown.Count && blocks[same] == _shown[same]) same++;
        Children.RemoveRange(same, Children.Count - same);
        foreach (var b in blocks.Skip(same)) Children.Add(Build(b));
        _shown = blocks;
    }

    public static List<Block> Parse(string text)
    {
        var blocks = new List<Block>();
        var para = new List<string>();
        void Flush() { if (para.Count > 0) blocks.Add(new("p", string.Join("\n", para))); para.Clear(); }
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var t = line.Trim();
            if (t.StartsWith("```", StringComparison.Ordinal))
            {
                Flush();
                var code = new List<string>();
                for (i++; i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal); i++) code.Add(lines[i]);
                blocks.Add(new("code", string.Join("\n", code)));
            }
            else if (t.Length == 0) Flush();
            else if (Heading().Match(t) is { Success: true } h) { Flush(); blocks.Add(new("h", h.Groups[1].Value)); }
            else if (Item().Match(line) is { Success: true } li)
            {
                Flush();
                blocks.Add(new("li", $"{li.Groups[1].Value}{(li.Groups[2].Value is "-" or "*" or "+" ? "•" : li.Groups[2].Value)}\t{li.Groups[3].Value}"));
            }
            else para.Add(t);
        }
        Flush();
        return blocks;
    }

    private static Control Build(Block b)
    {
        switch (b.Kind)
        {
            case "code":
                var code = new SelectableTextBlock { Text = b.Text, Classes = { "mono" }, LineHeight = 20 };
                return new Border
                {
                    Classes = { "code" },
                    Child = new ScrollViewer { Content = code, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled },
                };
            case "li":
                var parts = b.Text.Split('\t', 2);
                var marker = parts[0].TrimStart();
                var grid = new Grid { ColumnDefinitions = new("20,*"), Margin = new(Math.Min(4, (parts[0].Length - marker.Length) / 2) * 16, 0, 0, -6) };
                var body = Inline(parts[1]);
                Grid.SetColumn(body, 1);
                grid.Children.Add(new TextBlock { Text = marker, LineHeight = 23, FontSize = 14.5, Classes = { "dim3" } });
                grid.Children.Add(body);
                return grid;
            default:
                var tb = Inline(b.Text);
                if (b.Kind == "h") { tb.FontWeight = FontWeight.SemiBold; tb.FontSize = 16; tb.Margin = new(0, 6, 0, 0); }
                return tb;
        }
    }

    private static SelectableTextBlock Inline(string text)
    {
        var tb = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14.5, LineHeight = 23 };
        var at = 0;
        foreach (Match m in Span().Matches(text))
        {
            if (m.Index > at) tb.Inlines!.Add(new Run(text[at..m.Index]));
            if (m.Groups[1].Success) tb.Inlines!.Add(new Run(m.Groups[1].Value) { FontFamily = Mono, FontSize = 13 });
            else if (m.Groups[2].Success) tb.Inlines!.Add(new Run(m.Groups[2].Value) { FontWeight = FontWeight.SemiBold });
            else tb.Inlines!.Add(new Run($"{m.Groups[3].Value} ({m.Groups[4].Value})"));
            at = m.Index + m.Length;
        }
        if (at == 0) tb.Text = text;
        else if (at < text.Length) tb.Inlines!.Add(new Run(text[at..]));
        return tb;
    }

    private static readonly FontFamily Mono = new("avares://Nexus.App/Assets/Fonts#JetBrains Mono, Cascadia Mono, Consolas");

    [GeneratedRegex(@"^#{1,6}\s+(.+?)\s*#*$")] private static partial Regex Heading();
    [GeneratedRegex(@"^(\s*)([-*+]|\d{1,3}[.)])\s+(.*)$")] private static partial Regex Item();
    [GeneratedRegex(@"`([^`\n]+)`|\*\*([^*\n]+)\*\*|\[([^\]\n]+)\]\((https?://[^)\s]+)\)")] private static partial Regex Span();
}
