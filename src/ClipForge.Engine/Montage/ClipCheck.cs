using System.Globalization;
using System.Text.Json;

namespace ClipForge.Engine.Montage;

/// <summary>FILE-3 for a clip: length ±0.2 s, 1080x1920, the frame rate of the style, sound.</summary>
public static class ClipCheck
{
    private const double Tolerance = 0.2;

    public static async Task RunAsync(Func<IReadOnlyList<string>, CancellationToken, Task<string>> probe, string clip, EditList sheet, CancellationToken cancel)
    {
        var json = await probe(Arguments(clip), cancel);
        if (Problem(json, sheet.End - sheet.Start, sheet.Style.Fps) is { } problem)
        {
            throw new InvalidDataException($"clip: {problem}");
        }
    }

    internal static string[] Arguments(string clip) =>
        ["-v", "error", "-show_entries", "stream=codec_type,width,height,avg_frame_rate,duration", "-of", "json", Path.GetFullPath(clip)];

    /// <summary>In the same answer, after it was found right.</summary>
    internal static double PictureLength(string json)
    {
        using var answer = JsonDocument.Parse(json);
        return Length(answer.RootElement.GetProperty("streams").EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "video"));
    }

    private static double Length(JsonElement stream) => double.Parse(stream.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);

    /// <summary>What is wrong, by the answer of ffprobe; null if nothing.</summary>
    /// <param name="shorter">By how much the clip may be shorter than its list: the recording itself may have ended earlier, and its video may be deleted by now.</param>
    internal static string? Problem(string json, double seconds, int fps, double shorter = 0)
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
        var (picture, sound) = (Length(video), Length(audio));
        return Off(picture) ? "length of the picture" : Off(sound) || Math.Abs(picture - sound) > 2 * Tolerance ? "length of the sound" : null;

        bool Off(double length) => !(length - seconds <= Tolerance && seconds - length <= Tolerance + shorter);
    }
}
