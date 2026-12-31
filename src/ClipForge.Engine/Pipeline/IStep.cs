using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Processes;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Pipeline;

/// <summary>
/// One step of STEP-1. The loop keeps the states, attempts, waits, ready files and marks in the base; a step only
/// does its work and says how it ended.
/// </summary>
public interface IStep
{
    StepName Name { get; }

    /// <summary>GPU-1: the video card must have not more than this in use before the start. Null: the step does not need it.</summary>
    int? CardStartMiB => null;

    /// <summary>FILE-2: a whole file under the ready name is used as it is: one the base does not know, or the step's own without its mark (the video and the chat).</summary>
    bool TakesWholeFiles => false;

    /// <summary>
    /// What the step makes, without answers.jsonl. Asked before <see cref="RunAsync"/>, and also by `status`, `retry` and the
    /// cleaning, so it only builds paths; what the work found out is not known here yet, only a check may use it. One object
    /// of the step serves all recordings: what it remembers has to be kept by the recording.
    /// </summary>
    IReadOnlyList<StepFile> Files(StepJob job);

    /// <summary>
    /// The work; an exception is a failed attempt too, but for <see cref="SettingsException"/>: an error at once. Files are
    /// written under <see cref="ReadyFile.Part"/>. The base is only read here, but for
    /// <see cref="SelectionResult.Save"/>, which itself marks the step as done, and what the video step knows of its download.
    /// </summary>
    Task<StepResult> RunAsync(StepJob job, CancellationToken cancel);

    /// <summary>What is written to the base when a whole file was taken as it is, together with the mark "done".</summary>
    void SaveTaken(SqliteTransaction transaction, StepJob job)
    {
    }
}

/// <param name="Path">The ready name of a file or a folder.</param>
/// <param name="Check">
/// Null or what is wrong, without the contents (FILE-3); then the loop flushes and renames the .part. No check given: the
/// step itself puts the ready file in its place. With <see cref="IStep.TakesWholeFiles"/> it is needed, and is also asked
/// before <see cref="IStep.RunAsync"/>, about a file that has the ready name already. An exception is a failed attempt, but for
/// <see cref="RecordingGoneException"/>.
/// </param>
public sealed record StepFile(string Path, Func<string, CancellationToken, Task<string?>>? Check = null)
{
    public StepFile(string path, Func<string, string?> check) : this(path, (file, _) => Task.FromResult(check(file)))
    {
    }
}

/// <summary>
/// Twitch clearly does not give the recording to everybody (SRC-3); the end is as with <see cref="StepResult.Unavailable"/>:
/// no attempt is spent. From a check — only about a video the base does not know or has no saved length of (FILE-2), and only
/// when everything that can be seen in the file itself is in order: there is nothing to compare it with, so it stays where it
/// is. What was just downloaded is compared with what Twitch said before the download (FILE-3).
/// </summary>
/// <param name="reason">Goes to `status` and to the log: our own words and numbers only (LOG-2).</param>
/// <param name="sure">False: a failure of Twitch looks just the same (SRC-3).</param>
public sealed class RecordingGoneException(string reason, bool sure = true, bool notReady = false) : Exception(reason)
{
    public bool Sure => sure;

    /// <summary>The stream goes on, or Twitch still works on the recording.</summary>
    public bool NotReady => notReady;
}

public abstract record StepResult
{
    private StepResult()
    {
    }

    /// <param name="Save">What the step gave to the base; written in one transaction with the mark "done".</param>
    public sealed record Done(Action<SqliteTransaction>? Save = null) : StepResult;

    /// <summary>A failed attempt. Reasons here and below go to `status` and to the log: our own words and numbers only (LOG-2).</summary>
    /// <param name="NewRound">STEP-7: the next attempt asks the unreadable answers again.</param>
    public sealed record Failed(string Reason, bool NewRound = false) : StepResult;

    /// <summary>Another attempt would not help: an error at once.</summary>
    public sealed record Error(string Reason) : StepResult;

