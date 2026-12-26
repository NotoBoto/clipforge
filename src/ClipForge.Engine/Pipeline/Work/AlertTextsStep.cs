using ClipForge.Engine.Data;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>DON-3, DON-4; answers go to answers.jsonl. A stub: session 2.13 of plan/STAGE_02.md writes the step in this file.</summary>
public sealed class AlertTextsStep : IStep
{
    public StepName Name => StepName.AlertTexts;
    public int? CardStartMiB => CardGuard.DefaultStartMiB;

    public IReadOnlyList<StepFile> Files(StepJob job) => [];

    public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) =>
        Task.FromResult<StepResult>(new StepResult.Error("шаг ещё не написан"));
}
