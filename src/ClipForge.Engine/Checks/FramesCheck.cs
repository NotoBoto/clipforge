using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;

namespace ClipForge.Engine.Checks;

/// <summary>SAFE-7: 4.5б.</summary>
public sealed class FramesCheck : ICheck
{
    public CheckPart Part => CheckPart.Frames;

    public bool IsMade => false;

    public string Version(DataFolder folder) => "0"; // another one when it is made

    public Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel) => run.NotMade();
}
