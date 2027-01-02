using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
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
        return StepResult.Of(await RunAsync(job.Folder, Path.Combine(job.Folder.Temp, $"{step}.json"), step, work, job.Log, start => start with
        {
            Card = job.Card,
            OnProgress = job.OnProgress,
            HalfOfCores = job.Card is null, // RUN-5: a step without the video card works on the processor
        }, cancel));
    }

    /// <summary>The same outside the loop.</summary>
    /// <param name="file">Where job.json lies while the program works.</param>
    public static async Task<ProgramResult> RunAsync(
        DataFolder folder, string file, string step, object work, TechLog? log, Func<ProgramStart, ProgramStart> watched, CancellationToken cancel)
    {
        try
        {
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(work, MontageJson.Options), cancel);
            return await RunningProgram.RunAsync(watched(ProgramStart.Python(folder.Setting("python"), Folder, step, file)), log, cancel);
        }
        finally
        {
            Delete(file, log);
        }
    }

    public static void Delete(string file, TechLog? log)
    {
        try
        {
            File.Delete(file);
        }
        catch (DirectoryNotFoundException)
        {
            // the folder is gone with the file: nothing is left to clean
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Write("cleaning", e); // held by another program; the loop clears tmp\ before the next step and at the start (STEP-10)
        }
    }
}
