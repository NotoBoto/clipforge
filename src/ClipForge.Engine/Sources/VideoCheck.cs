using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Sources;

/// <summary>FILE-3 for the video of a recording: what ffprobe sees in the file.</summary>
/// <param name="Picture">Seconds; <paramref name="Whole"/> is the longer of the picture and the sound.</param>
internal sealed record VideoCheck(double Picture, double Whole, int Height, double Fps)
{
    private const double Seconds = 5, Frames = 2;

    /// <summary>Null: the file cannot be read as a video. <see cref="RefusedException"/>: ffprobe did not work, nothing is known about the file.</summary>
    public static async Task<VideoCheck?> ProbeAsync(string ffprobe, string file, HangLimit hang, CancellationToken cancel)
    {
        var answer = new StringBuilder();
        ProgramResult result;
        try
        {
            // No log: ffprobe repeats the path and the tags of the file.
            result = await RunningProgram.RunAsync(new ProgramStart(ffprobe,
                ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=height,avg_frame_rate,duration:format=duration", "-of", "json", file])
            {
                Hang = hang,
                OnOutput = line => answer.AppendLine(line),
            }, log: null, cancel);
        }
        catch (Win32Exception e)
        {
            throw new SettingsException("не удалось запустить программу по пути ffprobe из settings.json", e);
        }

        if (StepResult.Of(result) is not null)
            return result.End == ProgramEnd.Exited ? null : throw new RefusedException("ffprobe завис на проверке видео и закрыт");
        try
        {
            using var json = JsonDocument.Parse(answer.ToString());
            var picture = json.RootElement.GetProperty("streams").EnumerateArray().First();
            var whole = Number(json.RootElement.GetProperty("format").GetProperty("duration"));
            var rate = picture.GetProperty("avg_frame_rate").GetString()!.Split('/').Select(n => double.Parse(n, CultureInfo.InvariantCulture)).ToArray();
            return new VideoCheck(picture.TryGetProperty("duration", out var length) ? Number(length) : whole, whole,
                picture.GetProperty("height").GetInt32(), rate[0] / rate[1]);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }

        static double Number(JsonElement value) => double.Parse(value.GetString()!, CultureInfo.InvariantCulture);
    }

    /// <summary>Null or what is wrong.</summary>
    /// <param name="ordered">Null: only the length is compared.</param>
    public string? Problem(double seconds, Quality? ordered) =>
        !(Math.Abs(Whole - seconds) <= Seconds) ? Say($"длина {Whole:0} с, а у записи {seconds:0} с")
        : !(Math.Abs(Picture - seconds) <= Seconds) ? Say($"длина картинки {Picture:0} с, а у записи {seconds:0} с")
        : ordered is null ? null
        : Height != ordered.Height ? Say($"высота {Height}, а заказана {ordered.Height}")
        : !(Math.Abs(Fps - ordered.Fps) <= Frames) ? Say($"кадров в секунду {Fps:0.#}, а заказано {ordered.Fps:0.#}")
        : null;

    private static string Say(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
