using ClipForge.Engine.Cameras;
using ClipForge.Engine.Channels;

namespace ClipForge.Engine.Screens;

/// <summary>The buttons of the bottom bar.</summary>
public enum CameraButton { Right, Fix, NoWindow, Face, AddFrame, AddScene, Back }

public sealed record CameraChoice(CameraButton Button, string Text, bool IsMain = false);

/// <summary>CAM-3: the words instead of the frames.</summary>
public sealed record CameraMessage(string Title, string Text)
{
    public static readonly CameraMessage Preparing = new("Достаём кадры из записи…", ""),
        NotYet = new("Кадров пока нет", "Они появятся, как только скачается первая запись канала."),
        Failed = new("Кадров пока нет", "Программа не смогла достать их из видео. Откройте этот экран ещё раз позже."),
        Gone = new("Кадров нет: видео этой записи удалено", "Отметить камеру можно будет на следующей записи канала.");
}

/// <param name="At">The scene it opens.</param>
public sealed record CameraThumb(double At, string Name, string Word, Mark Mark, bool IsNow);

/// <summary>CAM-1…CAM-8, CAM-12: the marking of the camera by hand. The window tells it what was pressed and draws what it says.</summary>
public sealed class CameraPage
{
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(0.9); // the slowest double click that Windows lets one choose
    private const double SameScene = 1; // seconds, CAM-6
    private const int NewWidth = 40, NewHeight = 24; // a smaller stroke of the mouse on an empty place is not a frame

    private readonly Dictionary<double, Picture> pictures;
    private readonly TimeProvider clock;
    private long since;
    private (Sides Sides, double X, double Y, double Reach, Rect? From, bool Moved)? pull;
    private Picture? found;
    private bool isFailed;

    /// <summary>What the frames are of.</summary>
    public static string Under(DateTimeOffset? recording, DateTimeOffset now) => "Обводится только маленькое окошко, в котором видно стримера. Остальное обводить не нужно."
        + (recording is { } at ? $" Кадры из записи {Russian.Day(at.ToLocalTime(), now)}, {Russian.Time(at.ToLocalTime())}." : "");

    /// <param name="pictures">CAM-3: of the scenes that ffmpeg has prepared, at least one; the others are not asked about.</param>
    public CameraPage(CameraDraft draft, double length, IEnumerable<KeyValuePair<double, Picture>> pictures, TimeProvider clock)
    {
        (Draft, Length, this.clock, this.pictures) = (draft, length, clock, new(pictures));
        Open((Scenes.FirstOrDefault(s => s.Answer is null) ?? Scenes[0]).At);
    }

    /// <summary>Another object after every change: it is time to keep it.</summary>
    public CameraDraft Draft { get; private set; }
    public double Length { get; }
    public CameraScene Now { get; private set; } = null!;

    /// <summary>CAM-7: the side chosen by a click.</summary>
    public Sides Side { get; private set; }

    /// <summary>The frame as it was drawn, if it has been moved to the edge since.</summary>
    public Rect? Mine { get; private set; }

    /// <summary>The sides whose edge was not found.</summary>
    public Sides Missing { get; private set; }

    /// <summary>CAM-6: the place in the recording that the slider shows instead of a scene.</summary>
    public double? Look { get; private set; }

    public IReadOnlyList<CameraScene> Scenes => [.. Draft.Scenes.Where(s => pictures.ContainsKey(s.At))];

    /// <summary>Null: it is not ready yet.</summary>
    public Picture? Picture => Look is null ? pictures[Now.At] : found;
    public Picture PictureOf(CameraThumb thumb) => pictures[thumb.At];

    /// <summary>CAM-4: only then may it be saved (task 3.14).</summary>
    public bool IsComplete => Scenes.All(s => s.Answer is not null);

    /// <summary>CAM-8: the bottom bar does not listen yet.</summary>
    public bool IsHeld => clock.GetElapsedTime(since) < Hold;

