using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;

namespace ClipForge.Engine.Pipeline.Work;

/// <summary>REN-1…REN-5, EDL-3; the renderer writes the subtitles and checks the clip itself.</summary>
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
        var list = folder.Sheet(job.Recording, job.Clip);
        var sheet = EditList.Parse(await File.ReadAllTextAsync(list, cancel));
        try
        {
            await new FfmpegClipRenderer(folder.Setting("ffmpeg"), folder.Setting("ffprobe"), job.Log)
                .RenderAsync(folder.Video(job.Recording), sheet, subtitles, ReadyFile.Part(clip), cancel);
            var sha256 = ClipStates.Sha256(ReadyFile.Part(clip)) ?? throw new FileNotFoundException("no clip after the render");
            await File.WriteAllTextAsync(ReadyFile.Part(list), (sheet with { Rebuild = FfmpegClipRenderer.Rebuild(sheet.Style) }).ToJson(), cancel);
            ReadyFile.Commit(list, LayoutStep.Check);
            return new StepResult.Done(transaction => ClipStates.Rendered(transaction, job.Database.Clock, job.Clip, sha256)); // CLIP-3
        }
        catch (ProgramFailedException e)
        {
            return StepResult.Of(e.Result)!;
        }
    }
}
