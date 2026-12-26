using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>DON-1, DON-2: when a donation is on the screen, and one picture of each; alerts.json and the folder alerts.</summary>
public sealed class AlertWindowsStep : IStep
{
    /// <summary>DON-2: also look for a donation in any currency. Off: only the template of the profile, if DON-6 is not passed.</summary>
    private const bool AnyCurrency = true;

    public StepName Name => StepName.AlertWindows;

    public IReadOnlyList<StepFile> Files(StepJob job) =>
    [
        new(job.Folder.Alerts(job.Recording), path => Read(path) is null ? "не список окон" : null),
        // alerts.json has its ready name by now: the loop goes in the order of this list.
        new(job.Folder.AlertFrames(job.Recording), folder => Read(job.Folder.Alerts(job.Recording)) is { } windows
            && windows.All(w => new FileInfo(Path.Combine(folder, w.Frame)) is { Exists: true, Length: > 0 }) ? null : "не все кадры окон на месте"),
    ];

    public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
    {
        var (folder, profile) = (job.Folder, job.Profile);
        var (alerts, frames) = (ReadyFile.Part(folder.Alerts(job.Recording)), ReadyFile.Part(folder.AlertFrames(job.Recording)));
        Directory.CreateDirectory(frames);
        if (profile.DonationArea is not { } area) // nothing is marked, the selection goes on without it
        {
            await File.WriteAllTextAsync(alerts, "[]", cancel);
            return new StepResult.Done();
        }

        if (SettingsPaths.Missing(folder, "python", "ffmpeg") is { } wrong)
            return wrong;
        return await Worker.RunAsync(job, "alerts", new
        {
            Video = folder.Video(job.Recording),
            Ffmpeg = folder.Setting("ffmpeg"),
            Area = area,
            Template = profile.DonationTemplate,
            AnyCurrency,
            Out = alerts,
            Frames = frames,
        }, cancel) ?? new StepResult.Done();
    }

    /// <summary>Null: the file is something else.</summary>
    internal static List<AlertWindow>? Read(string path)
    {
        try
        {
            var windows = MontageJson.Read<List<AlertWindow>>(File.ReadAllText(path));
            return windows.TrueForAll(w => w is not null && w.Start < w.End && Path.GetFileName(w.Frame) == w.Frame) ? windows : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>One donation on the screen, seconds of the recording; Frame is the name of its picture in the folder alerts.</summary>
public sealed record AlertWindow(double Start, double End, string Frame);