    public string Title => Look is not null ? "Этой сцены нет среди кадров?" : $"Сцена {Number(Now)} из {Scenes.Count}. " + Now switch
    {
        { Answer: CameraAnswer.Face } => "Здесь ничего делать не нужно",
        { Answer: CameraAnswer.NoWindow } => "Здесь окошка нет",
        { Place: not null } => "Рамка стоит по краю окошка, лицо целиком?",
        _ => "Есть ли здесь окошко с камерой?",
    };

    public string Below => Look is not null
        ? isFailed ? "Этот кадр не получился. Сдвиньте ползунок." : "Добавьте её и ответьте, есть ли на ней окошко."
        : Now switch
        {
            { Answer: CameraAnswer.Face } => "Лицо стримера и так на весь кадр. Программа сама вырежет его и будет следить за ним. При быстром движении лицо может ненадолго выйти за край.",
            { Answer: CameraAnswer.NoWindow } => "Так вы ответили. В клипе экран виден целиком, сверху и снизу размытый фон.",
            { Answer: CameraAnswer.Right } => "Вы ответили «Верно». Если сдвинуть рамку, нужно ответить ещё раз.",
            { Place: null } => "Если есть, обведите его мышью по краю. Если нет, выберите ответ внизу.",
            _ when Mine is not null || Missing != Sides.None => Edges(),
            { Place: var place, Former: var former } when place == former => "Окошко стояло здесь на прежней записи. Проверьте рамку.",
            _ => "Эту рамку поставили вы.",
        };

    /// <summary>CAM-6: the words over the slider.</summary>
    public string Where => $"Нужной сцены нет? Найдите её в записи: {Russian.Place(Look ?? Now.At)} из {Russian.Place(Length)}";

    /// <summary>The picture for the slider is being made.</summary>
    public bool IsWaiting => Look is not null && found is null && !isFailed;

    /// <summary>What is written on the frame.</summary>
    public string Tag => Side switch
    {
        Sides.Left => "Левая сторона",
        Sides.Right => "Правая сторона",
        Sides.Top => "Верхняя сторона",
        Sides.Bottom => "Нижняя сторона",
        _ => "Камера",
    };

    public string Answered => $"Отвечено: {Scenes.Count(s => s.Answer is not null)} из {Scenes.Count}";

    public bool CanRemove => Look is null && Now.Place is not null;
    public bool CanReturnMine => Look is null && Mine is not null;
    public bool CanReturnFormer => Look is null && Now.Former is not null && Now.Place != Now.Former;

    public Same<CameraChoice> Buttons => new(Look is not null
        ? [new(CameraButton.AddScene, "Добавить эту сцену", true), new(CameraButton.Back, "Вернуться к сценам")]
        : Now.Place is not null
        ? [new(CameraButton.Right, "Верно", true), new(CameraButton.Fix, "Поправить"), NoWindow, Face]
        : [NoWindow, Face, new(CameraButton.AddFrame, "Добавить рамку")]);

    private static CameraChoice NoWindow => new(CameraButton.NoWindow, "Здесь окошка нет");
    private static CameraChoice Face => new(CameraButton.Face, "Лицо и так на весь кадр");

    public Same<CameraThumb> Thumbs => new(Scenes.Select(s => new CameraThumb(s.At, $"Сцена {Number(s)}", s switch
    {
        { Answer: CameraAnswer.Right } => "верно",
        { Answer: CameraAnswer.NoWindow } => "окошка нет",
        { Answer: CameraAnswer.Face } => "лицо на весь кадр",
        { Place: not null } => "проверьте",
        _ => "ответьте",
    }, s.Answer switch { null => Mark.NeedsYou, CameraAnswer.NoWindow => Mark.Nothing, _ => Mark.Done }, Look is null && s.At == Now.At)));

