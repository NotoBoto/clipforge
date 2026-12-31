using System.Text.Json;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>Runs a step of clipforge_worker; the package lies next to the engine (ClipForge.Engine.csproj).</summary>
internal static class Worker
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "worker");

    /// <param name="work">job.json, in snake_case. It may hold speech, so it lies in tmp\ and only while the step works.</param>
    /// <returns>Null: the step succeeded.</returns>
    public static async Task<StepResult?> RunAsync(StepJob job, string step, object work, CancellationToken cancel)
    {
        Directory.CreateDirectory(job.Folder.Temp);
        var file = Path.Combine(job.Folder.Temp, $"{step}.json");
        try
        {
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(work, MontageJson.Options), cancel);
            var start = ProgramStart.Python(job.Folder.Setting("python"), Folder, step, file) with
            {
                Card = job.Card,
                OnProgress = job.OnProgress,
                HalfOfCores = job.Card is null, // RUN-5: a step without the video card works on the processor
            };
            return StepResult.Of(await RunningProgram.RunAsync(start, job.Log, cancel));
        }
        finally
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                job.Log?.Write("cleaning", e); // held by another program; the loop clears tmp\ before the next step and at the start (STEP-10)
            }
        }
    }
}
