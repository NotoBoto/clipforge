using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipForge.Engine.Montage;

/// <summary>A word and when it is said, in seconds.</summary>
public sealed record Word(double Start, double End, string Text);

/// <summary>Subtitles by words: the whole line, the spoken word in another color (SUB-1…SUB-7).</summary>
public static partial class Subtitles
{
    internal const double Pause = 0.7; // a longer pause ends the showing
    internal const double Hold = 2.0; // a showing takes no longer
    internal const double Shortest = 0.2; // the recognizer gives words without length; they are shown too

    /// <summary>SUB-7: "as heard" -> "as written", a whole word in any case; the punctuation around it stays.</summary>
    public static IReadOnlyList<Word> Replace(IEnumerable<Word> words, IReadOnlyDictionary<string, string> spelling)
    {
        var table = new Dictionary<string, string>(spelling, StringComparer.OrdinalIgnoreCase);
        return [.. words.Select(w =>
        {
            var from = 0;
            var to = w.Text.Length;
            while (from < to && !char.IsLetterOrDigit(w.Text[from]))
            {
                from++;
            }
            while (to > from && !char.IsLetterOrDigit(w.Text[to - 1]))
            {
                to--;
            }
            return table.TryGetValue(w.Text[from..to], out var written) ? w with { Text = w.Text[..from] + written + w.Text[to..] } : w;
        })];
    }

    /// <summary>Words -> showings -> lines. A showing ends at a pause, after two seconds or when the next word has no room.</summary>
    public static IReadOnlyList<IReadOnlyList<IReadOnlyList<Word>>> Split(IEnumerable<Word> words, Func<string, double> width, double lineWidth, int maxLines)
    {
        var showings = new List<List<List<Word>>>();
        foreach (var word in words)
        {
            var lines = showings.LastOrDefault();
            if (lines is null || word.Start - lines[^1][^1].End > Pause || word.End - lines[0][0].Start > Hold)
            {
                showings.Add([[word]]);
            }
            else if (width(Join([.. lines[^1], word])) <= lineWidth)
            {
                lines[^1].Add(word);
            }
            else if (lines.Count < maxLines)
            {
                lines.Add([word]);
            }
            else
            {
                showings.Add([[word]]);
            }
        }
        return showings;
    }

    /// <summary>The ASS file. <paramref name="words"/> are in seconds of the clip.</summary>
    public static string ToAss(IEnumerable<Word> words, Style style, FontWidth font)
    {
        double Width(string text) => font.Measure(text, style.FontSize);

        var shown = words.Select(w => w with { Text = Clean(w.Text) }).Where(w => w.Text.Length > 0)
            .Aggregate(new List<Word>(), (all, w) =>
            {
                // SUB-3: the recognizer cuts a word at its hyphen; a long chain that has no room stays in parts
                if (all.Count > 0 && w.Start - all[^1].End <= Pause && Tail().IsMatch(w.Text) && Width(all[^1].Text + w.Text) <= style.LineWidth)
                    all[^1] = all[^1] with { End = w.End, Text = all[^1].Text + w.Text };
                else
                    all.Add(w);
                return all;
            });
        var showings = Split(shown, Width, style.LineWidth, style.MaxLines);
        var ass = new StringBuilder();
        ass.Append(CultureInfo.InvariantCulture, $"""
            [Script Info]
            ScriptType: v4.00+
            PlayResX: {FfmpegClipRenderer.Width}
            PlayResY: {FfmpegClipRenderer.Height}
            WrapStyle: 2
            ScaledBorderAndShadow: yes

            [V4+ Styles]
            Format: Name, Fontname, Fontsize, PrimaryColour, OutlineColour, Bold, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV
            Style: W,{style.FontName},{style.FontSize},&H00{Style.AssColor(style.TextColor)},&H00{Style.AssColor(style.OutlineColor)},0,1,{style.Outline},0,2,{style.SideMargin},{style.SideMargin},{style.BottomMargin}

            [Events]
            Format: Layer, Start, End, Style, Text

            """);
        for (var n = 0; n < showings.Count; n++)
        {
            var said = showings[n].SelectMany(line => line).ToList();
            // two events at once: libass would stack one over the other
            var limit = n + 1 < showings.Count ? showings[n + 1][0][0].Start : double.PositiveInfinity;
            for (var i = 0; i < said.Count; i++)
            {
                var start = said[i].Start;
                var end = i + 1 < said.Count ? said[i + 1].Start : Math.Min(Math.Max(Math.Min(said[i].End, said[0].Start + Hold), start + Shortest), limit);
                if (end > start)
                {
                    var text = string.Join("\\N", showings[n].Select(line => Line(line, said[i], style, Width)));
                    ass.Append(CultureInfo.InvariantCulture, $"Dialogue: 0,{Time(start)},{Time(end)},W,{text}\n");
                }
            }
        }
        return ass.ToString();
    }

    private static string Line(IReadOnlyList<Word> line, Word spoken, Style style, Func<string, double> width)
    {
        var text = string.Join(' ', line.Select(w => ReferenceEquals(w, spoken)
            ? $"{{\\c&H{Style.AssColor(style.SpokenColor)}&}}{w.Text}{{\\c&H{Style.AssColor(style.TextColor)}&}}"
            : w.Text));
        var wide = width(Join(line));
        if (wide <= style.LineWidth)
        {
            return text;
        }
        var scale = (int)(100 * style.LineWidth / wide); // a single word wider than the line
        return $"{{\\fscx{scale}\\fscy{scale}}}{text}{{\\fscx100\\fscy100}}";
    }

    private static string Join(IEnumerable<Word> words) => string.Join(' ', words.Select(w => w.Text));

    // SUB-6: braces open a tag, a backslash starts a line break. SUB-3: the recognizer writes a scream as hundreds of
    // the same letter; narrowed to the line, such a word is a thin bar.
    private static string Clean(string text) =>
        SameLetters().Replace(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant(), "$1$1$1")
            .Replace('{', '(').Replace('}', ')').Replace('\\', '/');

    [GeneratedRegex(@"(\p{L})\1{3,}")]
    private static partial Regex SameLetters();

    [GeneratedRegex(@"^-[\p{L}\p{Nd}]")]
    private static partial Regex Tail();

    private static string Time(double seconds)
    {
        var hundredths = (long)Math.Round(seconds * 100);
        return string.Create(CultureInfo.InvariantCulture, $"{hundredths / 360000}:{hundredths / 6000 % 60:00}:{hundredths / 100 % 60:00}.{hundredths % 100:00}");
    }
}
