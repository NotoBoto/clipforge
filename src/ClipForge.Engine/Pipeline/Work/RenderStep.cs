using ClipForge.Engine.Data;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>REN-1…REN-5; the renderer writes the subtitles and checks the clip itself. A stub: session 2.12 of plan/STAGE_02.md writes the step in this file.</summary>
public sealed class RenderStep : IStep
{
    public StepName Name => StepName.Render;

    public IReadOnlyList<StepFile> Files(StepJob job) => [new(job.Folder.Clip(job.Clip), _ => null), new(job.Folder.Subtitles(job.Recording, job.Clip))];

    public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) =>
        Task.FromResult<StepResult>(new StepResult.Error("шаг ещё не написан"));
}
