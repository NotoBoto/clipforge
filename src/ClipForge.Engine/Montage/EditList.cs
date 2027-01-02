using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ClipForge.Engine.Montage;

/// <summary>A rectangle of the recording's frame, in its pixels.</summary>
public sealed record Crop(int X, int Y, int Width, int Height);

/// <summary>Where the left edge of a moving crop is at a second of the recording; between two points it moves evenly.</summary>
public sealed record CropPoint(double Time, double X);

public enum SceneKind
{
    /// <summary>The streamer fills the frame: one 9:16 crop.</summary>
    Face,

    /// <summary>A screen with a camera window: the face on top, the screen below.</summary>
    ScreenCam,

    /// <summary>A screen without a camera: whole, over a blurred copy.</summary>
    Screen,
}

/// <summary>
/// LAY-3. <paramref name="Crop"/> belongs to Face; it is the still place, <paramref name="Path"/> moves it when the
/// style follows the face (LAY-9). <paramref name="CamCrop"/> and <paramref name="ScreenCrop"/> belong to ScreenCam.
/// </summary>
public sealed record Scene(
    double Start,
    double End,
    SceneKind Kind,
    Crop? Crop = null,
    IReadOnlyList<CropPoint>? Path = null,
    Crop? CamCrop = null,
    Crop? ScreenCrop = null);

/// <summary>
/// ZOOM-1…ZOOM-5: the clip grows evenly from <paramref name="Start"/> to <paramref name="End"/> up to
/// <paramref name="Scale"/> and is back at <paramref name="Back"/>. <paramref name="X"/>, <paramref name="Y"/> is the
/// point that stays in its place, in pixels of the clip.
/// </summary>
public sealed record Zoom(double Start, double End, double Back, double Scale, double X, double Y);

/// <summary>
/// BAN-2: a place of the recording's frame that is blurred from <paramref name="Start"/> to <paramref name="End"/>;
/// <paramref name="Sigma"/> is the strength, in its pixels too.
/// </summary>
public sealed record Blur(Crop Place, double Start, double End, double Sigma);

/// <summary>
/// EDL-1: everything a clip is made of besides the video. All times are seconds of the recording, so a moved border
/// changes only <see cref="Start"/> or <see cref="End"/>: the outer scenes are stretched or cut to the borders, words
/// that are not whole inside them are left out.
/// <para><see cref="Words"/> are shown as they are written here. Whoever puts them into the sheet (the layout step,
/// session 2.12) must first pass them through <see cref="Subtitles.Replace"/> with the list of the channel (SUB-7).</para>
/// <para><see cref="Zooms"/>: null in a sheet made before them or with the zooms switched off (ZOOM-6).</para>
/// <para><see cref="Blurs"/>: null in a sheet made before them or by a profile without places of banners (BAN-1).</para>
/// <para><see cref="Rebuild"/>: EDL-3, null in a sheet made before it or not rendered yet. Nothing here reads it, so it may have any form.</para>
/// </summary>
public sealed record EditList(
    int Version,
    Guid Clip,
    double Start,
    double End,
    IReadOnlyList<Scene> Scenes,
    IReadOnlyList<Word> Words,
    Style Style,
    IReadOnlyList<Zoom>? Zooms = null,
    IReadOnlyList<Blur>? Blurs = null,
    JsonNode? Rebuild = null)
{
    public const int CurrentVersion = 1;

    // the words stay readable, as the worker writes them
    private static readonly JsonSerializerOptions Readable = new(MontageJson.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Reads a sheet and checks it: it is written by another program.</summary>
    public static EditList Parse(string json) => MontageJson.Read<EditList>(json).Checked();

    public string ToJson() => JsonSerializer.Serialize(this, Readable);

    public EditList Checked()
    {
        Require(Version == CurrentVersion, "unknown version");
        Require(Start >= 0 && End > Start, "borders");
        // a null inside a list passes the reader: it checks only the properties
        Require(Scenes.Count > 0 && Scenes.All(s => s is not null && s.Path?.Contains(null!) != true), "no scenes");
        for (var i = 0; i < Scenes.Count; i++)
        {
            var scene = Scenes[i];
            Require(scene.End > scene.Start, $"scene {i}: borders");
            Require(i == 0 || Math.Abs(scene.Start - Scenes[i - 1].End) < 0.001, $"scene {i}: a gap or an overlap");
            Require(scene.Kind != SceneKind.Face || Fits(scene.Crop), $"scene {i}: crop");
            Require(scene.Kind != SceneKind.ScreenCam || (Fits(scene.CamCrop) && Fits(scene.ScreenCrop)), $"scene {i}: crops");
            Require(scene.Path is null || scene.Path.Zip(scene.Path.Skip(1)).All(p => p.Second.Time > p.First.Time), $"scene {i}: path");
        }
        Require(Words.All(w => w is not null && w.End >= w.Start), "words");
        Require(Zooms is null || Zooms.All(z => z is { Scale: > 1 and <= 2, X: >= 0 and <= FfmpegClipRenderer.Width, Y: >= 0 and <= FfmpegClipRenderer.Height }
            && z.Start < z.End && z.End < z.Back && Scenes.Any(s => s.Kind == SceneKind.Face && s.Start <= z.Start && z.Back <= s.End)), "zooms");
        Require(Zooms is null || Zooms.Zip(Zooms.Skip(1)).All(z => z.First.Back <= z.Second.Start), "zooms: an overlap");
        Require(Blurs is null || Blurs.All(b => b is { Sigma: > 0 and <= 1024 } && b.Start < b.End && Fits(b.Place)), "blurs");
        Style.Checked();
        return this;
    }

    private static bool Fits(Crop? crop) => crop is { X: >= 0, Y: >= 0, Width: > 0, Height: > 0 };

    private static void Require(bool ok, string what)
    {
        if (!ok)
        {
            throw new InvalidDataException($"edit list: {what}");
        }
    }
}

internal static class MontageJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("null");
}
