using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;

namespace ClipForge.Engine.Checks;

/// <summary>TECH-1, TECH-2, TECH-3, TECH-5: 4.4б.</summary>
public sealed class FileCheck : ICheck
{
    public CheckPart Part => CheckPart.File;

    public string Version(DataFolder folder) => "0";

    public Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel) => run.NotMade();
}
