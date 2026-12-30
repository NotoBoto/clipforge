using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>REN-1…REN-5; the renderer writes the subtitles and checks the clip itself.</summary>
public sealed class RenderStep : IStep
{
    public StepName Name => StepName.Render;

    public IReadOnlyList<StepFile> Files(StepJob job) => [new(job.Folder.Clip(job.Clip), _ => null), new(job.Folder.Subtitles(job.Recording, job.Clip))];

    public async Task<StepResult> RunAsync(StepJob job, CancellationToken cancel)
    {
        var (folder, clip) = (job.Folder, job.Folder.Clip(job.Clip));
        if (SettingsPaths.Missing(folder, "ffmpeg", "ffprobe") is { } wrong)
            return wrong;
        var subtitles = folder.Subtitles(job.Recording, job.Clip);
        Directory.CreateDirectory(folder.Clips);
        Directory.CreateDirectory(Path.GetDirectoryName(subtitles)!);
        var sheet = EditList.Parse(await File.ReadAllTextAsync(folder.Sheet(job.Recording, job.Clip), cancel));
        try
        {
            await new FfmpegClipRenderer(folder.Setting("ffmpeg"), folder.Setting("ffprobe"), job.Log)
                .RenderAsync(folder.Video(job.Recording), sheet, subtitles, ReadyFile.Part(clip), cancel);
            return new StepResult.Done();
        }
        catch (ProgramFailedException e)
        {
            return StepResult.Of(e.Result)!;
        }
    }
}
