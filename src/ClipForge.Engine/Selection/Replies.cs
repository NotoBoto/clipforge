using System.Text.Json;
using System.Text.RegularExpressions;
using ClipForge.Engine.Data;

namespace ClipForge.Engine.Selection;

/// <summary>What the model proposed in pass 2, before the borders are fitted.</summary>
public sealed record Proposal(double Start, double End, int Score, string Reason);

/// <summary>
/// Replies of the model. Null everywhere means "not the expected JSON", which is not the same as "no clips" (SEL-14).
/// </summary>
public static partial class Replies
{
    /// <summary>Pass 1: the score of a window.</summary>
    public static (int Score, string Reason)? First(string reply) =>
        Parse(reply) is { } o && Score(o, "score") is { } score ? (score, Text(o, "reason").Trim()) : null;

    /// <summary>Pass 2: clips of a window; one without numbers is skipped, and if all are such, the reply is not readable. The caption is not read (SEL-5).</summary>
    public static List<Proposal>? Second(string reply)
    {
        if (Parse(reply) is not { } o || !o.TryGetProperty("clips", out var clips) || clips.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<Proposal> read = [.. from c in clips.EnumerateArray()
                               where c.ValueKind == JsonValueKind.Object
                               let score = Score(c, "score")
                               let start = Number(c, "start")
                               let end = Number(c, "end")
                               where score != null && start != null && end != null
                               select new Proposal(start.Value, end.Value, score.Value, Text(c, "reason").Trim())];
        return read.Count == 0 && clips.GetArrayLength() > 0 ? null : read;
    }

    /// <summary>Are two neighbours about one topic.</summary>
    public static bool? SameTopic(string reply) =>
        Parse(reply) is { } o
        && o.TryGetProperty("same_topic", out var same) && same.ValueKind is JsonValueKind.True or JsonValueKind.False
        && o.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
            ? same.GetBoolean()
            : null;

    /// <summary>The caption without the quotes around it and the full stop; empty is a good answer (CAP-4).</summary>
    public static string? Caption(string reply) =>
        Parse(reply) is { } o && o.TryGetProperty("caption", out var caption) && caption.ValueKind == JsonValueKind.String
            ? Text(o, "caption").Trim([.. " .\"«»“”„"])
            : null;

    /// <summary>SAFE-4, either question about the speech: every danger with its quote; "none" is not one.</summary>
    public static List<(FindingCategory Category, string Quote)>? Dangers(string reply)
    {
        if (Parse(reply) is not { } o || !o.TryGetProperty("findings", out var findings) || findings.ValueKind != JsonValueKind.Array)
            return null;
        var read = new List<(FindingCategory, string)>();
        foreach (var finding in findings.EnumerateArray())
        {
            if (finding.ValueKind != JsonValueKind.Object || !finding.TryGetProperty("quote", out var quote) || quote.ValueKind != JsonValueKind.String)
                return null;
            FindingCategory? category = Text(finding, "category") switch
            {
                "none" => null,
                "slur" => FindingCategory.Hate,
                "personal" => FindingCategory.PersonalData,
                "violence" => FindingCategory.Threat,
                "self_harm" => FindingCategory.SelfHarm,
                "drugs" => FindingCategory.Drugs,
                "gambling" => FindingCategory.Betting,
                "sexual" => FindingCategory.Sexual,
                "extremism" => FindingCategory.Extremism,
                "other" => FindingCategory.OtherTopic,
                _ => FindingCategory.Unreadable,
            };
            if (category == FindingCategory.Unreadable)
                return null;
            if (category is { } danger)
                read.Add((danger, Text(finding, "quote")));
        }

        return read;
    }

    /// <summary>The JSON object of a reply: reasoning blocks, code fences and chatter around it are dropped.</summary>
    private static JsonElement? Parse(string reply)
    {
        reply = Reasoning().Replace(reply, "");
        int a = reply.IndexOf('{'), b = reply.LastIndexOf('}');
        if (a < 0 || b < a)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<JsonElement>(reply[a..(b + 1)]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double? Number(JsonElement o, string name) =>
        o.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : null;

    // Math.Round without arguments: a half goes to the even number, as in Python.
    private static int? Score(JsonElement o, string name) =>
        Number(o, name) is { } x ? (int)Math.Clamp(Math.Round(x), 0, 100) : null;

    private static string Text(JsonElement o, string name)
    {
        try
        {
            return o.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString()! : "";
        }
        catch (InvalidOperationException)
        {
            return "";  // half of a smiley ("\\ud83d"): valid JSON, but not a string
        }
    }

    [GeneratedRegex("<think>.*?</think>", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Reasoning();
}
