using System.Text.RegularExpressions;

namespace ClipForge.Engine.Checks;

/// <summary>A word or a piece of speech, seconds from the beginning of the clip.</summary>
internal sealed record Spoken(double Start, double End, string Text);

/// <summary>A text the model is asked about, and where in the clip a phrase of it is.</summary>
internal sealed partial class SpokenText(IReadOnlyList<Spoken> parts)
{
    public string Text { get; } = string.Join(' ', parts.Select(p => p.Text));

    /// <summary>
    /// SAFE-5, the rule of stage01/check13_safety/phrase.py: the words of the quote stand side by side in the same order; case, punctuation
    /// and ё do not count; one word in every full five may be changed, missing or extra. Null: there is no such place.
    /// </summary>
    /// <returns>The place that fits best, the first of equals, with the words of the transcript.</returns>
    public (double From, double To, string Phrase)? Find(string quote)
    {
        var wanted = Words(quote).Select(w => w.Value).ToList();
        if (wanted.Count == 0)
            return null;
        var said = Words(Text);
        // Edits of the first i words of the quote against a stretch that ends at this word, and the word the stretch begins with.
        var row = Enumerable.Range(0, wanted.Count + 1).Select(i => (Edits: i, First: 0)).ToArray();
        var best = (Edits: int.MaxValue, First: 0, Last: 0);
        for (var n = 0; n < said.Count; n++)
        {
            var next = new (int Edits, int First)[row.Length];
            next[0] = (0, n + 1); // a stretch may begin anywhere
            for (var i = 1; i < row.Length; i++)
            {
                var same = (row[i - 1].Edits + (said[n].Value == wanted[i - 1] ? 0 : 1), row[i - 1].First);
                var extra = (row[i].Edits + 1, row[i].First);
                var missing = (next[i - 1].Edits + 1, next[i - 1].First);
                next[i] = new[] { same, extra, missing }.MinBy(x => x.Item1);
            }

            row = next;
            if (row[^1].Edits < best.Edits)
                best = (row[^1].Edits, row[^1].First, n);
        }

        if (best.Edits > wanted.Count / 5)
            return null;
        var (from, to) = (said[best.First].Index, said[best.Last].Index + said[best.Last].Length);
        return (TimeAt(from), TimeAt(to), Text[from..to]);
    }

    private static MatchCollection Words(string text) => Word().Matches(text.ToLowerInvariant().Replace('ё', 'е'));

    /// <summary>Inside a piece by the share of its letters: the second transcript has no times of words.</summary>
    private double TimeAt(int place)
    {
        var begins = 0;
        foreach (var part in parts)
        {
            if (place <= begins + part.Text.Length)
                return Math.Round(part.Start + ((part.End - part.Start) * (place - begins) / Math.Max(1, part.Text.Length)), 2);
            begins += part.Text.Length + 1;
        }

        return parts[^1].End;
    }

    [GeneratedRegex("[a-zа-я0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();
}