    /// <summary>LAY-3: what of the picture goes where in the clip of 1080×1920, over a blurred copy of it; empty: not known yet. The crops are in the middle, the program looks for a better place.</summary>
    public IReadOnlyList<(Rect From, Rect To)> Clip => Now switch
    {
        _ when Look is not null => [],
        { Answer: CameraAnswer.Face } => [(Middle(new(0, 0, 1920, 1080), 1080, 1920), new(0, 0, 1080, 1920))],
        { Answer: CameraAnswer.NoWindow } => [(new(0, 0, 1920, 1080), new(0, 656, 1080, 608))],
        { Place: { } place } => [(Middle(place, 1080, 768), new(0, 0, 1080, 768)), (Middle(new(0, 0, 1920, 1080), 1080, 1152), new(0, 768, 1080, 1152))],
        _ => [],
    };

    public void Open(double at)
    {
        Now = Scenes.Single(s => s.At == at);
        (Look, Mine, Missing, Side, pull) = (null, null, Sides.None, Sides.None, null);
        since = clock.GetTimestamp();
    }

    /// <summary>A button of the bottom bar.</summary>
    /// <returns>Null or what to say.</returns>
    public string? Press(CameraButton button)
    {
        if (IsHeld)
            return null;
        switch (button)
        {
            case CameraButton.Right:
                var number = Now.Window ?? Draft.LastWindow + 1; // of a window that was only moved it stays
                Draft = Draft with { LastWindow = Math.Max(Draft.LastWindow, number), LastPlace = Now.Place };
                Answer(Now with { Answer = CameraAnswer.Right, Window = number });
                break;
            case CameraButton.NoWindow:
                Answer(Now with { Answer = CameraAnswer.NoWindow, Place = null, Window = null });
                break;
            case CameraButton.Face:
                Answer(Now with { Answer = CameraAnswer.Face, Place = null, Window = null });
                break;
            case CameraButton.AddFrame:
                Put(Draft.LastPlace ?? new(720, 405, 480, 270));
                since = clock.GetTimestamp(); // other buttons are in its place now
                break;
            case CameraButton.AddScene when Look is { } at && Scenes.FirstOrDefault(s => Math.Abs(s.At - at) < SameScene) is { } same:
                Open(same.At);
                return "Такая сцена уже есть среди кадров";
            case CameraButton.AddScene when Look is { } at && found is not null:
                pictures[at] = found;
                Draft = Draft with { Scenes = [.. Draft.Scenes.Where(s => s.At != at), new(at)] };
                Open(at);
                break;
            case CameraButton.Back:
                Open(Now.At);
                break;
        }

        return null;
    }

    /// <summary>CAM-6: the slider was moved; its picture comes later.</summary>
    public void LookAt(double at)
    {
        if (Look is null)
            since = clock.GetTimestamp(); // the buttons have changed
        (Look, found, isFailed) = (at, null, false);
    }

    /// <param name="picture">Null: ffmpeg could not.</param>
    public void Found(double at, Picture? picture)
    {
        if (Look == at)
            (found, isFailed) = (picture, picture is null);
    }

    /// <summary>CHN-4, task 3.14: the former frame is seen on this scene. It may come late: what the user has done by then stays.</summary>
    public void SetFormer(double at, Rect former)
    {
        var scene = Draft.Scenes.Single(s => s.At == at);
        var isFree = scene is { Place: null, Answer: null } && !(scene.At == Now.At && pull is not null);
        Change(scene with { Former = former, Place = isFree ? former : scene.Place });
        if (isFree && scene.At == Now.At)
            since = clock.GetTimestamp();
    }

    /// <summary>What a press here would take; for the pointer of the mouse.</summary>
    public Sides Under(double x, double y, double reach) => Look is null && Now.Place is { } place ? Places.At(place, x, y, reach) : Sides.None;

    /// <summary>The mouse button is down, in points of the picture.</summary>
    /// <param name="reach">How far from the frame it is still taken.</param>
    /// <returns>Null or what to say.</returns>
    public string? Down(double x, double y, double reach)
    {
        Side = Sides.None;
        if (Look is not null)
            return null;
        var sides = Under(x, y, reach);
        if (sides == Sides.None && Now.Place is not null)
            return "Рамка уже есть. Потяните её за край или уберите";
        pull = (sides, x, y, reach, Now.Place, false);
        return null;
    }

