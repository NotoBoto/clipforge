using System.ComponentModel;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Pipeline.Work;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Cameras; // not Camera: it would hide the record of that name from the whole engine

/// <summary>CHN-4: the kind of the scene of one frame, told by the same code as in the step "layout". On the processor, outside the queue (CAM-13).</summary>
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
        var answer = frame + ".kind";
        try
        {
            var end = await Worker.RunAsync(folder, frame + ".json", "frame_kind", new
            {
                Frame = frame,
                Width = width,
                Height = height,
                Cameras = camera.Places.Select(p => p.On(width, height)),
                Out = answer,
            }, log, start => start with { Hang = Hang, HalfOfCores = true }, cancel);
            return StepResult.Of(end) is null ? await File.ReadAllTextAsync(answer, cancel) : null;
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or RefusedException)
        {
            log?.Write("the kind of a frame", e);
            return null;
        }
        finally
        {
            Worker.Delete(answer, log);
        }
    }
}
