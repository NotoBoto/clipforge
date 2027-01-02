using System.Globalization;
using System.Text;
using System.Text.Json;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Selection;
using Word = ClipForge.Engine.Montage.Word;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>LAY-1…LAY-7, LAY-9, ZOOM-1…ZOOM-6, BAN-2, BAN-6: the edit list. Scenes, crops, zooms and blurs come from Python, everything else is given to it ready.</summary>
public sealed class LayoutStep : IStep
{
    internal HangLimit ProbeHang { get; init; } = HangLimit.Ffmpeg;

    public StepName Name => StepName.Layout;

    public IReadOnlyList<StepFile> Files(StepJob job) => [new(job.Folder.Sheet(job.Recording, job.Clip), Check)];

    public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
    {
        var (folder, profile) = (job.Folder, job.Profile);
        if (profile.Camera is not { } camera)
            return new StepResult.Error("камера не отмечена в профиле записи"); // CH-4: the loop stops such a recording before the selection

        if (SettingsPaths.Missing(folder, "python", "ffmpeg", "ffprobe") is { } wrong)
            return wrong;

        var (start, end) = job.Database.Connection.Query("SELECT start_s, end_s FROM clips WHERE id = $id",
            r => (r.GetDouble(0), r.GetDouble(1)), ("$id", job.Clip.ToString())).Single();
        var words = Transcript.Read(folder.Transcript(job.Recording)).Where(w => start <= w.Start && w.End <= end)
            .Select(w => new Word(w.Start, w.End, w.Text));

        var answer = new StringBuilder();
        var video = folder.Video(job.Recording);
        var probe = await RunningProgram.RunAsync(new(folder.Setting("ffprobe"),
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height,r_frame_rate", "-of", "json", video])
        {
            Hang = ProbeHang,
            OnOutput = line => answer.AppendLine(line),
        }, job.Log, cancel);
        if (StepResult.Of(probe) is { } failed)
            return failed;
        var (width, height, fps) = Picture(answer.ToString());

        var sheet = folder.Sheet(job.Recording, job.Clip);
        Directory.CreateDirectory(Path.GetDirectoryName(sheet)!);
        return await Worker.RunAsync(job, "layout", new
        {
            Video = video,
            Ffmpeg = folder.Setting("ffmpeg"),
            Width = width,
            Height = height,
            Fps = fps,
            Cameras = camera.Places.Select(p => p.On(width, height)),
            Faces = camera.Kind != CameraKind.None,
            profile.Zoom,
            Banners = profile.Banners?.ToDictionary(b => b.Key, b => b.Value.Select(p => p.On(width, height))),
            Out = ReadyFile.Part(sheet),
            Sheet = new
            {
                Version = EditList.CurrentVersion,
                job.Clip,
                Start = start,
                End = end,
                Words = Subtitles.Replace(words, profile.Words), // SUB-7
                Style = Style.Load(),
            },
        }, cancel) ?? new StepResult.Done();
    }

    private static (int Width, int Height, double Fps) Picture(string json)
    {
        using var answer = JsonDocument.Parse(json);
        var stream = answer.RootElement.GetProperty("streams")[0];
        var rate = stream.GetProperty("r_frame_rate").GetString()!.Split('/').Select(n => double.Parse(n, CultureInfo.InvariantCulture)).ToArray();
        return (stream.GetProperty("width").GetInt32(), stream.GetProperty("height").GetInt32(), rate[0] / rate[1]);
    }

    internal static string? Check(string path)
    {
        try
        {
            EditList.Parse(File.ReadAllText(path));
            return null;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            return "не лист монтажа";
        }
    }
}