    /// <summary>SRC-3: Twitch does not give the recording to everybody.</summary>
    public sealed record Unavailable(string Reason) : StepResult;

    /// <summary>SRC-3: the recording goes back to waiting (WATCH-2); without a stream in the table it is <see cref="Unavailable"/>.</summary>
    /// <param name="Downloaded">It was seen after the download: the file is not taken.</param>
    public sealed record NotReady(string Reason, bool Downloaded = false) : StepResult;

    /// <summary>CAP-3: the user has to put the dictionary in its place.</summary>
    public sealed record NoSwearWords(string Reason) : StepResult;

    /// <summary>GPU-2, GPU-3: closed by the guard of the video card.</summary>
    public sealed record CardStopped(string Reason) : StepResult;

    /// <summary>STEP-8: the program said that the disk is full.</summary>
    public sealed record DiskFull : StepResult;

    /// <summary>Null: the program succeeded.</summary>
    public static StepResult? Of(ProgramResult program) => program.End switch
    {
        ProgramEnd.Cancelled => throw new OperationCanceledException(),
        ProgramEnd.CardStopped => new CardStopped(program.Reason),
        ProgramEnd.Hung => new Failed("программа зависла и закрыта"),
        _ => program.Succeeded ? null : new Failed($"программа закончилась с кодом {program.ExitCode}"),
    };
}

/// <summary>What a step works on.</summary>
public sealed class StepJob(Database database, StepRow row, TechLog? log = null, CardGuard? card = null)
{
    internal const long DownloadReserve = 20L << 30;

    private bool advanced;

    public Database Database => database;
    public DataFolder Folder => database.Folder;
    public string Recording => row.Recording;

    /// <summary>For Layout and Render only.</summary>
    public Guid Clip => row.Clip ?? throw new InvalidOperationException($"{row.Name} is not a step of a clip");
    public long StepId => row.Id;

    /// <summary>FILE-2: the step had begun before this start, so a file under its ready name is its own.</summary>
    public bool Begun => row.Begun;

    /// <summary>For <see cref="RunningProgram"/>.</summary>
    public TechLog? Log => log;
    public CardGuard? Card => card;

    /// <summary>The profile this recording is processed with (CH-5).</summary>
    public Profile Profile => Channel.Current(database, row.Recording);

    /// <summary>STEP-7: the round of questions; 0 — a new one has to be begun with <see cref="BeginRound"/>.</summary>
    public long Round { get; private set; } = row.Round;

    /// <summary>The number is one more than the greatest in answers.jsonl.</summary>
    public void BeginRound(long round)
    {
        database.Write(_ => { database.Connection.Execute("UPDATE steps SET round = $round WHERE id = $id", ("$round", round), ("$id", row.Id)); });
        Round = round;
    }

    /// <summary>GPU-4: a question is answered for the first time, or its answer is readable for the first time.</summary>
    public void Advanced()
    {
        if (advanced)
            return;
        database.Write(_ => { database.Connection.Execute("UPDATE steps SET gpu_stops = 0 WHERE id = $id", ("$id", row.Id)); });
        advanced = true;
    }

    /// <summary>
    /// DISK-1, STEP-8, before the download of a video of this size. There is no room: the step ends here, the recording waits, and
    /// this is not an attempt.
    /// </summary>
    public void RequireSpaceFor(long bytes)
    {
        var needed = 2 * bytes + DownloadReserve;
        if (RecordingsLimit.Reached(database, bytes) is { } full)
            throw new NoSpaceException(needed, full);
        if (FreeBytes() < needed)
            throw new NoSpaceException(needed);
    }

    /// <summary>For the screens: how far the step is.</summary>
    public Action<StepProgress>? OnProgress { get; init; }

    internal Func<long> FreeBytes { get; init; } = () => long.MaxValue;
}

/// <param name="limit">DISK-1: the limit is in the way; null: only the disk is.</param>
internal sealed class NoSpaceException(long needed, string? limit = null) : Exception
{
    public long Needed => needed;
    public string? Limit => limit;
}
