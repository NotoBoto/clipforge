using ClipForge.Engine.Cameras;
using ClipForge.Engine.Channels;

namespace ClipForge.Engine.Screens;

/// <summary>The buttons of the bottom bar.</summary>
public enum CameraButton { Right, Fix, NoWindow, Face, AddFrame, AddScene, Back, Same, Other, Everywhere, OnlyHere, Sum, Banners, BlurRight, EndBanners, BlurSo, BlurAsBefore, Find }

/// <summary>CAM-9, CAM-11: what the screen is about. Finish: "Закончить с баннерами" asks about every scene whose places were changed.</summary>
public enum CameraStage { Camera, Banners, Finish, Sum }

public sealed record CameraChoice(CameraButton Button, string Text, bool IsMain = false)
{
    public override string ToString() => Text;
}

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

/// <summary>A frame on the picture: of the camera or of a banner.</summary>
public sealed record CameraBox(Rect Place, string Tag, bool IsBanner, bool IsOn, bool IsNow);

/// <summary>CAM-9: a banner in the list next to the picture.</summary>
public sealed record BannerRow(int Index, string Name, bool IsOn)
{
    public override string ToString() => Name;
}

/// <summary>CAM-11: a scene as it will be in the clips.</summary>
public sealed record CameraCard(double At, string Name, string Answer, string Banners);

/// <param name="Window">The number of a former window that can be taken away.</param>
public sealed record CameraNote(string Title, string Text, bool IsWarning, int? Window = null)
{
    public override string ToString() => Title;
}

/// <summary>CHN-4: a frame whose kind is to be told by the program.</summary>
/// <param name="Windows">The numbers of the places of the camera; empty: only the kind itself is needed.</param>
public sealed record KindQuestion(double At, Camera Camera, IReadOnlyList<int> Windows);

/// <summary>CAM-14: on which of these frames would the layout know a window marked here?</summary>
public sealed record MarkQuestion(Rect Place, IReadOnlyList<double> At);

