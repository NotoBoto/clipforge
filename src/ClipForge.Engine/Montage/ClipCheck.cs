using System.Globalization;
using System.Text.Json;

namespace ClipForge.Engine.Montage;

/// <summary>FILE-3 for a clip: length ±0.2 s, 1080x1920, the frame rate of the style, sound.</summary>
public static class ClipCheck
{
    private const double Tolerance = 0.2;

    public static async Task RunAsync(Func<IReadOnlyList<string>, CancellationToken, Task<string>> probe, string clip, EditList sheet, CancellationToken cancel)
    {
        var json = await probe(
            ["-v", "error", "-show_entries", "stream=codec_type,width,height,avg_frame_rate,duration", "-of", "json", Path.GetFullPath(clip)], cancel);
        if (Problem(json, sheet.End - sheet.Start, sheet.Style.Fps) is { } problem)
        {
            throw new InvalidDataException($"clip: {problem}");
        }
    }

    /// <summary>What is wrong, by the answer of ffprobe; null if nothing.</summary>
    internal static string? Problem(string json, double seconds, int fps)
    {
        using var answer = JsonDocument.Parse(json);
        var streams = answer.RootElement.GetProperty("streams").EnumerateArray().ToList();
        var video = streams.FirstOrDefault(s => s.GetProperty("codec_type").GetString() == "video");
        var audio = streams.FirstOrDefault(s => s.GetProperty("codec_type").GetString() == "audio");
        if (video.ValueKind == JsonValueKind.Undefined)
        {
            return "no picture";
        }
        if (audio.ValueKind == JsonValueKind.Undefined)
        {
            return "no sound";
        }
        if (video.GetProperty("width").GetInt32() != FfmpegClipRenderer.Width || video.GetProperty("height").GetInt32() != FfmpegClipRenderer.Height)
        {
            return "frame size";
        }
        var rate = video.GetProperty("avg_frame_rate").GetString()!.Split('/').Select(n => double.Parse(n, CultureInfo.InvariantCulture)).ToArray();
        if (!(Math.Abs(rate[0] / rate[1] - fps) < 0.01))
        {
            return "frame rate";
        }
        // Each stream apart: the length of the file is the longer of the two.
        return Off(video) ? "length of the picture" : Off(audio) ? "length of the sound" : null;

        bool Off(JsonElement stream) =>
            !(Math.Abs(double.Parse(stream.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture) - seconds) <= Tolerance);
    }
}
