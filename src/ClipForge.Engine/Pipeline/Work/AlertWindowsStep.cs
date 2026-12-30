using System.Text.Json;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>DON-1, DON-2: when a donation is on the screen, and one picture of each; alerts.json and the folder alerts.</summary>
public sealed class AlertWindowsStep : IStep
{
    /// <summary>
    /// DON-2: also look for a donation in any currency. DON-6 is not passed: it is on by the decision of the user of 30.12.2026.
    /// This is the one place to turn it off; then only the template of the profile works.
    /// </summary>
    public bool AnyCurrency { get; init; } = true;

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
        if (WhyNothing(profile) is not null || profile.DonationArea is not { } area) // nothing is marked, the selection goes on without it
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

    /// <summary>DON-1, for `status`: why no donation can be found with this profile. Null: there is what to look for.</summary>
    internal string? WhyNothing(Profile profile) => profile.DonationArea is null ? "в профиле канала нет области донатов (donation_area)"
        : !AnyCurrency && profile.DonationTemplate is null ? "в профиле канала нет шаблона (donation_template)"
        : null;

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
