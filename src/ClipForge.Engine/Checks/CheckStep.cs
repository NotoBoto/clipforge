using ClipForge.Engine.Data;
using ClipForge.Engine.Llm;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Checks;

/// <summary>CHK-1: a step of the check, for all clips of a recording. Each part writes its answers itself; the loop gives the result (<see cref="ClipStates.ConcludeAll"/>).</summary>
public sealed class CheckStep : IStep
{
    private readonly IReadOnlyList<ICheck> checks;

    private CheckStep(StepName name, IReadOnlyList<ICheck> checks) => (Name, this.checks) = (name, checks);

    /// <param name="checks">In the order they are made within a step.</param>
    public static IEnumerable<IStep> All(params ICheck[] checks) =>
        checks.GroupBy(c => c.Part.Step()).OrderBy(g => g.Key).Select(g => new CheckStep(g.Key, [.. g]));

    /// <summary>CHK-5: the present version of every part.</summary>
    public static IReadOnlyDictionary<CheckPart, string> Versions(IReadOnlyList<IStep> steps, DataFolder folder) =>
        steps.OfType<CheckStep>().SelectMany(s => s.checks).ToDictionary(c => c.Part, c => c.Version(folder));

    public StepName Name { get; }

    /// <summary>CHK-4. Parts that are not made have nothing to wait for.</summary>
    public int? CardStartMiB => Name == StepName.CheckFile || !checks.Any(c => c.IsMade) ? null : CardGuard.DefaultStartMiB;

    public IReadOnlyList<StepFile> Files(StepJob job) => [];

    public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
    {
        if (Name == StepName.CheckFile)
            CompareFiles(job, cancel);
        StepResult? error = null;
        // CHK-6: the part our own process died in goes last, or a clip that always kills it would leave the other part without a single try.
        foreach (var check in checks.OrderBy(c => ClipChecks.HasBegun(job.Database.Connection, job.Recording, c.Part)).ToList())
        {
            var version = check.Version(job.Folder);
            var clips = ClipChecks.Lacking(job.Database.Connection, job.Recording, check.Part, version);
            if (clips.Count == 0)
                continue;
            var run = new CheckRun(job, check.IsMade, check.Part, version, clips);
            var end = await TryAsync(check, run, cancel) ?? (run.HasLeft ? new StepResult.Failed("проверка ответила не о всех клипах") : null);
            if (end is StepResult.Error or StepResult.Failed) // CHK-2, CHK-6: one part is not in the way of the other
                error = error is StepResult.Failed ? error : end; // what an attempt may help with is attempted
            else if (end is not null)
                return end;
        }

        return error ?? new StepResult.Done();
    }

    private static async Task<StepResult?> TryAsync(ICheck check, CheckRun run, CancellationToken cancel)
    {
        try
        {
            return await check.RunAsync(run, cancel);
        }
        catch (ModelStoppedException e)
        {
            return e.Result;
        }
        catch (ProgramFailedException e) // GPU-4: closed by the guard of the card is not an attempt
        {
            return StepResult.Of(e.Result);
        }
        catch (SettingsException e)
        {
            return new StepResult.Error(e.Message);
        }
    }

    /// <summary>CLIP-3: the check is about the file as it is now. A clip from before the update has no hash yet.</summary>
    private static void CompareFiles(StepJob job, CancellationToken cancel)
    {
        foreach (var clip in ClipChecks.InChecking(job.Database.Connection, job.Recording))
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                ClipStates.CompareFile(job.Database, clip);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                job.Log?.Write($"clip {clip}", e);
                job.Database.Write(transaction => ClipChecks.Save(transaction, clip,
                    new(CheckPart.File, ClipStates.Find(job.Database.Connection, clip).Sha256, "", [], "файл клипа занят другой программой")));
            }
        }
    }

    /// <summary>CHK-6: the step itself has failed, so every clip it has not answered about has this error.</summary>
    internal void Fail(SqliteTransaction transaction, DataFolder folder, string recording, string reason)
    {
        var connection = transaction.Connection!;
        foreach (var check in checks)
        {
            var version = check.Version(folder);
            foreach (var clip in ClipChecks.Lacking(connection, recording, check.Part, version))
                ClipChecks.Save(transaction, clip, new(check.Part, ClipStates.Find(connection, clip).Sha256, version, [], reason));
        }
    }
}
