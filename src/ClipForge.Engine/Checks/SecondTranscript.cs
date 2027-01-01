using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Checks;

/// <summary>SAFE-4: the speech of the finished clip once more, each piece between pauses in its own language. It is kept and belongs to one file of the clip.</summary>
internal static class SecondTranscript
{
    private const string Compute = "float16", Language = "ru"; // of a piece the library could not tell
    private const int Batch = 8;
    private static readonly Dictionary<string, int> Vad = new() { ["max_speech_duration_s"] = 30, ["min_silence_duration_ms"] = 160 };

    /// <summary>The settings, as the base keeps them.</summary>
    public static string Way => Settings(null);

    private sealed record Saved(List<Piece> Segments);
    private sealed record Piece(double S, double E, string Text);

    /// <summary>One start of the program for all clips that are not heard yet.</summary>
    /// <returns>Null: all are heard. What was heard before a failure is kept.</returns>
    public static async Task<StepResult?> HearAsync(CheckRun run, CancellationToken cancel)
    {
        var (job, folder) = (run.Job, run.Job.Folder);
        var left = run.Clips.Where(c => !IsHeard(job, c)).ToList();
        if (left.Count == 0)
            return null;
        foreach (var clip in left) // of a stopped start: perhaps about another file
            Worker.Delete(ReadyFile.Part(Of(clip)), job.Log);
        Directory.CreateDirectory(Path.GetDirectoryName(Of(left[0]))!);
        var end = await Worker.RunAsync(job, "speech_again", new
        {
            Clips = left.Select(c => new { Video = folder.Clip(c.Id), Out = ReadyFile.Part(Of(c)) }),
            Audio = Path.Combine(folder.Temp, "speech.pcm"),
            Ffmpeg = folder.Setting("ffmpeg"),
            Model = folder.Setting("whisper"),
            Compute,
            Batch,
            Language,
            Multilingual = true,
            Vad,
        }, cancel);
        foreach (var clip in left)
        {
            if (!File.Exists(ReadyFile.Part(Of(clip))) || ReadyFile.CheckJson(ReadyFile.Part(Of(clip))) is not null)
            {
                if (end is StepResult.Failed) // CHK-6: the program goes in order, so it is because of this clip
                    run.Begin(clip);
                return end ?? new StepResult.Failed("проверка ответила не о всех клипах");
            }

            ReadyFile.Commit(Of(clip), ReadyFile.CheckJson);
            job.Database.Write(transaction => Keep(transaction, folder, job.Recording, clip));
        }

        return end;

        string Of(CheckedClip clip) => folder.SecondTranscript(job.Recording, clip.Id);
    }

    /// <summary>The file is there and is about this file of the clip.</summary>
    internal static void Keep(SqliteTransaction transaction, DataFolder folder, string recording, CheckedClip clip) => transaction.Connection!.Execute(
        """
        INSERT INTO transcripts (recording_id, clip_id, kind, model, settings, path) VALUES ($recording, $clip, 'second', $model, $settings, $path)
        ON CONFLICT (recording_id, ifnull(clip_id, ''), kind) DO UPDATE SET model = excluded.model, settings = excluded.settings, path = excluded.path
        """,
        ("$recording", recording), ("$clip", clip.Id.ToString()), ("$model", folder.Setting("whisper")), ("$settings", Settings(clip.Sha256)),
        ("$path", folder.Relative(folder.SecondTranscript(recording, clip.Id))));

    /// <summary>Null: this file of the clip is not heard.</summary>
    public static SpokenText? Read(StepJob job, CheckedClip clip) => IsHeard(job, clip)
        ? new([.. MontageJson.Read<Saved>(File.ReadAllText(job.Folder.SecondTranscript(job.Recording, clip.Id))).Segments
            .Select(p => new Spoken(p.S, p.E, p.Text))])
        : null;

    private static bool IsHeard(StepJob job, CheckedClip clip) => File.Exists(job.Folder.SecondTranscript(job.Recording, clip.Id))
        && job.Database.Connection.Scalar<long>("SELECT count(*) FROM transcripts WHERE clip_id = $clip AND kind = 'second' AND model = $model AND settings = $settings",
            ("$clip", clip.Id.ToString()), ("$model", job.Folder.Setting("whisper")), ("$settings", Settings(clip.Sha256))) > 0;

    private static string Settings(string? sha256) =>
        JsonSerializer.Serialize(new { compute = Compute, batch = Batch, language = Language, multilingual = true, vad = Vad, sha256 });
}
