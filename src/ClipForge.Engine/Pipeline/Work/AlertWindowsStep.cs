using ClipForge.Engine.Data;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>DON-1, DON-2. A stub: session 2.13 of plan/STAGE_02.md writes the step in this file.</summary>
public sealed class AlertWindowsStep : IStep
{
    public StepName Name => StepName.AlertWindows;

    public IReadOnlyList<StepFile> Files(StepJob job) => [new(job.Folder.Alerts(job.Recording), ReadyFile.CheckJson), new(job.Folder.AlertFrames(job.Recording), _ => null)];

    public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) =>
        Task.FromResult<StepResult>(new StepResult.Error("шаг ещё не написан"));
}
