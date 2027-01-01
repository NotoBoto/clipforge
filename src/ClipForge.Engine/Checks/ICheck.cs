using ClipForge.Engine.Data;
using ClipForge.Engine.Llm;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;

namespace ClipForge.Engine.Checks;

/// <summary>One part of the check (CHK-3). The queue, the attempts, the room, the video card and the result are not its business.</summary>
public interface ICheck
{
    CheckPart Part { get; }

    /// <summary>False only until the part is written: see <see cref="CheckRun.NotMade"/>.</summary>
    bool IsMade => true;

    /// <summary>CHK-5: rules, request, model, dictionaries. Changed: the former answers are asked again. Asked often and never fails: a file that is missing is a version too.</summary>
    string Version(DataFolder folder);

    /// <summary>
    /// Looks at every clip of <see cref="CheckRun.Clips"/>, one after another with <see cref="CheckRun.LookAsync"/>, or starts one program for all
    /// (CHK-1) and calls <see cref="CheckRun.Begin"/> and <see cref="CheckRun.Save"/> as it goes.
    /// </summary>
    /// <returns>
    /// Null: every clip has an answer or an error. Otherwise as <see cref="IStep.RunAsync"/>: the program has died, the card is taken, a path is wrong.
    /// What is saved stays, the next attempt begins with the clips that are left (CHK-6).
    /// </returns>
    Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel);
}

/// <param name="Sha256">Of its MP4; null: there is no file.</param>
public sealed record CheckedClip(Guid Id, string? Sha256);

/// <summary>The clips one part looks at, and the way back for its answers.</summary>
public sealed class CheckRun
{
    private readonly bool isMade;
    private readonly CheckPart part;
    private readonly string version;
    private readonly HashSet<Guid> left;

    internal CheckRun(StepJob job, bool isMade, CheckPart part, string version, IReadOnlyList<Guid> clips)
    {
        (Job, this.isMade, this.part, this.version, left) = (job, isMade, part, version, [.. clips]);
        Clips = [.. clips.Select(c => new CheckedClip(c, ClipStates.Find(job.Database.Connection, c).Sha256))];
    }

    public StepJob Job { get; }

    /// <summary>Without a good answer; never empty.</summary>
    public IReadOnlyList<CheckedClip> Clips { get; }

    /// <summary>A clip was neither answered about nor failed.</summary>
    internal bool HasLeft => left.Count > 0;

    /// <summary>CHK-6: if the process dies now, it is because of this clip.</summary>
    public void Begin(CheckedClip clip) =>
        Job.Database.Write(transaction => ClipChecks.Begin(transaction, clip.Id, part, clip.Sha256, version));

    /// <summary>At once, or a stop would lose it. A clip that is decided about or has another file by now is silently left alone (CHK-5).</summary>
    /// <param name="error">CHK-6: it did not work out with this clip. Our own words only: they go to the log and to `status` (LOG-2).</param>
    public void Save(CheckedClip clip, IReadOnlyList<Finding> findings, string? error = null)
    {
        Job.Database.Write(transaction => ClipChecks.Save(transaction, clip.Id, new(part, clip.Sha256, version, findings, error)));
        left.Remove(clip.Id);
    }

    /// <summary>CHK-6: a failure with one clip is written down, and the rest go on. What stops the whole step goes through.</summary>
    public async Task LookAsync(CheckedClip clip, Func<Task<IReadOnlyList<Finding>>> look)
    {
        Begin(clip);
        try
        {
            Save(clip, await look());
        }
        catch (ProgramFailedException e) when (StepResult.Of(e.Result) is StepResult.Failed failed)
        {
            Save(clip, [], failed.Reason);
        }
        catch (Exception e) when (e is not (OperationCanceledException or SettingsException or ModelStoppedException or ProgramFailedException) && !Loop.IsDiskFull(e))
        {
            Job.Log?.Write($"clip {clip.Id}", e);
            Save(clip, [], e is RefusedException ? e.Message : $"ошибка программы: {e.GetType().Name}");
        }
    }

    /// <summary>
    /// A part this build does not have: a doubt, so the clip goes to the user and never out without him (CHK-3, CLIP-4). The only place that
    /// gives it: it is gone together with the last part that is not made.
    /// </summary>
    internal Task<StepResult?> NotMade()
    {
        if (isMade)
            throw new InvalidOperationException($"{part} is made: what fails in it is an error, not a doubt"); // CHK-6
        foreach (var clip in Clips)
            Save(clip, [new(part, FindingCategory.NotChecked, FindingKind.Doubt)]);
        return Task.FromResult<StepResult?>(null);
    }
}
