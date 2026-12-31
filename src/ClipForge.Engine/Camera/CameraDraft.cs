using System.Text.Json;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Montage;

namespace ClipForge.Engine.Cameras;

public enum CameraAnswer { Right, NoWindow, Face }

/// <param name="At">Seconds of the recording; no two scenes have the same.</param>
/// <param name="Place">The frame that stands here, answered or not.</param>
/// <param name="Former">CHN-4: the frame from the former recording.</param>
/// <param name="Window">CAM-10: the number of the window, given by "right".</param>
public sealed record CameraScene(double At, Rect? Place = null, Rect? Former = null, CameraAnswer? Answer = null, int? Window = null);

/// <summary>CAM-12: the marking that is not saved yet, in the base as JSON.</summary>
/// <param name="LastWindow">The last number given: they are not used again.</param>
/// <param name="LastPlace">Where the last confirmed window is.</param>
public sealed record CameraDraft(string Recording, IReadOnlyList<CameraScene> Scenes, int LastWindow = 0, Rect? LastPlace = null)
{
    private const int Frames = 8;

    /// <summary>CAM-3: the middles of eight equal parts.</summary>
    public static CameraDraft New(string recording, double length) =>
        new(recording, [.. Enumerable.Range(0, Frames).Select(i => new CameraScene(length * (2 * i + 1) / (2 * Frames)))]);

    /// <summary>BAN-1, CH-6: which list of banners this scene takes; null: not answered.</summary>
    public string? Banners(CameraScene scene) => scene.Answer switch
    {
        null => null,
        CameraAnswer.Face => "face",
        CameraAnswer.NoWindow => "screen",
        _ => $"screen_cam{Scenes.Where(s => s.Answer == CameraAnswer.Right && s.Window < scene.Window).DistinctBy(s => s.Window).Count()}",
    };

    public string ToJson() => JsonSerializer.Serialize(this, MontageJson.Options);

    public static CameraDraft Parse(string json) => MontageJson.Read<CameraDraft>(json);
}
