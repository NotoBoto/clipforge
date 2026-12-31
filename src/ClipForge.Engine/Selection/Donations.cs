using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClipForge.Engine.Selection;

/// <summary>A donation shown on the screen; times are seconds of the recording.</summary>
public sealed record ShownDonation(double Start, double End, string Text);

/// <summary>DON-3…DON-5: which words of the speech are the text of a donation read aloud. From stage01/check15_donations/run.py at 2259e5a.</summary>
public static partial class Donations
{
    private const double Before = 4, After = 30; // seconds around the time the donation is on the screen
    private const int MinBlock = 4; // letters: shorter common pieces of the two texts are chance
    private const int Gap = 4; // word index distance between two common pieces of one reading
    private const int MinLetters = 8;
    private const int Long = 10; // marked when half of the text is found or one common piece is this long

    /// <summary>DON-3: the reply of the model; null: it is not readable.</summary>
    public static (string Header, string Text)? Reply(string reply)
    {
        try
        {
            using var json = JsonDocument.Parse(reply);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("header", out var header) && header.ValueKind == JsonValueKind.String
                && json.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                    ? (header.GetString()!, text.GetString()!)
                    : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) // the second: half of a smiley ("\\ud83d"), as in Replies
        {
            return null;
        }
    }

    /// <summary>DON-4: a line without a sum is not a donation, and a voice message has no text to look for.</summary>
    public static bool HasText(string header, string text) =>
        Sum().IsMatch(header) && Tokens(text) is not [] and not ["голосовое", "сообщение"];

    public static List<Word> Mark(IReadOnlyList<Word> words, IEnumerable<ShownDonation> shown)
    {
        var marked = words.ToList();
        foreach (var donation in shown)
        {
            // A word of the recognizer can hold several tokens ("кто-то") or none ("-").
            var said = words.Select((word, index) => (word, index))
                .Where(w => donation.Start - Before <= w.word.Start && w.word.Start <= donation.End + After)
                .SelectMany(w => Tokens(w.word.Text).Select(token => (Token: token, w.index))).ToList();
            if (Match([.. said.Select(s => s.Token)], Tokens(donation.Text)) is not var (first, last))
                continue;
            for (var i = said[first].index; i <= said[last].index; i++)
                marked[i] = marked[i] with { Donation = true };
        }

        return marked;
    }

    internal static string[] Tokens(string text) => [.. Token().Matches(text.ToLowerInvariant().Replace('ё', 'е')).Select(m => m.Value)];

    /// <summary>
    /// The first and the last token of <paramref name="said"/> that read <paramref name="shown"/> out. Letters are compared,
    /// not words: both texts come with mistakes. A long common piece is enough: the streamer may talk over the rest.
    /// </summary>
    internal static (int First, int Last)? Match(string[] said, string[] shown)
    {
        var (a, b) = (string.Join(' ', said), string.Join(' ', shown));
        var starts = new List<int>(); // letter offset of every word of `said`
        foreach (var word in said)
            starts.Add(starts.Count == 0 ? 0 : starts[^1] + said[starts.Count - 1].Length + 1);
        int WordAt(int letter) => starts.FindLastIndex(s => s <= letter);
        int First(Block m) => WordAt(m.A + (a[m.A] == ' ' ? 1 : 0)); // a piece may begin with the gap before a word
        int Last(Block m) => WordAt(m.A + m.Size - 1 - (a[m.A + m.Size - 1] == ' ' ? 1 : 0));
        int Letters(Block m) => a.AsSpan(m.A, m.Size).Length - a.AsSpan(m.A, m.Size).Count(' ');

        var chains = new List<List<Block>>(); // pieces that follow each other closely; a stray one far away is a chain of its own
        foreach (var block in Blocks(a, b).Where(m => Letters(m) >= MinBlock))
        {
            if (chains.Count > 0 && First(block) - Last(chains[^1][^1]) <= Gap)
                chains[^1].Add(block);
            else
                chains.Add([block]);
        }

        if (chains.MaxBy(c => c.Sum(Letters)) is not { } best)
            return null;
        var letters = best.Sum(Letters);
        return letters < MinLetters || (letters * 2 < b.Length - b.Count(c => c == ' ') && best.Max(Letters) < Long)
            ? null
            : (First(best[0]), Last(best[^1]));
    }

    internal readonly record struct Block(int A, int B, int Size);

    /// <summary>get_matching_blocks of Python's difflib.SequenceMatcher(None, a, b, autojunk=False), without the empty last one.</summary>
    internal static List<Block> Blocks(string a, string b)
    {
        var found = new List<Block>();
        Find(0, a.Length, 0, b.Length);
        var joined = new List<Block>();
        foreach (var block in found)
        {
            if (joined.Count > 0 && joined[^1] is var last && last.A + last.Size == block.A && last.B + last.Size == block.B)
                joined[^1] = last with { Size = last.Size + block.Size };
            else
                joined.Add(block);
        }

        return joined;

        void Find(int fromA, int toA, int fromB, int toB)
        {
            var best = new Block(fromA, fromB, 0); // the longest; of equal ones the first in a, then in b
            var lengths = new int[toB - fromB + 1];
            for (var i = fromA; i < toA; i++)
            {
                for (var (j, diagonal) = (fromB, 0); j < toB; j++)
                {
                    var length = a[i] == b[j] ? diagonal + 1 : 0;
                    (diagonal, lengths[j - fromB + 1]) = (lengths[j - fromB + 1], length);
                    if (length > best.Size)
                        best = new(i - length + 1, j - length + 1, length);
                }
            }

            if (best.Size == 0)
                return;
            Find(fromA, best.A, fromB, best.B);
            found.Add(best);
            Find(best.A + best.Size, toA, best.B + best.Size, toB);
        }
    }

    [GeneratedRegex("[a-zа-я0-9]+")]
    private static partial Regex Token();

    /// <summary>The end of «имя - сумма валюта»: a code of three or four letters or a sign, before the number or after it. A code of four letters
    /// needs the dash before the sum: without it more nicknames that end in a digit and letters would be sums.</summary>
    [GeneratedRegex(@"(?:[₽$€]\s*\d[\d\s.,]*|\d[\d\s.,]*(?:[₽$€]|[A-Za-z]{3})|\s[-–—]\s*\d[\d\s.,]*[A-Za-z]{4})\s*$")]
    private static partial Regex Sum();
}