/// <summary>CAM-1…CAM-12, CAM-14: the marking of the camera and of the banners by hand. The window tells it what was pressed and draws what it says.</summary>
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
    private double? adding; // CHN-4: a scene for the banners only, it waits for its kind
    private readonly HashSet<double> told = [];
    private readonly Dictionary<(Rect Place, double At), bool?> seen = []; // CAM-14; null: the program could not tell
    private int banner; // the one that is moved
    private (int Window, bool OnlyHere)? same; // CAM-10: is it the same window
    private bool isMoving; // CAM-10: everywhere or only here

    /// <summary>What the frames are of.</summary>
    public static string Under(DateTimeOffset? recording, DateTimeOffset now) => "Обводится только маленькое окошко, в котором видно стримера. Остальное обводить не нужно."
        + (recording is { } at ? $" Кадры из записи {Russian.Day(at.ToLocalTime(), now)}, {Russian.Time(at.ToLocalTime())}." : "");

    /// <param name="pictures">CAM-3: of the scenes that ffmpeg has prepared, at least one; the others are not asked about.</param>
    public CameraPage(CameraDraft draft, double length, IEnumerable<KeyValuePair<double, Picture>> pictures, TimeProvider clock)
    {
        (Draft, Length, this.clock, this.pictures) = (draft, length, clock, new(pictures));
        if (draft.OnlyBanners)
            ToBanners();
        else if (Scenes.FirstOrDefault(s => s.Answer is null) is { } scene)
            Open(scene.At);
        else
            Open(Scenes[0].At, CameraStage.Sum);
    }

    /// <summary>Another object after every change: it is time to keep it.</summary>
    public CameraDraft Draft { get; private set; }
    public double Length { get; }
    public CameraScene Now { get; private set; } = null!;
    public CameraStage Stage { get; private set; }

    /// <summary>The list of banners of this scene.</summary>
    private BannerList List => Draft.List(Now);
    private bool IsOfBanners => Stage is CameraStage.Banners or CameraStage.Finish;
    private bool IsAsked => same is not null || isMoving;

    /// <summary>CAM-7: the side chosen by a click.</summary>
    public Sides Side { get; private set; }

    /// <summary>The frame as it was drawn, if it has been moved to the edge since.</summary>
    public Rect? Mine { get; private set; }

    /// <summary>The sides whose edge was not found.</summary>
    public Sides Missing { get; private set; }

    /// <summary>CAM-6: the place in the recording that the slider shows instead of a scene.</summary>
    public double? Look { get; private set; }

    /// <summary>CHN-4: a scene of an unknown kind has no list of banners to mark.</summary>
    public IReadOnlyList<CameraScene> Scenes => [.. Draft.Scenes.Where(s => pictures.ContainsKey(s.At) && !(Draft.OnlyBanners && s.Answer is null))];

    /// <summary>Null: it is not ready yet.</summary>
    public Picture? Picture => Look is null ? pictures[Now.At] : found;
    public Picture PictureOf(double at) => pictures[at];

    /// <summary>CAM-4: only then may it be saved.</summary>
    public bool IsComplete => Scenes.All(s => s.Answer is not null);

    /// <summary>CAM-8: the bottom bar does not listen yet.</summary>
    public bool IsHeld => clock.GetElapsedTime(since) < Hold;

    public string Heading => Stage switch { CameraStage.Camera => "Где на экране стример", CameraStage.Sum => "Проверьте и сохраните", _ => "Какие баннеры размыть" };

    /// <summary>Under the heading; empty: what the frames are of.</summary>
    public string UnderHeading => Stage switch
    {
        CameraStage.Camera => "",
        CameraStage.Sum => "Так будут выглядеть клипы. Изменения подействуют на записи, в которых выбор моментов ещё не начался.",
        _ => "Место размывается всё время, пока идёт эта сцена. Даже когда рекламы нет, пятно остаётся. Места, которые вы не подтвердили, не размоются.",
    };

    public string Title => Look is not null ? "Этой сцены нет среди кадров?" : $"Сцена {Number(Now)} из {Scenes.Count}. " + Now switch
    {
        _ when Stage == CameraStage.Finish => Now.Changed != Draft.Key(Now) ? "Вы меняли места для таких сцен. Сохранить их?"
            : $"Вы меняли места {(Alike.Where(s => s.At != Now.At && s.Changed == Draft.Key(s)).ToList() is { Count: > 0 } others ? $"здесь и {Numbers("на сцене", "на сценах", others)}" : "на этой сцене")}. Сохранить их?",
        _ when Stage == CameraStage.Banners => List.Places.Count > 0 ? "Размыть эти места?" : "Есть ли здесь баннеры?",
        _ when same is { } asked => $"Окошко того же размера и на том же месте, что {(SceneOf(asked.Window) is { } n ? $"на сцене {n}" : WindowOf(asked.Window).IsFormer ? "на прежней записи" : "вы убрали")}?",
        _ when isMoving => $"Подвинуть окошко и {Numbers("на сцене", "на сценах", Others)}?",
        { Answer: CameraAnswer.Face } => "Здесь ничего делать не нужно",
        { Answer: CameraAnswer.NoWindow } => "Здесь окошка нет",
        { Place: not null } => "Рамка стоит по краю окошка, лицо целиком?",
        _ => "Есть ли здесь окошко с камерой?",
    };

    public string Below => Look is not null
        ? isFailed ? "Этот кадр не получился. Сдвиньте ползунок." : Draft.OnlyBanners ? "Добавьте её и отметьте на ней баннеры." : "Добавьте её и ответьте, есть ли на ней окошко."
        : Now switch
        {
            _ when Stage == CameraStage.Finish => List.Last is not { } last ? $"Если не сохранять, {(Alike.Count > 1 ? "на этих сценах" : "на этой сцене")} ничего не размоется."
                : $"Раньше {(List.Waits ? "здесь было" : "вы ответили")}: {(BannerList.On(last).Count() is > 0 and var n ? $"размывать {Count(n)}" : "без размытия")}. "
                    + (List.Places.Count(b => last.All(l => l.Place != b.Place)) is > 0 and var added ? $"Если вернуть, пропадёт то, что вы обвели или сдвинули: {Count(added)}." : "Можно вернуть, как было.") + Less,
            _ when Stage == CameraStage.Banners => WhereBlurred(),
            _ when same is not null => "Другой размер в том же углу — это другое окошко.",
            _ when isMoving => "«Только здесь» — на остальных сценах рамка останется прежней.",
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
    public bool IsWaiting => adding is not null || (Look is not null && found is null && !isFailed);

    /// <summary>What is drawn on the picture.</summary>
    public IReadOnlyList<CameraBox> Boxes => Look is not null || Stage == CameraStage.Sum ? []
        : IsOfBanners ? [.. List.Places.Select((b, i) => new CameraBox(b.Place, i == banner && Side != Sides.None ? Tag : $"Баннер {i + 1}{(b.IsOn ? "" : ", выключен")}", true, b.IsOn, i == banner))]
        : Now.Place is { } place ? [new(place, Tag, false, true, true)] : [];

    /// <summary>The frame that is moved.</summary>
    private Rect? Held => !IsOfBanners ? Now.Place : banner < List.Places.Count ? List.Places[banner].Place : null;
    private (int Width, int Height) Least => IsOfBanners ? Places.LeastBanner : Places.LeastCamera;

    /// <summary>What is written on the frame.</summary>
    public string Tag => Side switch
    {
        Sides.Left => "Левая сторона",
        Sides.Right => "Правая сторона",
        Sides.Top => "Верхняя сторона",
        Sides.Bottom => "Нижняя сторона",
        _ => Name,
    };

    /// <summary>What is being marked; also the place of the donations (CHN-5).</summary>
    public string Name { get; init; } = "Камера";

    public string Answered => Stage == CameraStage.Camera ? $"Отвечено: {Scenes.Count(s => s.Answer is not null)} из {Scenes.Count}" : "";

    /// <summary>CAM-7: the arrows and Delete have what to move.</summary>
    public bool HasFrame => Look is null && Stage != CameraStage.Sum && Held is not null;
    public bool CanRemove => HasFrame && !IsOfBanners;
    public bool CanReturnMine => Look is null && Mine is not null;
    public bool CanReturnFormer => Look is null && Stage == CameraStage.Camera && Now.Former is not null && Now.Place != Now.Former;
    public bool CanAddBanner => Look is null && IsOfBanners;
    public Same<BannerRow> Banners => new(CanAddBanner ? List.Places.Select((b, i) => new BannerRow(i, $"Баннер {i + 1}", b.IsOn)) : []);

    public Same<CameraChoice> Buttons => new(Look is not null
        ? [new(CameraButton.AddScene, "Добавить эту сцену", true), new(CameraButton.Back, "Вернуться к сценам")]
        : Stage == CameraStage.Sum
        ? [new(CameraButton.Banners, Draft.Lists.Values.Any(l => l.Places.Count > 0) ? "Изменить баннеры" : "Отметить баннеры")]
        : Stage == CameraStage.Finish
        ? [new(CameraButton.BlurSo, On > 0 ? $"Размывать так: {Count(On)}" : "Оставить без размытия"), new(CameraButton.BlurAsBefore, List.Last is null ? "Не сохранять эти места" : "Вернуть как было")]
        : Stage == CameraStage.Banners
        ? [new(CameraButton.BlurRight, On > 0 ? "Верно, размывать" : List.Places.Count > 0 ? "Не размывать, дальше" : "Баннеров нет, дальше", true), new(CameraButton.EndBanners, "Закончить с баннерами")]
        : same is { } asked
        ? [new(CameraButton.Same, SceneOf(asked.Window) is { } n ? $"То же, взять рамку сцены {n}" : "То же, взять прежнюю рамку"), new(CameraButton.Other, "Другое, оставить новую рамку")]
        : isMoving
        ? [new(CameraButton.Everywhere, "Да, везде"), new(CameraButton.OnlyHere, "Только здесь")]
        : [.. Now.Place is not null
            ? new CameraChoice[] { new(CameraButton.Right, "Верно", true), new(CameraButton.Fix, "Поправить"), NoWindow, Face }
            : [NoWindow, Face, new(CameraButton.AddFrame, "Добавить рамку")],
            .. IsComplete ? new[] { new CameraChoice(CameraButton.Sum, "К итогу") } : []]);

    private int On => BannerList.On(List.Places).Count();

    private static CameraChoice NoWindow => new(CameraButton.NoWindow, "Здесь окошка нет");
    private static CameraChoice Face => new(CameraButton.Face, "Лицо и так на весь кадр");

    public Same<CameraThumb> Thumbs => new(Scenes.Select(s => IsOfBanners && Draft.List(s) is var list
        ? new CameraThumb(s.At, $"Сцена {Number(s)}", Draft.IsAnswered(s) ? list.Blurred.Count() is > 0 and var n ? $"размыто {Count(n)}" : "баннеров нет" : list.Places.Count > 0 ? "проверьте" : "ответьте",
            Draft.IsAnswered(s) ? Mark.Done : Mark.NeedsYou, Look is null && s.At == Now.At)
        : new CameraThumb(s.At, $"Сцена {Number(s)}", s switch
        {
            { Answer: CameraAnswer.Right } => "верно",
            { Answer: CameraAnswer.NoWindow } => "окошка нет",
            { Answer: CameraAnswer.Face } => "лицо на весь кадр",
            { Place: not null } => "проверьте",
            _ => "ответьте",
        }, s.Answer switch { null => Mark.NeedsYou, CameraAnswer.NoWindow => Mark.Nothing, _ => Mark.Done }, Look is null && s.At == Now.At)));

    /// <summary>LAY-3: what of the picture goes where in the clip of 1080×1920, over a blurred copy of it; empty: not known yet. The crops are in the middle, the program looks for a better place.</summary>
    public IReadOnlyList<(Rect From, Rect To)> ClipOf(CameraScene scene) => scene switch
    {
        { Answer: CameraAnswer.Face } when Draft.Camera.Kind == CameraKind.None => Whole,
        { Answer: CameraAnswer.Face } => [(Middle(new(0, 0, 1920, 1080), 1080, 1920), new(0, 0, 1080, 1920))],
        { Answer: CameraAnswer.NoWindow } => Whole,
        { Place: { } place } => [(Middle(place, 1080, 768), new(0, 0, 1080, 768)), (Middle(new(0, 0, 1920, 1080), 1080, 1152), new(0, 768, 1080, 1152))],
        _ => [],
    };

    private static readonly IReadOnlyList<(Rect From, Rect To)> Whole = [(new(0, 0, 1920, 1080), new(0, 656, 1080, 608))];

    /// <summary>The scenes whose clips are shown now, with what is blurred there.</summary>
    public IReadOnlyList<(CameraScene Scene, Same<Rect> Blurred)> Examples => Look is not null ? []
        : [.. (Stage == CameraStage.Sum ? Scenes : [Now]).Select(s => (s, new Same<Rect>(IsOfBanners ? BannerList.On(List.Places) : Draft.List(s).Blurred)))];

    /// <summary>CAM-11.</summary>
    public Same<CameraCard> Cards => new(Scenes.Select(s => new CameraCard(s.At, $"Сцена {Number(s)}",
        s.Answer switch { CameraAnswer.Right => "Окошко с камерой", CameraAnswer.Face when Draft.Camera.Kind != CameraKind.None => "Лицо на весь кадр", _ => "Окошка нет, экран целиком" },
        Draft.List(s).Blurred.Count() is > 0 and var n ? $"Баннеры: размыто {Count(n)}" : Draft.IsAnswered(s) ? "Баннеров нет" : "Баннеры не отмечены")));

    /// <summary>CAM-11: the question "Как на этом канале?"; null: there is a window.</summary>
    public CameraKind? Kind => Draft.OnlyBanners || Draft.Camera.Kind == CameraKind.Places ? null : Draft.Camera.Kind;

    public void SetKind(CameraKind kind) => Draft = Draft with { Kind = kind };

    /// <summary>CAM-10, CAM-11: what the person should know before "Сохранить".</summary>
    public Same<CameraNote> Notes
    {
        get
        {
            List<CameraNote> notes = [];
            var gone = Scenes.Where(s => s.Gone is not null).ToList();
            var open = Scenes.Where(s => !Draft.IsAnswered(s) && !Draft.List(s).Blurred.Any()).ToList();
            var others = Scenes.Where(s => !Draft.IsAnswered(s) && Draft.List(s).Blurred.Any()).ToList();
            foreach (var place in Marks.Where(IsOff))
                notes.Add(new(Off, $"{Numbers("Сцена", "Сцены", [.. Of(place)])}: нажмите «Изменить». {OffText}", true));
            if (gone.Count > 0)
                notes.Add(new("Проверьте баннеры", $"{Numbers("Сцена", "Сцены", gone)}: раньше здесь размывались баннеры, теперь прежние места не действуют, потому что вы изменили ответ о камере.", true));
            if (Draft.Blurred is null && open.Count == Scenes.Count)
                notes.Add(new("Баннеры не отмечены", "Реклама на экране стримера будет видна в клипах. Отмечать не обязательно. В готовых клипах баннеры потом не размыть.", false));
            else if (open.Count > 0)
                notes.Add(new("Размытие будет не везде", $"{Numbers("Сцена", "Сцены", open)}: баннеры не отмечены. Если там есть реклама, она будет видна в клипах.", true));
            if (others.Count > 0)
                notes.Add(new("Баннеры проверены не на всех сценах", $"{Numbers("Сцена", "Сцены", others)}: вы не проверили, все ли баннеры закрыты. Размоются только включённые места, остальная реклама будет видна в клипах.", true));
            foreach (var window in Draft.OnlyBanners ? [] : Draft.Windows.Where(w => w.IsFormer && !Draft.Of(w).Any()))
                notes.Add(new("Окошко с прежней записи здесь не встретилось", $"Оно {Corner(window.Place)}. Оно сохранится вместе с баннерами. Оформление сменилось — уберите его. Окошко на кадрах есть — значит, его рамка стояла неточно: обведите окошко заново.", false, window.Number));
            if (!Draft.OnlyBanners && Draft.Lists.Any(l => l.Value is { Waits: true, Last.Count: > 0 } && l.Key[0] != 'w' && Scenes.All(s => Draft.Key(s) != l.Key)))
                notes.Add(new("Баннеры с прежней записи останутся", "Одного вида сцен на этих кадрах нет. Места на нём останутся, как были.", false));
            return new(notes);

            static string Corner(Rect place) => (place.Y + place.Height / 2 < Picture.Height / 2 ? "сверху " : "снизу ") + (place.X + place.Width / 2 < Picture.Width / 2 ? "слева" : "справа");
        }
    }

    /// <summary>CAM-11: a former window that is not there any more.</summary>
    public void RemoveWindow(int number) => Draft = Draft with { Windows = [.. Draft.Windows.Where(w => w.Number != number)] };

    /// <summary>"Сохранить".</summary>
    /// <returns>True: the draft may be saved; otherwise there is still something to answer, and it is opened.</returns>
    public bool Save()
    {
        if (IsHeld || Stage != CameraStage.Sum || !IsComplete)
            return false;
        if (Scenes.Any(s => Draft.List(s).IsEdited))
            Finish();
        else if (Scenes.FirstOrDefault(s => Draft.List(s).Waits) is { } scene) // CHN-4
            Open(scene.At, CameraStage.Banners);
        else
            return true;
        return false;
    }

    /// <summary>A picture under the frame or "Изменить" in the sum.</summary>
    public void Open(double at) => Open(at, Draft.OnlyBanners || IsOfBanners ? CameraStage.Banners : CameraStage.Camera);

    private void Open(double at, CameraStage stage)
    {
        (Now, Stage) = (Scenes.Single(s => s.At == at), stage);
        (Look, Mine, Missing, Side, pull) = (null, null, Sides.None, Sides.None, null);
        (adding, same, isMoving, banner) = (null, null, false, 0);
        since = clock.GetTimestamp();
    }

    private void ToBanners() => Open((Scenes.FirstOrDefault(s => Draft.List(s).Waits) ?? Scenes.FirstOrDefault(s => !Draft.IsAnswered(s)) ?? Scenes[0]).At, CameraStage.Banners);

    /// <summary>CAM-10: the next scene whose places were changed and not answered; none — the sum.</summary>
    private void Finish()
    {
        var edited = Scenes.Where(s => Draft.List(s).IsEdited).ToList();
        var scene = edited.Find(s => s.Changed == Draft.Key(s)) ?? edited.FirstOrDefault(); // a draft of a former version does not know where
        Open((scene ?? Now).At, scene is null ? CameraStage.Sum : CameraStage.Finish);
    }

    /// <summary>CAM-9: the places are confirmed for the whole list, but only this scene is answered. The others are asked again if they were changed or have lost a place.</summary>
    private void AnswerBanners()
    {
        var (key, isLess) = (Draft.Key(Now)!, List.IsLess);
        SetList(new(List.Places, List.Places), s => s with // of every kind: the answer about the camera may come back
        {
            Gone = Draft.Key(s) == key ? null : s.Gone,
            Changed = s.Changed == key ? null : s.Changed,
            Seen = s.At == Now.At || (Stage == CameraStage.Finish && s.Changed == key && Draft.Key(s) == key) ? key
                : s.Seen == key && (isLess || s.Changed == key) ? null : s.Seen,
        });
    }

    private void SetList(BannerList list, Func<CameraScene, CameraScene> change)
    {
        Draft = Draft.With(Draft.Key(Now)!, list) with { Scenes = [.. Draft.Scenes.Select(change)] };
        Now = Draft.Scenes.Single(s => s.At == Now.At);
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
                Confirm();
                break;
            case CameraButton.Everywhere:
                Confirm(isEverywhere: true);
                break;
            case CameraButton.OnlyHere:
                Confirm(isOnlyHere: true);
                break;
            case CameraButton.Same when same is { } asked:
                Join(WindowOf(asked.Window));
                break;
            case CameraButton.Other when same is { } asked:
                Confirm(asked.OnlyHere, isOther: true);
                break;
            case CameraButton.Sum:
                Open(Now.At, CameraStage.Sum);
                break;
            case CameraButton.Find:
                Open(Now.At);
                LookAt(Math.Floor(Now.At));
                break;
            case CameraButton.Banners:
                ToBanners();
                break;
            case CameraButton.BlurRight:
                AnswerBanners();
                if (Scenes.SkipWhile(s => s.At != Now.At).Concat(Scenes).FirstOrDefault(s => !Draft.IsAnswered(s)) is { } next)
                    Open(next.At, CameraStage.Banners);
                else
                    Open(Now.At, CameraStage.Sum);
                break;
            case CameraButton.EndBanners:
                Finish();
                break;
            case CameraButton.BlurSo:
                var lost = List.IsLess ? Confirmed.FirstOrDefault() : null;
                AnswerBanners();
                if (lost is not null)
                    Open(lost.At, CameraStage.Banners);
                else
                    Finish();
                break;
            case CameraButton.BlurAsBefore:
                SetBanners(List.Last ?? []);
                Finish();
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
            case CameraButton.AddScene when Look is { } at && Scenes.FirstOrDefault(s => Math.Abs(s.At - at) < SameScene) is { } there:
                Open(there.At);
                return "Такая сцена уже есть среди кадров";
            case CameraButton.AddScene when Look is { } at && found is not null:
                pictures[at] = found;
                Draft = Draft with { Scenes = [.. Draft.Scenes.Where(s => s.At != at), new(at)] };
                if (Draft.OnlyBanners)
                    adding = at;
                else
                    Open(at, CameraStage.Camera);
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
        (Look, found, isFailed, adding) = (at, null, false, null);
    }

    /// <param name="picture">Null: ffmpeg could not.</param>
    public void Found(double at, Picture? picture)
    {
        if (Look == at)
            (found, isFailed) = (picture, picture is null);
    }

    /// <summary>CHN-4: the frame the program has to look at now, one at a time; null: none.</summary>
    public KindQuestion? Asks
    {
        get
        {
            if (Draft.OnlyBanners)
                return adding is { } at ? new(at, Draft.Camera, []) : null;
            var former = Draft.Windows.Where(w => w.IsFormer).ToList();
            return former.Count > 0 && Scenes.FirstOrDefault(s => s is { Answer: null, Former: null } && !told.Contains(s.At)) is { } scene
                ? new(scene.At, new(CameraKind.Places, [.. former.Select(w => w.Place)]), [.. former.Select(w => w.Number)]) : null;
        }
    }

    /// <summary>The answer of the program; whatever it is and whenever it comes, the last word is of the user.</summary>
    /// <param name="kind">Null: not known.</param>
    public void Told(KindQuestion question, string? kind)
    {
        told.Add(question.At);
        if (Draft.OnlyBanners)
        {
            if (kind is not null)
                Draft = Draft with { Scenes = [.. Draft.Scenes.Select(s => s.At == question.At ? Draft.Told(s, kind) : s)] };
            if (adding != question.At)
                return; // the user has gone to another scene and stays there; the new one is among the pictures
            (adding, isFailed) = (null, kind is null);
            if (kind is not null)
                Open(question.At, CameraStage.Banners);
        }
        else if (kind is not null && CameraDraft.IndexOf(kind) is { } index && index < question.Windows.Count && Draft.Windows.FirstOrDefault(w => w.Number == question.Windows[index]) is { } window)
            SetFormer(question.At, window);
    }

    /// <summary>CHN-4: the former frame is seen on this scene. It may come late: what the user has done by then stays.</summary>
    private void SetFormer(double at, CameraWindow former)
    {
        var scene = Draft.Scenes.Single(s => s.At == at);
        var isFree = scene is { Place: null, Answer: null } && !(scene.At == Now.At && pull is not null);
        Change(scene with { Former = former.Place, Place = isFree ? former.Place : scene.Place, Window = isFree ? former.Number : scene.Window });
        if (isFree && scene.At == Now.At)
            since = clock.GetTimestamp();
    }

    /// <summary>CAM-14: the words of the warning.</summary>
    public const string Off = "Рамка не совпадает с краями окошка",
        OffText = "Растяните или сожмите рамку точно до краёв окошка, иначе стример может пропасть из клипов. Уже стоит точно? Оставьте как есть.";

    /// <summary>CAM-14: the frame that stands here is not where the layout would look for the window.</summary>
    public bool IsNowOff => Stage == CameraStage.Camera && Marks.Any(IsOff);

    /// <summary>CAM-14: what the program has to look at now, one place at a time; null: nothing. The answers are kept by the place, so a late one cannot be about another frame.</summary>
    public MarkQuestion? Checks => pull is not null ? null : Marks.Select(p => new MarkQuestion(p, [.. Scenes.Select(s => s.At).Where(at => !seen.ContainsKey((p, at)))])).FirstOrDefault(q => q.At.Count > 0);

    /// <param name="answer">For every frame of the question; null: not known, then there is no warning.</param>
    public void Checked(MarkQuestion question, IReadOnlyList<bool>? answer)
    {
        foreach (var (i, at) in question.At.Index())
            seen[(question.Place, at)] = answer?[i];
    }

    /// <summary>The frames that are judged. One as large as the picture has no border to look for (LAY-2).</summary>
    private IEnumerable<Rect> Marks => (Draft.OnlyBanners || Look is not null ? []
        : Stage == CameraStage.Sum ? Scenes.Where(s => s.Answer == CameraAnswer.Right).Select(s => s.Place!).Distinct()
        : Stage == CameraStage.Camera && Now.Place is { } place ? new[] { place } : []).Where(p => p is not { Width: Picture.Width, Height: Picture.Height });

    /// <summary>The scenes with the window in this very place.</summary>
    private IEnumerable<CameraScene> Of(Rect place) => Scenes.Where(s => s.Place == place && (s.Answer == CameraAnswer.Right || s.At == Now.At));

    /// <summary>
    /// The window is known on less than half as many frames as it is marked on. Counted on all the frames that are shown: with the first answer
    /// there is only one, it may be dark, and the same window is often on the others.
    /// </summary>
    private bool IsOff(Rect place)
    {
        var known = Scenes.Select(s => seen.GetValueOrDefault((place, s.At))).ToList();
        return !known.Contains(null) && 2 * known.Count(k => k == true) < Of(place).Count();
    }

    /// <summary>What a press here would take; for the pointer of the mouse.</summary>
    public Sides Under(double x, double y, double reach) => Under(x, y, reach, out _);

    private Sides Under(double x, double y, double reach, out int index)
    {
        var boxes = Boxes;
        for (index = boxes.Count - 1; index >= 0; index--) // the upper one
            if (Places.At(boxes[index].Place, x, y, reach) is not Sides.None and var sides)
                return sides;
        return Sides.None;
    }

    /// <summary>A press on an empty place draws a new frame.</summary>
    public bool CanDraw => Look is null && (IsOfBanners || Now.Place is null);

    /// <summary>The mouse button is down, in points of the picture.</summary>
    /// <param name="reach">How far from the frame it is still taken.</param>
    /// <returns>Null or what to say.</returns>
    public string? Down(double x, double y, double reach)
    {
        Side = Sides.None;
        if (Look is not null)
            return null;
        var sides = Under(x, y, reach, out var index);
        if (sides == Sides.None && !CanDraw)
            return "Рамка уже есть. Потяните её за край или уберите";
        banner = index >= 0 ? index : List.Places.Count;
        pull = (sides, x, y, reach, Held, false);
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
        Put(now.From is { } from ? Places.Pull(from, now.Sides, dx, dy, Least)
            : Places.Between((int)Math.Round(now.X), (int)Math.Round(now.Y), (int)Math.Round(x), (int)Math.Round(y), Least));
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

        if (IsOfBanners)
            return; // CAM-7: only the camera goes to the edge
        var mine = Now.Place!;
        var (place, missing) = Places.Snap(pictures[Now.At], mine, now.From is null ? Sides.All : now.Sides);
        Put(place);
        (Mine, Missing) = (place == mine ? null : mine, missing);
    }

    /// <summary>An arrow; -1, 0 or 1 each way.</summary>
    /// <returns>False: there is nothing to move.</returns>
    public bool Arrow(int dx, int dy, bool shift)
    {
        if (!HasFrame || pull is not null)
            return false;
        var (sides, step) = Side != Sides.None ? (Side, 1) : (shift ? Sides.Right | Sides.Bottom : Sides.All, 4);
        var place = Places.Pull(Held!, sides, dx * step, dy * step, Least);
        if (place != Held)
            Put(place);
        return true;
    }

    public void Remove()
    {
        Put(null);
        (Side, banner, pull) = (Sides.None, 0, null); // the hand may still hold it
    }

    public void RemoveBanner(int index)
    {
        banner = index;
        Remove();
    }

    /// <summary>CAM-9: off or on.</summary>
    public void Switch(int index) => SetBanners([.. List.Places.Select((b, i) => i == index ? b with { IsOn = !b.IsOn } : b)]);

    /// <summary>"Добавить место".</summary>
    public void AddBanner()
    {
        (banner, Side) = (List.Places.Count, Sides.None);
        Put(new(720, 480 + 20 * (banner % 20), 480, 120));
    }

    private void SetBanners(IReadOnlyList<Banner> places)
    {
        var (key, list) = (Draft.Key(Now), List with { Places = places });
        SetList(list, s => list.IsEdited ? s.At == Now.At ? s with { Changed = key } : s : s.Changed == key ? s with { Changed = null } : s);
    }

    public void ReturnMine() => Put(Mine);

    public void ReturnFormer() => Put(Now.Former);

    /// <summary>CAM-4: a frame that has changed is not answered.</summary>
    private void Put(Rect? place)
    {
        (same, isMoving) = (null, false);
        if (IsOfBanners)
        {
            var banners = List.Places.ToList();
            if (place is null)
                banners.RemoveAt(banner);
            else if (banner == banners.Count)
                banners.Add(new(place));
            else
                banners[banner] = banners[banner] with { Place = place };
            SetBanners(banners);
            return;
        }

        Change(Now with { Place = place, Answer = null, Window = place is null ? null : Now.Window });
        (Mine, Missing) = (null, Sides.None);
    }

    /// <summary>CAM-10: "Верно" and the answers to its questions.</summary>
    private void Confirm(bool isOnlyHere = false, bool isEverywhere = false, bool isOther = false)
    {
        var place = Now.Place!;
        if (Draft.Windows.FirstOrDefault(w => w.Number == Now.Window) is { } own && !isOnlyHere)
        {
            if (!isEverywhere && !CameraDraft.AreNear(own.Place, place) && Others.Count > 0)
            {
                (isMoving, since) = (true, clock.GetTimestamp());
                return;
            }

            Draft = Draft.Move(own, place);
            own = own with { Place = place };
            if (Near([.. Draft.Windows.Where(w => w.Number != own.Number)]) is { } other)
                (Draft, own) = (Draft.Merge(own, other), other);
            Join(own);
            return;
        }

        var others = Draft.Windows.Where(w => w.Number != Now.Window).ToList(); // only here: not compared with the window it leaves
        if (!isOther && Near(others) is { } near)
            Join(near);
        else if (!isOther && others.Where(w => CameraDraft.Covers(place, w.Place)).MinBy(w => CameraDraft.Off(w.Place, place)) is { } over)
            (same, isMoving, since) = ((over.Number, isOnlyHere), false, clock.GetTimestamp());
        else
        {
            var window = new CameraWindow(Draft.LastWindow + 1, place);
            Draft = Draft with { LastWindow = window.Number, Windows = [.. Draft.Windows, window] };
            Join(window);
        }

        CameraWindow? Near(IReadOnlyList<CameraWindow> of) => of.Where(w => CameraDraft.AreNear(w.Place, place)).MinBy(w => CameraDraft.Off(w.Place, place));
    }

    /// <summary>The scene has this window, its frame exactly.</summary>
    private void Join(CameraWindow window)
    {
        Draft = Draft with { LastPlace = window.Place };
        Answer(Draft.Scenes.Single(s => s.At == Now.At) with { Answer = CameraAnswer.Right, Window = window.Number, Place = window.Place }); // a merge has changed it
    }

    private CameraWindow WindowOf(int number) => Draft.Windows.Single(w => w.Number == number);

    /// <summary>The number of the first scene where this window is confirmed; null: there is none.</summary>
    private int? SceneOf(int window) => Scenes.FirstOrDefault(s => s.Window == window && s.Answer == CameraAnswer.Right) is { } scene ? Number(scene) : null;

    /// <summary>The other scenes where the window of this one is confirmed.</summary>
    private List<CameraScene> Others => [.. Scenes.Where(s => s.At != Now.At && s.Window == Now.Window && s.Answer == CameraAnswer.Right)];

    /// <summary>And on to the next scene that waits for an answer; none — to the sum.</summary>
    private void Answer(CameraScene scene)
    {
        Change(scene);
        var next = Scenes.SkipWhile(s => s.At != scene.At).Concat(Scenes).FirstOrDefault(s => s.Answer is null);
        Open((next ?? scene).At, next is null ? CameraStage.Sum : CameraStage.Camera);
    }

    private void Change(CameraScene scene)
    {
        // CAM-11: the banners that were blurred here are not any more, unless the answer comes back.
        var before = Draft.Scenes.Single(s => s.At == scene.At);
        var gone = before.Gone ?? (Draft.List(before).Blurred.Any() ? Draft.Key(before) : null);
        scene = scene with { Gone = gone == Draft.Key(scene) ? null : gone };
        Draft = Draft with { Scenes = [.. Draft.Scenes.Select(s => s.At == scene.At ? scene : s)] };
        if (scene.At == Now.At)
            Now = scene;
    }

    /// <summary>The shown scenes with the list of this one, and this one.</summary>
    private List<CameraScene> Alike => [.. Scenes.Where(s => Draft.Key(s) == Draft.Key(Now))];

    /// <summary>CAM-9: the other shown scenes where the list was confirmed.</summary>
    private List<CameraScene> Confirmed => [.. Alike.Where(s => s.At != Now.At && Draft.IsAnswered(s))];

    /// <summary>CAM-9: some place was confirmed not only here: on another scene, by another recording or in a draft that does not know where.</summary>
    private bool IsElsewhere => BannerList.On(List.Last ?? []).Any() && (Now.Seen != Draft.Key(Now) || Confirmed.Count > 0);

    private string Less => !List.IsLess || !IsElsewhere ? "" : Confirmed is { Count: > 0 } there
        ? $" Вы изменили место, подтверждённое {Numbers("на сцене", "на сценах", there)}. {(there.Count == 1 ? "Она откроется" : "Они откроются")} ещё раз."
        : " Вы изменили место, подтверждённое на других сценах.";

    /// <summary>CAM-9: what to do here and where else these places are at work.</summary>
    private string WhereBlurred()
    {
        var alike = Alike;
        return (List.Waits ? "Эти места отмечены раньше. " : "")
            + (List.Places.Count == 0 ? "Видите баннер — обведите его мышью."
                : On == 0 ? "Видите баннер — включите его место или обведите мышью."
                : IsElsewhere && Less == "" ? "Баннер не закрыт? Отмеченное оставьте как есть, обведите ещё одно место."
                : "Проверьте, что все баннеры закрыты целиком.")
            + (Less != "" ? Less
                : List.Places.Count > 0 ? " Вплотную к отмеченному — кнопкой «Добавить место»." : "")
            + (List.Places.Count == 0 ? " Места действуют на всех сценах" : On == 0 ? " Все места выключены, размытия не будет ни на одной сцене" : " Включённые места размываются на всех сценах")
            + (Now.Answer switch
            {
                CameraAnswer.Right => $", где окошко стоит здесь же{(alike.Count > 1 ? $": {Numbers(alike)}" : "")}.",
                CameraAnswer.Face when Draft.Camera.Kind != CameraKind.None => ", где лицо на весь кадр.",
                _ => " без окошка.",
            })
            + (Now.IsGuessed ? " Если здесь это не так, возьмите другой кадр этой сцены." : "");
    }

    private static string Count(int n) => Russian.Count(n, "место", "места", "мест");

    private string Numbers(string one, string many, IReadOnlyList<CameraScene> scenes) => $"{(scenes.Count == 1 ? one : many)} {Numbers(scenes)}";

    private string Numbers(IReadOnlyList<CameraScene> scenes) =>
        scenes.Count == 1 ? $"{Number(scenes[0])}" : $"{string.Join(", ", scenes.SkipLast(1).Select(Number))} и {Number(scenes[^1])}";

    private int Number(CameraScene scene) => Scenes.TakeWhile(s => s.At != scene.At).Count() + 1;

    private string Edges()
    {
        List<string> words = Mine is null ? [] : [IsNowOff ? "Рамка подтянута к линии рядом." : "Рамка подтянута к краю окошка."]; // CAM-14: of one length, they change late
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
