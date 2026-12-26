using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipForge.Engine.Selection;

/// <param name="Donation">The word belongs to a donation read aloud: a viewer's text, not the streamer's.</param>
public sealed record Word(double Start, double End, string Text, bool Donation = false);

/// <summary>A line of the transcript as the model sees it; clips begin and end on lines.</summary>
public sealed record Line(double Start, double End, string Text, bool Donation)
{
    /// <summary>The text with the label of a donation.</summary>
    public string Said => (Donation ? Prompts.DonationLabel : "") + Text.Trim();
}

public static class Transcript
{
    private sealed record SavedSegment([property: JsonRequired, JsonPropertyName("words")] SavedWord[] Words);

    private sealed record SavedWord(
        [property: JsonRequired, JsonPropertyName("s")] double Start,
        [property: JsonRequired, JsonPropertyName("e")] double End,
        [property: JsonRequired, JsonPropertyName("w")] string Text);

    /// <summary>ASR-2: the words of transcript.jsonl, which the step "speech" writes. No words: no speech (ASR-4).</summary>
    public static List<Word> Read(string path) =>
        [.. File.ReadLines(path)
            .SelectMany(line => JsonSerializer.Deserialize<SavedSegment>(line)!.Words)
            .Select(word => new Word(word.Start, word.End, word.Text))];

    /// <summary>
    /// A line ends at the end of a sentence, at a pause over 1 s, after 15 s, or where a donation begins or ends (SEL-1).
    /// </summary>
    public static List<Line> Lines(IEnumerable<Word> words)
    {
        var lines = new List<Line>();
        foreach (var word in words)
        {
            var text = word.Text.Trim();
            if (lines.Count > 0 && lines[^1] is var last
                && last.Text.Length > 0 && !".?!…".Contains(last.Text[^1])
                && word.Start - last.End <= 1
                && word.End - last.Start <= 15
                && last.Donation == word.Donation)
            {
                lines[^1] = last with { End = word.End, Text = $"{last.Text} {text}" };
            }
            else
            {
                lines.Add(new Line(word.Start, word.End, text, word.Donation));
            }
        }

        return lines;
    }
}
