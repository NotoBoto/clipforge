using ClipForge.Engine.Data;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>LAY-1…LAY-6, LAY-9. A stub: session 2.12 of plan/STAGE_02.md writes the step in this file.</summary>
public sealed class LayoutStep : IStep
{
    public StepName Name => StepName.Layout;

    public IReadOnlyList<StepFile> Files(StepJob job) => [new(job.Folder.Sheet(job.Recording, job.Clip), ReadyFile.CheckJson)];

    public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) =>
        Task.FromResult<StepResult>(new StepResult.Error("шаг ещё не написан"));
}
