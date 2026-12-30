using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipForge.Engine.Selection;

/// <param name="Donation">The word belongs to a donation read aloud: a viewer's text, not the streamer's.</param>
/// <param name="Confidence">Of the recognizer, 0 to 1; null when the transcript has none. Decimal: a mean of 0.85 is 0.85 (SEL-15).</param>
public sealed record Word(double Start, double End, string Text, bool Donation = false, decimal? Confidence = null);

/// <summary>A line of the transcript as the model sees it; clips begin and end on lines.</summary>
public sealed record Line(double Start, double End, string Text, bool Donation)
{
    /// <summary>The text with the label of a donation.</summary>
    public string Said => (Donation ? Prompts.DonationLabel : "") + Text.Trim();
}

public static class Transcript
{
    private sealed record SavedSegment([property: JsonPropertyName("words")] SavedWord?[]? Words);

    private sealed record SavedWord(
        [property: JsonRequired, JsonPropertyName("s")] double Start,
        [property: JsonRequired, JsonPropertyName("e")] double End,
        [property: JsonPropertyName("w")] string? Text,
        [property: JsonPropertyName("p")] decimal? Confidence);

    /// <summary>ASR-2: the words of transcript.jsonl, which the step "speech" writes. No words: no speech (ASR-4).</summary>
    /// <exception cref="InvalidDataException">A line of another format; its number, without the text (LOG-2).</exception>
    public static List<Word> Read(string path) => [.. File.ReadLines(path).SelectMany((line, i) => Words(line)
        ?? throw new InvalidDataException($"{Path.GetFileName(path)}: строка {i + 1} не того вида"))];

    private static List<Word>? Words(string line)
    {
        try
        {
            var words = JsonSerializer.Deserialize<SavedSegment>(line)?.Words;
            return words is null || words.Any(word => word?.Text is null)
                ? null
                : [.. words.Select(word => new Word(word!.Start, word.End, word.Text!, Confidence: word.Confidence))];
        }
        catch (JsonException)
        {
            return null;
        }
    }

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
