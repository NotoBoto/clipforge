using ClipForge.Engine.Data;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>SEL-10, SEL-11, SEL-14; ends with SelectionResult.Save. A stub: session 2.11 of plan/STAGE_02.md writes the step in this file.</summary>
public sealed class SelectionStep : IStep
{
    public StepName Name => StepName.Selection;
    public int? CardStartMiB => CardGuard.DefaultStartMiB;

    public IReadOnlyList<StepFile> Files(StepJob job) => [];

    public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) =>
        Task.FromResult<StepResult>(new StepResult.Error("шаг ещё не написан"));
}
