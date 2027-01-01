using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Montage;

namespace ClipForge.Engine.Cameras;

public enum CameraAnswer { Right, NoWindow, Face }

/// <param name="At">Seconds of the recording; no two scenes have the same.</param>
/// <param name="Place">The frame that stands here, answered or not.</param>
/// <param name="Former">CHN-4: the frame from the former recording.</param>
/// <param name="Window">CAM-10: the number of the window, given by "right".</param>
public sealed record CameraScene(double At, Rect? Place = null, Rect? Former = null, CameraAnswer? Answer = null, int? Window = null)
{
    /// <summary>CAM-11: the list of banners that was at work here before the answer about the camera was changed.</summary>
    public string? Gone { get; init; }

    /// <summary>CAM-9: the list of banners that was answered on this very scene; another list is at work here now — it has to be answered too. Kept in the saved marking (CH-6).</summary>
    public string? Seen { get; init; }

    /// <summary>CAM-10: the list whose places were changed on this scene and not answered yet.</summary>
    public string? Changed { get; init; }

    /// <summary>CHN-4: the answer is of the program and not of the user; only for marking the banners.</summary>
    public bool IsGuessed { get; init; }
}

/// <summary>CAM-10: a window has one frame in all its scenes and a number that is never used again.</summary>
/// <param name="IsFormer">CHN-4: of a former recording: it stays although no scene has it.</param>
public sealed record CameraWindow(int Number, Rect Place, bool IsFormer = false);

/// <param name="IsOn">CAM-9: a place that is off is not blurred, but it is not lost.</param>
public sealed record Banner(Rect Place, bool IsOn = true);

/// <summary>CAM-9: the banners of one kind of scene.</summary>
/// <param name="Last">As they were answered or saved; null: never.</param>
/// <param name="Waits">CHN-4: they are of a former recording, or CAM-10: of two windows that became one; they need an answer though nothing is changed.</param>
public sealed record BannerList(IReadOnlyList<Banner> Places, IReadOnlyList<Banner>? Last = null, bool Waits = false)
{
    public static readonly BannerList None = new([]);

    [JsonIgnore]
    public bool IsEdited => !Places.SequenceEqual(Last ?? []);

    /// <summary>What is blurred: only what the user has confirmed.</summary>
    [JsonIgnore]
    public IEnumerable<Rect> Blurred => Waits ? [] : On(Last ?? []);

    /// <summary>CAM-9: a place that was confirmed is not covered any more: it was moved, taken away or turned off.</summary>
    [JsonIgnore]
    public bool IsLess => On(Last ?? []).Any(was => !On(Places).Any(now => now.X <= was.X && now.Y <= was.Y && now.X + now.Width >= was.X + was.Width && now.Y + now.Height >= was.Y + was.Height));

    public static IEnumerable<Rect> On(IReadOnlyList<Banner> places) => places.Where(b => b.IsOn).Select(b => b.Place);
}

/// <summary>CAM-12: the marking that is not saved yet, in the base as JSON. CH-6: the saved one is kept in the same words.</summary>
/// <param name="Recording">Empty: a profile that was not marked in the window.</param>
/// <param name="LastWindow">The last number given: they are not used again.</param>
/// <param name="LastPlace">Where the last confirmed window is.</param>
public sealed record CameraDraft(string Recording, IReadOnlyList<CameraScene> Scenes, int LastWindow = 0, Rect? LastPlace = null)
{
    private const string OfFace = "face", OfScreen = "screen", OfWindow = "screen_cam";
    private const int Frames = 8, NearPoints = 4;

    public IReadOnlyList<CameraWindow> Windows { get; init; } = [];

    /// <summary>By <see cref="Key"/>.</summary>
    public IReadOnlyDictionary<string, BannerList> Lists { get; init; } = new Dictionary<string, BannerList>();

    /// <summary>CAM-11: the answer for a channel without a window; null: the one the scenes tell.</summary>
    public CameraKind? Kind { get; init; }

    /// <summary>CHN-4: only the banners are marked.</summary>
    public bool OnlyBanners { get; init; }

    /// <summary>CAM-3: the middles of eight equal parts.</summary>
    public static CameraDraft New(string recording, double length) =>
        new(recording, [.. Enumerable.Range(0, Frames).Select(i => new CameraScene(length * (2 * i + 1) / (2 * Frames)))]);

