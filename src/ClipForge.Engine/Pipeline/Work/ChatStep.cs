using ClipForge.Engine.Data;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>SRC-6. A stub: session 2.10 of plan/STAGE_02.md writes the step in this file.</summary>
public sealed class ChatStep : IStep
{
    public StepName Name => StepName.Chat;

    public IReadOnlyList<StepFile> Files(StepJob job) => [new(job.Folder.Chat(job.Recording))];

    public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) =>
        Task.FromResult<StepResult>(new StepResult.Error("шаг ещё не написан"));
}
