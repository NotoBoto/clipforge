using ClipForge.Engine.Data;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>SRC-1…SRC-7. A stub: session 2.10 of plan/STAGE_02.md writes the step in this file.</summary>
public sealed class VideoStep : IStep
{
    public StepName Name => StepName.Video;

    public IReadOnlyList<StepFile> Files(StepJob job) => [new(job.Folder.Video(job.Recording))];

    public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) =>
        Task.FromResult<StepResult>(new StepResult.Error("шаг ещё не написан"));
}
