using ClipForge.Engine.Checks;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Pipeline;

/// <summary>What the commands take from outside; the tests give their own.</summary>
public sealed record Surroundings
{
    public IReadOnlyList<IStep> Steps { get; init; } =
    [
        new Work.VideoStep(), new Work.ChatStep(), new Work.SpeechStep(), new Work.AlertWindowsStep(),
        new Work.AlertTextsStep(), new Work.SelectionStep { MarkDonations = Work.AlertTextsStep.Mark }, new Work.LayoutStep(), new Work.RenderStep(),
        .. CheckStep.All(new FileCheck(), new SubtitlesCheck(), new FramesCheck(), new DonationsCheck(), new SpeechCheck()),
    ];

    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public ICardMeter Card { get; init; } = new NvidiaSmi();
    public Func<string, long> FreeBytes { get; init; } = folder => new DriveInfo(folder).AvailableFreeSpace;
    public Func<TimeSpan, CancellationToken, Task> Wait { get; init; } = Task.Delay;

    /// <summary>This time, or until <paramref name="wake"/>.</summary>
    internal async Task WaitAsync(TimeSpan time, SemaphoreSlim wake, CancellationToken cancel)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        await await Task.WhenAny(Wait(time, either.Token), wake.WaitAsync(either.Token));
        await either.CancelAsync();
    }

    /// <summary>SET-6: the value of CLIPFORGE_SECRETS. Only the window gives it: nothing else asks Twitch with the key or publishes.</summary>
    public string? Secrets { get; init; }

    /// <summary>What sends the requests to the API of Twitch and to Zernio.</summary>
    public Func<HttpMessageHandler> Network { get; init; } = Twitch.TwitchApi.Network;

    /// <summary>Where the clips are published; the tests give a server of their own.</summary>
    public Publishing.ZernioAddress Zernio { get; init; } = Publishing.ZernioAddress.Real;

    /// <summary>WATCH-4: asks about one recording outside of the queue.</summary>
    internal Func<Data.DataFolder, Logs.TechLog, Sources.IRecordingSource> Source { get; init; } = (folder, log) => new Sources.TwitchDownloader(folder, log);

    /// <summary>DB-8: before and after every rename of `restore`; the tests break it there.</summary>
    internal Action<string> OnRestoreRename { get; init; } = _ => { };

    /// <summary>DEL-4: before the mark, between the mark and the file, after the file; the tests break `delete` there.</summary>
    internal Action<string> OnDelete { get; init; } = _ => { };

    /// <summary>WIN-3: the loop has chosen a step and has not begun it; the tests press a button there.</summary>
    internal Action OnTake { get; init; } = () => { };

    /// <summary>
    /// WIN-3: how long the helpers of a recording may take to close. Less than <see cref="RunningProgram"/> itself waits for a program that
    /// does not go away (10 s), so such a one is never taken for closed.
    /// </summary>
    public TimeSpan CloseLimit { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>STEP-8: how often the disk is looked at during a step.</summary>
    public TimeSpan SpaceCheck { get; init; } = TimeSpan.FromSeconds(10);
}
