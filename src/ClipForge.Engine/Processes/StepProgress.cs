using System.Text.Json;

namespace ClipForge.Engine.Processes;

/// <summary>RUN-4: a progress line of a Python step, <c>{"done": 12, "total": 340}</c>.</summary>
public sealed record StepProgress(long Done, long? Total)
{
    /// <summary>Null: not a progress line.</summary>
    public static StepProgress? Parse(string line)
    {
        if (!line.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(line);
            if (!json.RootElement.TryGetProperty("done", out var done) || done.ValueKind != JsonValueKind.Number || !done.TryGetInt64(out var count))
            {
                return null;
            }

            return new StepProgress(
                count,
                json.RootElement.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number && total.TryGetInt64(out var all) ? all : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