    /// <summary>CHN-4: what the marking of this recording begins with.</summary>
    /// <param name="scenes">CH-6: the saved marking; null: there is none.</param>
    public static CameraDraft Of(Profile profile, string? scenes, string recording, double length, bool onlyBanners)
    {
        if (profile.Camera is null)
            return New(recording, length);
        var saved = Saved(profile, scenes);
        return saved.Recording == recording ? saved with { OnlyBanners = onlyBanners } : New(recording, length) with
        {
            LastWindow = saved.LastWindow,
            LastPlace = saved.LastPlace,
            Windows = [.. saved.Windows.Select(w => w with { IsFormer = true })],
            Lists = onlyBanners ? saved.Lists : saved.Lists.Where(l => l.Value.Places.Count > 0).ToDictionary(l => l.Key, l => l.Value with { Waits = true }),
            Kind = onlyBanners ? saved.Kind : null,
            OnlyBanners = onlyBanners,
        };
    }

    /// <summary>CH-6: a profile without a marking is good too: the windows are numbered by the order of the camera places.</summary>
    public static CameraDraft Saved(Profile profile, string? scenes)
    {
        if (scenes is not null)
            return Parse(scenes);
        var places = profile.Camera!.Places;
        return new("", [], places.Count, places.LastOrDefault())
        {
            Windows = [.. places.Select((p, i) => new CameraWindow(i + 1, p))],
            Lists = (profile.Banners ?? new Dictionary<string, IReadOnlyList<Rect>>()).ToDictionary(
                b => IndexOf(b.Key) is { } index ? KeyOf(index + 1) : b.Key, b => new BannerList([.. b.Value.Select(p => new Banner(p))], [.. b.Value.Select(p => new Banner(p))])),
            Kind = places.Count > 0 ? null : profile.Camera.Kind,
        };
    }

    /// <summary>The windows that go into the profile, in the order of their numbers.</summary>
    [JsonIgnore]
    public IReadOnlyList<CameraWindow> Kept => [.. Windows.Where(w => w.IsFormer || Of(w).Any()).OrderBy(w => w.Number)];

    /// <summary>The scenes where this window is confirmed.</summary>
    public IEnumerable<CameraScene> Of(CameraWindow window) => Scenes.Where(s => s.Answer == CameraAnswer.Right && s.Window == window.Number);

    /// <summary>CH-3.</summary>
    [JsonIgnore]
    public Camera Camera => Kept is { Count: > 0 } kept ? new(CameraKind.Places, [.. kept.Select(w => w.Place)])
        : new(Kind ?? (Scenes.Any(s => s.Answer == CameraAnswer.Face) ? CameraKind.NoWindow : CameraKind.None), []);

    /// <summary>Which list of banners this scene takes, by the number of its window; null: not answered.</summary>
    public string? Key(CameraScene scene) => scene.Answer switch
    {
        null => null,
        CameraAnswer.Right => KeyOf(scene.Window!.Value),
        CameraAnswer.Face when Camera.Kind != CameraKind.None => OfFace, // LAY-7: with no camera at all a face is a part of the screen
        _ => OfScreen,
    };

    /// <summary>BAN-1, CH-6: the same list as it is named in the profile.</summary>
    public string? Banners(CameraScene scene) => Key(scene) is { } key ? Name(key) : null;

    public BannerList List(CameraScene scene) => Lists.GetValueOrDefault(Key(scene) ?? "", BannerList.None);

    /// <summary>CAM-9: the user has answered about the banners on this very scene.</summary>
    public bool IsAnswered(CameraScene scene) => Key(scene) is { } key && scene.Seen == key
        && List(scene) is { Last: not null, Waits: false } list && !(list.IsEdited && scene.Changed == key);

    /// <summary>CH-6: the field of the profile; null: nothing is blurred. A kind of scene that was not met keeps what it had (CHN-4).</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, IReadOnlyList<Rect>>? Blurred => Lists.Select(l => (Name: Name(l.Key), Places: (IReadOnlyList<Rect>)[.. BannerList.On(l.Value.Last ?? [])]))
        .Where(l => l is { Name: not null, Places.Count: > 0 }).ToDictionary(l => l.Name!, l => l.Places) is { Count: > 0 } all ? all : null;

