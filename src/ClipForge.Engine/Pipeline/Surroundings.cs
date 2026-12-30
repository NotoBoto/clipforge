using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Pipeline;

/// <summary>What the commands take from outside; the tests give their own.</summary>
public sealed record Surroundings
{
    public IReadOnlyList<IStep> Steps { get; init; } =
    [
        new Work.VideoStep(), new Work.ChatStep(), new Work.SpeechStep(), new Work.AlertWindowsStep(),
        new Work.AlertTextsStep(), new Work.SelectionStep { MarkDonations = Work.AlertTextsStep.Mark }, new Work.LayoutStep(), new Work.RenderStep(),
    ];

    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public ICardMeter Card { get; init; } = new NvidiaSmi();
    public Func<string, long> FreeBytes { get; init; } = folder => new DriveInfo(folder).AvailableFreeSpace;
    public Func<TimeSpan, CancellationToken, Task> Wait { get; init; } = Task.Delay;

    /// <summary>DB-8: before and after every rename of `restore`; the tests break it there.</summary>
    internal Action<string> OnRestoreRename { get; init; } = _ => { };

    /// <summary>DEL-4: before the mark, between the mark and the file, after the file; the tests break `delete` there.</summary>
    internal Action<string> OnDelete { get; init; } = _ => { };

    /// <summary>STEP-8: how often the disk is looked at during a step.</summary>
    public TimeSpan SpaceCheck { get; init; } = TimeSpan.FromSeconds(10);
}
