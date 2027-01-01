using System.ComponentModel;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Cameras; // not Camera: it would hide the record of that name from the whole engine

/// <summary>CHN-4, CAM-14: what of the frames the step "layout" would know, told by its own code. On the processor, outside the queue (CAM-13).</summary>
public sealed class FrameKind(DataFolder folder, TechLog? log)
{
    /// <summary>The command tells no progress, so this is the limit of the whole of it. Chosen (CHN-4): it takes seconds.</summary>
    internal HangLimit Hang { get; init; } = new(TimeSpan.FromSeconds(30), ProgressOnly: true);

    /// <param name="frame">A picture of width × height, as large as the video: a smaller one has other borders. Two files lie next to it meanwhile, as tmp\ is cleared before every step.</param>
    /// <param name="cancel">Closes the program; the task ends, with <see cref="OperationCanceledException"/>, when it is gone.</param>
    /// <returns>"face", "screen" or "screen_camN", as in the banners of the profile (CH-6). Null: not known, the program failed or hung.</returns>
    public async Task<string?> AskAsync(string frame, int width, int height, Camera camera, CancellationToken cancel)
    {
        if (camera.Kind == CameraKind.None)
            return "screen"; // LAY-7: a face is not the streamer's
        return await RunAsync(frame, "frame_kind", answer => new
        {
            Frame = frame,
            Width = width,
            Height = height,
            Cameras = camera.Places.Select(p => p.On(width, height)),
            Out = answer,
        }, cancel);
    }

    /// <summary>CAM-14: on which frames the window marked here is known by its border.</summary>
    /// <param name="frames">A file with the bytes of the pictures of the screen, one after another.</param>
    /// <returns>As many as there are frames. Null: not known, the program failed or hung.</returns>
    public async Task<IReadOnlyList<bool>?> SeenAsync(string frames, int count, Rect mark, CancellationToken cancel) =>
        await RunAsync(frames, "mark_seen", answer => new { Frames = frames, Mark = mark, Out = answer }, cancel) is { } seen && seen.Length == count ? [.. seen.Select(s => s == '1')] : null;

    /// <param name="job">By the file for the answer.</param>
    private async Task<string?> RunAsync(string frame, string step, Func<string, object> job, CancellationToken cancel)
    {
        var answer = frame + ".kind";
        try
        {
            var end = await Worker.RunAsync(folder, frame + ".json", step, job(answer), log, start => start with { Hang = Hang, HalfOfCores = true }, cancel);
            return StepResult.Of(end) is null ? await File.ReadAllTextAsync(answer, cancel) : null;
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or RefusedException)
        {
            log?.Write(step, e);
            return null;
        }
        finally
        {
            Worker.Delete(answer, log);
        }
    }
}
