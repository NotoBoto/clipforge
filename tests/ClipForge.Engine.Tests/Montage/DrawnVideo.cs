using System.Diagnostics;
using System.Globalization;
using ClipForge.Engine.Montage;

namespace ClipForge.Engine.Tests.Montage;

/// <summary>Videos drawn by ffmpeg, clips made of them and their frames. The folder name has all that a path may break on.</summary>
internal sealed class DrawnVideo : IDisposable
{
    public const string Silence = "anullsrc=r=48000:cl=stereo";

    private readonly string _folder = Directory.CreateTempSubdirectory("clip's, [папка]; ").FullName;

    public List<string> Started { get; } = [];

    public string PathOf(string name) => Path.Combine(_folder, name);

    public async Task<string> Draw(string picture, string sound, double seconds, string? tags = null, string name = "source.mkv")
    {
        var video = PathOf(name);
        string[] input = tags is null ? [] : ["-i", tags];
        string[] marks = tags is null ? [] : ["-map_metadata", "0", "-map_chapters", "0", "-metadata:s:v", "title=secret stream"];
        await Run("ffmpeg", ["-v", "error", "-nostdin", "-y", .. input, "-filter_complex", $"{picture}[v];{sound}[a]", "-map", "[v]", "-map", "[a]",
            .. marks, "-t", seconds.ToString(CultureInfo.InvariantCulture), "-fps_mode", "passthrough", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "10",
            "-pix_fmt", "yuv420p", "-c:a", "pcm_s16le", video], default);
        return video;
    }

    public async Task<string> Render(string video, EditList sheet, string name = "clip.part.mp4")
    {
        var clip = PathOf(name);
        await new FfmpegClipRenderer("ffmpeg", "ffprobe", null) { Started = Started.Add }.RenderAsync(video, sheet, PathOf("subs.ass"), clip, default);
        return clip;
    }

    /// <summary>Frames of a video, scaled, three bytes a pixel: the ones with the given numbers or all.</summary>
    public async Task<List<Frame>> Frames(string video, int width, int height, params int[] numbers)
    {
        var filter = numbers.Length == 0 ? "null" : $"select='{string.Join('+', numbers.Select(n => $"eq(n,{n})"))}'";
        var raw = PathOf("frames.raw");
        await Run("ffmpeg", ["-v", "error", "-nostdin", "-y", "-i", video, "-vf", $"{filter},scale={width}:{height}:flags=neighbor", "-fps_mode", "passthrough",
            "-pix_fmt", "rgb24", "-f", "rawvideo", raw], default);
        return [.. (await File.ReadAllBytesAsync(raw)).Chunk(width * height * 3).Select(b => new Frame(b, width))];
    }

    /// <summary>Seconds at which sound begins after silence.</summary>
    public async Task<List<double>> Clicks(string video)
    {
        var raw = PathOf("sound.raw");
        await Run("ffmpeg", ["-v", "error", "-nostdin", "-y", "-i", video, "-ac", "1", "-ar", "48000", "-f", "s16le", raw], default);
        var bytes = await File.ReadAllBytesAsync(raw);
        var clicks = new List<double>();
        var last = -48000;
        for (var i = 0; i < bytes.Length / 2; i++)
        {
            if (Math.Abs((int)BitConverter.ToInt16(bytes, 2 * i)) > 5000)
            {
                if (i - last > 12000)
                {
                    clicks.Add(i / 48000.0);
                }
                last = i;
            }
        }
        return clicks;
    }

    public static async Task<string> Run(string program, IReadOnlyList<string> arguments, CancellationToken cancel)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var errors = process.StandardError.ReadToEndAsync(cancel);
        var output = await process.StandardOutput.ReadToEndAsync(cancel);
        await process.WaitForExitAsync(cancel);
        return process.ExitCode == 0 ? output : throw new InvalidOperationException($"{program}: {await errors}");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}

internal sealed record Frame(byte[] Bytes, int Width)
{
    /// <summary>The color of a pixel in words: r, g, b, w, k (black) or ? for anything between.</summary>
    public char Color(int x, int y)
    {
        var at = 3 * (y * Width + x);
        return (Level(Bytes[at]), Level(Bytes[at + 1]), Level(Bytes[at + 2])) switch
        {
            (1, 0, 0) => 'r',
            (0, 1, 0) => 'g',
            (0, 0, 1) => 'b',
            (1, 1, 1) => 'w',
            (0, 0, 0) => 'k',
            _ => '?',
        };

        static int Level(byte value) => value > 200 ? 1 : value < 55 ? 0 : -1;
    }
}
