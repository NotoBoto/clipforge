using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;

namespace ClipForge.Engine.Checks;

/// <summary>The second transcript of every clip, then TECH-4: 4.4б.</summary>
public sealed class SubtitlesCheck : ICheck
{
    public CheckPart Part => CheckPart.Subtitles;

    public bool IsMade => false;

    public string Version(DataFolder folder) => "0"; // another one when it is made

    public Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel) => run.NotMade();
}
