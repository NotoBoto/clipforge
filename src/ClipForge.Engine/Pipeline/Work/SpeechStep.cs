using ClipForge.Engine.Data;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>ASR-1…ASR-3; an empty transcript is the loop's case (ASR-4). A stub: session 2.12 of plan/STAGE_02.md writes the step in this file.</summary>
public sealed class SpeechStep : IStep
{
    public StepName Name => StepName.Speech;
    public int? CardStartMiB => CardGuard.DefaultStartMiB;

    public IReadOnlyList<StepFile> Files(StepJob job) => [new(job.Folder.Transcript(job.Recording), ReadyFile.CheckJsonLines)];

    public Task<StepResult> RunAsync(StepJob job, CancellationToken cancel) =>
        Task.FromResult<StepResult>(new StepResult.Error("шаг ещё не написан"));
}
