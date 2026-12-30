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
        try
        {
            TwitchDownloader.Program(job.Folder);
            SettingsPaths.FullPath(job.Folder, "ffmpeg");
            SettingsPaths.FullPath(job.Folder, "ffprobe"); // needed only after hours of downloading
        }
        catch (RefusedException e)
        {
            return new StepResult.Error(e.Message);
        }

        var info = await AskAsync(job, cancel);
        if (info.Best is not { } quality)
            return new StepResult.Error(NoQuality);
        job.RequireSpaceFor(info.Bytes);
        var age = job.Database.Clock.GetUtcNow() - info.StartedAt.AddSeconds(info.Seconds);
        job.Log?.Write($"recording: {info.Seconds:0} s, {quality.Height}p, {quality.Fps:0} fps, about {info.Bytes >> 20} MiB");
        var part = ReadyFile.Part(job.Folder.Video(job.Recording));
        var refused = await Source(job).VideoAsync(job.Recording, quality, part, cancel);
        try
        {
            seen[job.Recording] = await ProbeAsync(job, part, cancel);
        }
        catch (RefusedException e)
        {
            return new StepResult.Error(e.Message); // another attempt would download it all again
        }

        return new StepResult.Done(transaction => Save(transaction, job, job.Database.Now(), age.TotalSeconds, age <= SoundAsked ? refused : null));
    }

    /// <summary>FILE-2: when it was downloaded, its age then and the muted chunks are not known.</summary>
    public void SaveTaken(SqliteTransaction transaction, StepJob job) => Save(transaction, job, null, null, null);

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
        if ((isPart ? seen[job.Recording] : await ProbeAsync(job, path, cancel)) is not { } file)
            return "не читается как видео";
        // What was just downloaded is compared with the answer before the download: the recording may be gone by now, and
        // that must not let a cut file through. For a stranger's file Twitch has not been asked yet.
        var info = isPart ? said[job.Recording] : await AskAsync(job, cancel);
        return file.Problem(info.Seconds, info.Best ?? throw new RefusedException(NoQuality));
    }

    private Task<VideoCheck?> ProbeAsync(StepJob job, string file, CancellationToken cancel) =>
        VideoCheck.ProbeAsync(SettingsPaths.FullPath(job.Folder, "ffprobe"), file, ProbeHang, cancel);

    private async Task<RecordingInfo> AskAsync(StepJob job, CancellationToken cancel) =>
        said[job.Recording] = await Source(job).AskAsync(job.Recording, cancel);

    private IRecordingSource Source(StepJob job) => source?.Invoke(job) ?? new TwitchDownloader(job.Folder, job.Log);
}
