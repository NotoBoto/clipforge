using System.Collections.Concurrent;
using System.Globalization;
using ClipForge.Engine.Data;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Sources;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>SRC-1…SRC-5, SRC-7, FILE-3.</summary>
/// <param name="source">For tests; TwitchDownloader if not given.</param>
public sealed class VideoStep(Func<StepJob, IRecordingSource>? source = null) : IStep
{
    private const string NoQuality = "в плейлисте нет качества, которое можно заказать по точному имени";

    // Up to this age the tool asks for muted chunks with their sound; half an hour is for its other way to count the age.
    private static readonly TimeSpan SoundAsked = TimeSpan.FromHours(24.5);

    // What Twitch said about a recording the last time it was asked: before the download or in the check of a stranger's file.
    private readonly ConcurrentDictionary<string, RecordingInfo> said = new();

    // The last download as ffprobe saw it: the check of the loop does not start it again.
    private readonly ConcurrentDictionary<string, VideoCheck?> seen = new();

    internal HangLimit ProbeHang { get; init; } = HangLimit.Ffmpeg;

    public StepName Name => StepName.Video;
    public bool TakesWholeFiles => true;

    public IReadOnlyList<StepFile> Files(StepJob job) =>
        [new(job.Folder.Video(job.Recording), (path, cancel) => CheckAsync(job, path, cancel))];

    public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
    {
        TwitchDownloader.Program(job.Folder);
        SettingsPaths.FullPath(job.Folder, "ffmpeg");
        var ffprobe = SettingsPaths.FullPath(job.Folder, "ffprobe"); // for after hours of downloading: settings.json may be wrong by then

        var info = await AskAsync(job, cancel);
        if (info.Best is not { } quality)
            return new StepResult.Error(NoQuality);
        job.RequireSpaceFor(info.Bytes);
        var age = job.Database.Clock.GetUtcNow() - info.StartedAt.AddSeconds(info.Seconds);
        job.Log?.Write($"recording: {info.Seconds:0} s, {quality.Height}p, {quality.Fps:0} fps, about {info.Bytes >> 20} MiB");
        var part = ReadyFile.Part(job.Folder.Video(job.Recording));
        var refused = await Source(job).VideoAsync(job.Recording, quality, part, cancel);
        VideoCheck? file;
        try
        {
            file = seen[job.Recording] = await VideoCheck.ProbeAsync(ffprobe, part, ProbeHang, cancel);
        }
        catch (RefusedException e) when (e is not SettingsException) // that one is an error in the loop
        {
            return new StepResult.Error(e.Message); // another attempt would download it all again
        }

        // SRC-3: before the length is compared, for a recording that grew before the download gives a file of another length.
        if (file is not null && await IsNotReadyAsync(job, info, cancel))
            return new StepResult.NotReady("запись выросла, пока скачивалась", Downloaded: true);

        // FILE-2: before the rename. After a crash between it and the mark Twitch may have nothing to ask any more.
        // Only of a video that passes the check, and with the rejected one put aside: it would be compared with this length later.
        // Not deleted: it may be whole (held by another program during the check), and the new one may still fail to get its name.
        if (file is not null && file.Problem(info.Seconds, quality) is null)
        {
            ReadyFile.PutAside(job.Folder.Video(job.Recording), job.Database.Clock);
            job.Database.Write(transaction => Save(transaction, job, job.Database.Now(), age.TotalSeconds, age <= SoundAsked ? refused : null));
        }

        return new StepResult.Done();
    }

    /// <summary>SRC-3, of a recording with a stream in the table: a stream that went on during the download made it longer. Only a clear answer counts.</summary>
    private async Task<bool> IsNotReadyAsync(StepJob job, RecordingInfo before, CancellationToken cancel)
    {
        if (job.Database.Connection.Scalar<long>("SELECT count(*) FROM streams WHERE recording_id = $id", ("$id", job.Recording)) == 0)
            return false;
        try
        {
            return (await Source(job).AskAsync(job.Recording, cancel)).Seconds > before.Seconds + 5;
        }
        catch (RecordingGoneException e)
        {
            return e.NotReady;
        }
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            job.Log?.Write("the second question", e);
            return false;
        }
    }

    /// <summary>FILE-2: when a stranger's file was downloaded, its age then and the muted chunks are not known.</summary>
    public void SaveTaken(SqliteTransaction transaction, StepJob job)
    {
        if (OwnLength(job) is null)
            Save(transaction, job, null, null, null);
    }

    /// <summary>What Twitch said before the download of the step's own file; null: a stranger's, or nothing was saved.</summary>
    private static double? OwnLength(StepJob job) =>
        job.Begun ? job.Database.Connection.Scalar<double?>("SELECT length_s FROM recordings WHERE id = $id", ("$id", job.Recording)) : null;

    private void Save(SqliteTransaction transaction, StepJob job, string? downloaded, double? age, int? refused) =>
        transaction.Connection!.Execute(
            """
            UPDATE recordings SET stream_started_at = $started, length_s = $length, downloaded_at = $at, download_age_s = $age,
                silent_chunks = $refused, video_path = $path WHERE id = $id
            """,
            ("$started", said[job.Recording].StartedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)),
            ("$length", said[job.Recording].Seconds), ("$at", downloaded), ("$age", age), ("$refused", refused),
            ("$path", job.Folder.Relative(job.Folder.Video(job.Recording))), ("$id", job.Recording));

    private async Task<string?> CheckAsync(StepJob job, string path, CancellationToken cancel)
    {
        var isPart = path == ReadyFile.Part(job.Folder.Video(job.Recording));
        if ((isPart ? seen[job.Recording] : await VideoCheck.ProbeAsync(SettingsPaths.FullPath(job.Folder, "ffprobe"), path, ProbeHang, cancel)) is not { } file)
            return "не читается как видео";
        // It passed the whole check before the rename; the length would show that it was cut since.
        if (!isPart && OwnLength(job) is { } length)
            return file.Problem(length, null);
        // What was just downloaded is compared with the answer before the download: the recording may be gone by now, and
        // that must not let a cut file through. For a stranger's file Twitch has not been asked yet.
        var info = isPart ? said[job.Recording] : await AskAsync(job, cancel);
        return file.Problem(info.Seconds, info.Best ?? throw new RefusedException(NoQuality));
    }

    private async Task<RecordingInfo> AskAsync(StepJob job, CancellationToken cancel) =>
        said[job.Recording] = await Source(job).AskAsync(job.Recording, cancel);

    private IRecordingSource Source(StepJob job) => source?.Invoke(job) ?? new TwitchDownloader(job.Folder, job.Log);
}
