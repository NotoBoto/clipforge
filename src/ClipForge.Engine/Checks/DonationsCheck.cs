using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;

namespace ClipForge.Engine.Checks;

/// <summary>SAFE-6: 4.5а.</summary>
public sealed class DonationsCheck : ICheck
{
    public CheckPart Part => CheckPart.Donations;

    public bool IsMade => false;

    public string Version(DataFolder folder) => "0"; // another one when it is made

    public Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel) => run.NotMade();
}