    /// <summary>CH-6: what is kept next to the profile when this draft is saved.</summary>
    /// <param name="former">The marking until now; when only the banners were marked, its camera and scenes stay.</param>
    public CameraDraft ToSave(CameraDraft? former)
    {
        var lists = Lists.Where(l => l.Value.Last is not null && Name(l.Key) is not null).ToDictionary(l => l.Key, l => new BannerList(l.Value.Last!, l.Value.Last));
        // CH-6: without its scenes the former marking has numbers made anew from the profile; the lists are by the numbers of this draft.
        return OnlyBanners ? (former!.Scenes.Count > 0 ? former : former with { Windows = Windows, LastWindow = LastWindow }) with { Lists = lists, Scenes = [.. former.Scenes.Select(s => s with { Seen = SeenOn(s) })] } : this with
        {
            Scenes = [.. Scenes.Select(s => s with { Former = null, Gone = null, Changed = null })],
            Windows = [.. Kept.Select(w => w with { IsFormer = !Of(w).Any() })], // one that was met here goes away like any other (CAM-10)
            Lists = lists,
            Kind = Kept.Count > 0 ? null : Camera.Kind,
        };

        // The scenes of another recording were not shown now: one that has lost a place has lost its answer too (CAM-9).
        string? SeenOn(CameraScene scene) => former!.Recording == Recording ? Scenes.FirstOrDefault(s => s.At == scene.At)?.Seen
            : scene.Seen is { } key && new BannerList(lists.GetValueOrDefault(key, BannerList.None).Places, former.Lists.GetValueOrDefault(key)?.Last).IsLess ? null : scene.Seen;
    }

    public CameraDraft With(string key, BannerList list) => this with { Lists = new Dictionary<string, BannerList>(Lists) { [key] = list } };

    /// <summary>CAM-10: the window goes to another place with its banners, in all the scenes where it stands.</summary>
    public CameraDraft Move(CameraWindow window, Rect place) => this with
    {
        Windows = [.. Windows.Select(w => w.Number == window.Number ? w with { Place = place } : w)],
        Scenes = [.. Scenes.Select(s => s.Window == window.Number && s.Place == window.Place ? s with { Place = place } : s)],
    };

    /// <summary>CAM-10: two windows were one. The common list of banners needs an answer.</summary>
    public CameraDraft Merge(CameraWindow window, CameraWindow into)
    {
        var (from, to) = (KeyOf(window.Number), KeyOf(into.Number));
        List<Banner> all = [.. new[] { to, from }.SelectMany(k => Lists.GetValueOrDefault(k, BannerList.None).Places).DistinctBy(b => b.Place)];
        var moved = Move(window, into.Place);
        return moved with
        {
            Windows = [.. moved.Windows.Where(w => w.Number != window.Number)],
            Scenes = [.. moved.Scenes.Select(s => s with { Window = s.Window == window.Number ? into.Number : s.Window, Seen = Left(s.Seen), Changed = Left(s.Changed) })],
            Lists = Lists.Where(l => l.Key != from && l.Key != to).Append(new(to, all.Count == 0 ? BannerList.None : new(all, all, Waits: true))).ToDictionary(),
        };

        string? Left(string? key) => key == from || key == to ? null : key;
    }

    /// <summary>CHN-4: the kind of a scene told by the program, for the banners.</summary>
    public CameraScene Told(CameraScene scene, string kind) => IndexOf(kind) is { } index
        ? scene with { Answer = CameraAnswer.Right, Window = Kept[index].Number, Place = Kept[index].Place, IsGuessed = true }
        : scene with { Answer = kind == OfFace ? CameraAnswer.Face : CameraAnswer.NoWindow, IsGuessed = true };

    /// <summary>The window with this name in the profile; null: it is not the name of a window.</summary>
    internal static int? IndexOf(string kind) => kind.StartsWith(OfWindow, StringComparison.Ordinal) ? int.Parse(kind[OfWindow.Length..], CultureInfo.InvariantCulture) : null;

    private static string KeyOf(int number) => $"w{number}";

    private string? Name(string key) => key[0] != 'w' ? key
        : Kept.Select((w, i) => (Key: KeyOf(w.Number), Name: $"{OfWindow}{i}")).FirstOrDefault(w => w.Key == key).Name;

    /// <summary>How far apart the sides are, the furthest of the four.</summary>
    internal static int Off(Rect a, Rect b) => new[] { a.X - b.X, a.Y - b.Y, a.X + a.Width - b.X - b.Width, a.Y + a.Height - b.Y - b.Height }.Max(Math.Abs);

    /// <summary>CAM-10: two frames of one window, each at its edge, are not further apart.</summary>
    internal static bool AreNear(Rect a, Rect b) => Off(a, b) <= NearPoints;

    /// <summary>CAM-10: more than half of the window is under the new frame.</summary>
    internal static bool Covers(Rect place, Rect window) =>
        2L * Math.Max(0, Math.Min(place.X + place.Width, window.X + window.Width) - Math.Max(place.X, window.X))
            * Math.Max(0, Math.Min(place.Y + place.Height, window.Y + window.Height) - Math.Max(place.Y, window.Y)) > (long)window.Width * window.Height;

    public string ToJson() => JsonSerializer.Serialize(this, MontageJson.Options);

    public static CameraDraft Parse(string json) => MontageJson.Read<CameraDraft>(json);
}