    public void Move(double x, double y)
    {
        if (pull is not { } now)
            return;
        (x, y) = (Math.Clamp(x, 0, Picture.Width), Math.Clamp(y, 0, Picture.Height));
        var (dx, dy) = ((int)Math.Round(x - now.X), (int)Math.Round(y - now.Y));
        if (!now.Moved && (now.From is null ? Math.Abs(dx) <= NewWidth || Math.Abs(dy) <= NewHeight : Math.Max(Math.Abs(dx), Math.Abs(dy)) < now.Reach / 4))
            return; // a hand trembles in a click
        pull = now with { Moved = true };
        Put(now.From is { } from ? Places.Pull(from, now.Sides, dx, dy, Places.LeastCamera)
            : Places.Between((int)Math.Round(now.X), (int)Math.Round(now.Y), (int)Math.Round(x), (int)Math.Round(y), Places.LeastCamera));
    }

    /// <summary>The mouse button is up: a moved frame goes to the edge of the window, a click chooses a side.</summary>
    public void Up()
    {
        if (pull is not { } now)
            return;
        pull = null;
        if (!now.Moved)
        {
            Side = Places.Each.Contains(now.Sides) ? now.Sides : Sides.None;
            return;
        }

        var mine = Now.Place!;
        var (place, missing) = Places.Snap(pictures[Now.At], mine, now.From is null ? Sides.All : now.Sides);
        Put(place);
        (Mine, Missing) = (place == mine ? null : mine, missing);
    }

    /// <summary>An arrow; -1, 0 or 1 each way.</summary>
    /// <returns>False: there is nothing to move.</returns>
    public bool Arrow(int dx, int dy, bool shift)
    {
        if (!CanRemove || pull is not null)
            return false;
        var (sides, step) = Side != Sides.None ? (Side, 1) : (shift ? Sides.Right | Sides.Bottom : Sides.All, 4);
        var place = Places.Pull(Now.Place!, sides, dx * step, dy * step, Places.LeastCamera);
        if (place != Now.Place)
            Put(place);
        return true;
    }

    public void Remove()
    {
        Put(null);
        Side = Sides.None;
    }

    public void ReturnMine() => Put(Mine);

    public void ReturnFormer() => Put(Now.Former);

    /// <summary>CAM-4: a frame that has changed is not answered.</summary>
    private void Put(Rect? place)
    {
        Change(Now with { Place = place, Answer = null, Window = place is null ? null : Now.Window });
        (Mine, Missing) = (null, Sides.None);
    }

    /// <summary>And on to the next scene that waits for an answer; none — it stays here.</summary>
    private void Answer(CameraScene scene)
    {
        Change(scene);
        var after = Scenes.SkipWhile(s => s.At != scene.At);
        Open((after.Concat(Scenes).FirstOrDefault(s => s.Answer is null) ?? scene).At);
    }

    private void Change(CameraScene scene)
    {
        Draft = Draft with { Scenes = [.. Draft.Scenes.Select(s => s.At == scene.At ? scene : s)] };
        if (scene.At == Now.At)
            Now = scene;
    }

    private int Number(CameraScene scene) => Scenes.TakeWhile(s => s.At != scene.At).Count() + 1;

    private string Edges()
    {
        List<string> words = Mine is null ? [] : ["Рамка подтянута к краю окошка."];
        var names = Places.Each.Zip(["слева", "сверху", "справа", "снизу"]).Where(s => Missing.HasFlag(s.First)).Select(s => s.Second).ToList();
        if (names.Count > 0)
            words.Add($"Край окошка не найден: {string.Join(", ", names)}. Проверьте {(names.Count == 1 ? "эту сторону" : "эти стороны")}.");
        return string.Join(' ', words);
    }

    /// <summary>The largest part of these proportions, from the middle.</summary>
    private static Rect Middle(Rect of, int width, int height)
    {
        var (w, h) = of.Width * height > of.Height * width ? (of.Height * width / height, of.Height) : (of.Width, of.Width * height / width);
        return new(of.X + (of.Width - w) / 2, of.Y + (of.Height - h) / 2, w, h);
    }
}
