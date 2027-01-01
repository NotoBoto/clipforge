using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;

namespace ClipForge.Engine.Checks;

/// <summary>SAFE-3…SAFE-5: the dictionaries 4.5а, the model 4.5б.</summary>
public sealed class SpeechCheck : ICheck
{
    public CheckPart Part => CheckPart.Speech;

    public string Version(DataFolder folder) => "0";

    public Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel) => run.NotMade();
}
