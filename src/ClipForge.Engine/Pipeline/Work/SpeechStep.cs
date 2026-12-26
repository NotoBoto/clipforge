using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>ASR-1…ASR-3; an empty transcript is the loop's case (ASR-4).</summary>
public sealed class SpeechStep : IStep
{
    private const string Compute = "float16";
    private const int Batch = 8;

    public StepName Name => StepName.Speech;
    public int? CardStartMiB => CardGuard.DefaultStartMiB;

    public IReadOnlyList<StepFile> Files(StepJob job) => [new(job.Folder.Transcript(job.Recording), ReadyFile.CheckJsonLines)];

    public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
    {
        var (folder, transcript, language) = (job.Folder, job.Folder.Transcript(job.Recording), job.Profile.Language);
        if (SettingsPaths.Missing(folder, "python", "ffmpeg", "whisper") is { } wrong)
            return wrong;
        var model = folder.Setting("whisper");
        return await Worker.RunAsync(job, "speech", new
        {
            Video = folder.Video(job.Recording),
            Audio = Path.Combine(folder.Temp, "speech.pcm"),
            Out = ReadyFile.Part(transcript),
            Ffmpeg = folder.Setting("ffmpeg"),
            Model = model,
            Compute,
            Batch,
            Language = language,
        }, cancel) ?? new StepResult.Done(transaction => transaction.Connection!.Execute(
            """
            INSERT INTO transcripts (recording_id, kind, model, settings, path) VALUES ($recording, 'first', $model, $settings, $path)
            ON CONFLICT (recording_id, ifnull(clip_id, ''), kind) DO UPDATE SET model = excluded.model, settings = excluded.settings, path = excluded.path
            """,
            ("$recording", job.Recording), ("$model", model), ("$path", folder.Relative(transcript)),
            ("$settings", JsonSerializer.Serialize(new { compute = Compute, batch = Batch, language }))));
    }
}
