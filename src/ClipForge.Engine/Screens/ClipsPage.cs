using System.Globalization;
using ClipForge.Engine.Checks;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>INB-1: the four lists.</summary>
public enum ClipList { Waiting, NotReady, Accepted, Declined }

/// <summary>What is done with a clip. Compare: CLIP-3, before it is shown. Check: UPD-1, with every clip of its recording made before the update.
/// Publish: «Опубликовать» at an accepted clip. Withdraw: out of the queue. CameOut, DidNot: ONCE-5, the answer of the user; <see cref="PublishDesk.ResolveAsync"/> does it.</summary>
public enum ClipDeed { Accept, Decline, Undo, Return, Compare, Check, Publish, Withdraw, CameOut, DidNot }

/// <summary>What came of it. FileChanged: CLIP-3, the clip is in Checking now. Changed: it is not what was on the screen any more. PublicationChanged: where it goes, or whether it does, is not (TEXT-3, ACC-2, ONCE-7). HasGone: QUE-5.</summary>
public enum ClipOutcome { Done, FileChanged, Changed, PublicationChanged, HasGone, FileBusy, NotSaved }

/// <param name="Shown">The clip as it was on the screen.</param>
/// <param name="Release">The one the user answers about.</param>
public sealed record ClipOrder(ClipDeed Deed, StoredClip Shown, IReadOnlyList<ClipMark> Marks, Guid? Release = null);

/// <summary>INB-2: is there something to see. Nothing may be accepted unseen.</summary>
public enum Film { Opening, Seen, Failed }

/// <param name="From">Seconds; null: the time is not known.</param>
public abstract record TimedLine(double? From)
{
    /// <summary>INB-2: two seconds before the place.</summary>
    public double? Start => From is { } from ? Math.Max(0, from - 2) : null;
    public string Show => Start is { } start ? $"Показать с {ClipWords.Time(start)}" : "";
}

public sealed record ReasonLine(string Text, double? From, bool IsDoubt) : TimedLine(From)
{
    public override string ToString() => Text;
}

/// <param name="Link">The words of the link; empty: none.</param>
/// <param name="After">What is said after the link.</param>
public sealed record NoteLine(Mark Mark, string Text, string Link = "", string After = "", double? From = null) : TimedLine(From)
{
    public override string ToString() => Text + Link + After;
}

/// <summary>A row of a list.</summary>
/// <param name="Note">Under the state; empty: nothing. Of an accepted clip: what becomes of it in TikTok.</param>
public sealed record ClipLine(Guid Id, string Recording, string Title, string Below, Mark Mark, string State, string Note, string? ClipFile,
    bool CanWatch, bool CanShowInFolder, bool CanDecline, bool CanReturn, bool CanRetry, bool CanOpenRecording)
{
    public override string ToString() => $"{Title}. {State}";
}

/// <param name="Lead">Above the rows; empty: nothing.</param>
/// <param name="Check">UPD-1: the words of the button next to it; empty: none.</param>
public sealed record ClipGroup(string Heading, string Lead, Same<ClipLine> Rows, string Check = "")
{
    public override string ToString() => $"{Heading}. {Lead}".Trim('.', ' ') is { Length: > 0 } words ? words : "Клипы";
}

/// <summary>INB-2: one clip, large.</summary>
/// <param name="Count">Empty: it was opened from a list.</param>
/// <param name="ClipFile">Null: there is nothing to show, <paramref name="Nothing"/> says why.</param>
/// <param name="Accept">INB-4: the words of the separate button; empty: there is none.</param>
public sealed record BigClip(Guid Id, string Recording, string Title, string Below, string Why, string Score, double Length, string Count, bool HasOthers,
    Mark Mark, string State, string Heading, bool IsDoubt, Same<ReasonLine> Reasons, Same<NoteLine> Notes, string? ClipFile, string Nothing, string Accept,
    bool HasArrow, bool CanDecline, bool CanMark, bool CanReturn, bool CanShowInFolder, string? Sha256)
{
    public ClipPublication? Publication { get; init; }

    /// <summary>INB-4: the words of the button of the foot.</summary>
    public string Yes => Publication?.Accept ?? ClipPublication.JustAccept;

    /// <summary>INB-4: the buttons of the clip, its state, its text and account; another one begins the 0.9 s anew.</summary>
    internal string Key => $"{Id} {State} {HasArrow} {Accept} {CanDecline} {CanReturn} {CanMark} {Sha256} {Publication}";

    /// <summary>CLIP-3: false: what is played is not what would be accepted. The first hash of an old clip does not count.</summary>
    public bool IsSameFile(BigClip? former) => Id == former?.Id && ClipFile == former.ClipFile && (former.Sha256 ?? Sha256) == Sha256;
    internal string ReasonKey => $"{Id} {State} {Heading} {string.Join('\n', Reasons.Select(r => r.Text))}";
}

/// <param name="Button">Empty: none; otherwise opens «Не готовы».</param>
public sealed record EmptyClips(string Heading, string Text, string Button = "");

/// <param name="Text">What was decided, or empty.</param>
/// <param name="Camera">INB-7: the words of the link; empty: none.</param>
/// <param name="NoCamera">INB-7: said instead of the link.</param>
public sealed record ClipsFoot(string Text, string Said, string Camera = "", string NoCamera = "");

/// <summary>What is on the screen: a clip, a list or the words that there is nothing.</summary>
public sealed record ClipsView(ClipList List, int Waiting, int NotReady, BigClip? Clip, Same<ClipGroup> Groups, EmptyClips? Empty, ClipsFoot Foot);

/// <summary>INB-2, INB-5: what outlives the screen until the exit.</summary>
public sealed class ClipsMemory
{
    /// <summary>The one in «Ждут вас».</summary>
    public Guid? Current { get; set; }

    /// <summary>Where the last clip stopped, seconds.</summary>
    public (Guid Clip, double At)? Place { get; set; }
    public double? Speed { get; set; }

    /// <summary>INB-6: put, but not decided yet.</summary>
    internal Dictionary<Guid, IReadOnlyList<ClipMark>> Marks { get; } = [];
}

/// <summary>The screen «Клипы» (INB-1…INB-8): what it shows and when a press counts. New every time it is opened.</summary>
/// <param name="list">Null: «Ждут вас», or «Не готовы» when nobody waits.</param>
/// <param name="opened">A clip opened from that list.</param>
public sealed class ClipsPage(TimeProvider clock, ClipsMemory memory, ClipList? list = null, Guid? opened = null)
{
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(0.9), Reading = TimeSpan.FromSeconds(2);

    /// <summary>INB-5: as on the page of ratings, stage01/common/swipe.py.</summary>
    public static IReadOnlyList<double> Speeds { get; } = [1, 1.25, 1.5, 1.75, 2, 2.5, 3];

    private sealed record Decided(Guid Clip, ClipState To, bool IsFraming, ClipList List, Guid? Opened);
    private sealed record Entry(RecordingItem Recording, ClipItem Clip, StoredClip Stored)
    {
        public bool HasFile => Clip.ClipFile is not null && Stored.Verdict is not { HasNoFile: true };
        public string Title => Clip.Caption == "" ? "Без подписи" : Clip.Caption;
    }

    private Guid? opened = opened;
    private ClipList? list = list;
    private List<Guid> order = [];
    private ScreenState state = null!;
    private BigClip? clip;
    private string key = "", reasonKey = "", said = "";
    private long held = clock.GetTimestamp();
    private long? seenFrom;
    private bool sawTop, isRead, isHinted, isBusy;
    private ClipState? watched; // of the opened clip
    private Decided? last;

    public Film Film { get; set; }

    /// <summary>INB-4: 0.9 s after everything that changes the clip or its buttons.</summary>
    public bool CanDecide => !isBusy && clock.GetElapsedTime(held) >= Hold;
    public bool CanAccept => CanDecide && Film == Film.Seen && clip is { HasArrow: true };
    public bool CanAcceptAnyway => CanDecide && Film == Film.Seen && isRead && clip is { Accept: not "" };
    public bool CanUndo => last is not null && !isBusy;
    public string Hint => !isHinted || clip is null ? "" : clip.Nothing.Contains("повреждён") ? "Принять нечего: файл повреждён."
        : clip.ClipFile is null ? "Принять нечего: файла нет." : "Стрелка вправо этот клип не принимает. Принять можно кнопкой ниже.";

    public static string OfSpeed(double speed) => string.Create(CultureInfo.InvariantCulture, $"×{speed:0.##}").Replace('.', ',');

    public static string Of(ClipList list) => list switch
    {
        ClipList.Waiting => "Ждут вас",
        ClipList.NotReady => "Не готовы",
        ClipList.Accepted => "Принятые",
        ClipList.Declined => "Отклонённые",
        _ => throw new ArgumentOutOfRangeException(nameof(list)),
    };

    public static string Of(ClipMark mark) => mark switch
    {
        ClipMark.Boring => "Неинтересно",
        ClipMark.Start => "Начало",
        ClipMark.End => "Конец обрезан",
        ClipMark.Unclear => "Непонятно",
        ClipMark.Framing => "Кадр",
        ClipMark.Subtitles => "Субтитры",
        ClipMark.Dangerous => "Опасное",
        ClipMark.Music => "Музыка",
        _ => throw new ArgumentOutOfRangeException(nameof(mark)),
    };

    /// <summary>INB-1: how many wait, for the menu.</summary>
    public static int CountWaiting(ScreenState state) => All(state).Count(e => ListOf(e) == ClipList.Waiting);

    /// <summary>INB-1, INB-3: null: in none of them. Every undecided clip that holds the video is in exactly one.</summary>
    private static ClipList? ListOf(Entry entry) => entry.Stored switch
    {
        { FileDeleted: true } => null,
        { HasEdit: true } => ClipList.NotReady,
        { State: ClipState.Waiting or ClipState.Doubt or ClipState.Refused } => ClipList.Waiting,
        { State: ClipState.Accepted } => ClipList.Accepted,
        { State: ClipState.Declined } => ClipList.Declined,
        { State: ClipState.Making } when StepOf(entry) is { State: StepState.Cancelled } => null,
        _ => ClipList.NotReady,
    };

    /// <summary>INB-3: the newest recording first, inside it the sure ones first, then by the score.</summary>
    private static IEnumerable<Entry> All(ScreenState state) => state.Recordings.Items.OrderByDescending(i => i.StartedAt ?? i.AddedAt)
        .SelectMany(item => item.Clips.Where(c => c.Stored is not null).Select(c => new Entry(item, c, c.Stored!)).OrderBy(e => e.Stored.State).ThenByDescending(e => e.Clip.Score));

    /// <summary>The step the clip stands at: its own one until it is made, then one of the check.</summary>
    private static StepRow? StepOf(Entry entry) => entry.Recording.Row.Steps.FirstOrDefault(s =>
        s.State != StepState.Done && (entry.Stored.State == ClipState.Making ? s.Clip == entry.Clip.Id : s.Clip is null && s.Name > StepName.Render));

    public ClipsView Look(ScreenState now)
    {
        state = now;
        var all = All(now).ToList();
        var waiting = all.FindAll(e => ListOf(e) == ClipList.Waiting);
        var notReady = all.FindAll(e => ListOf(e) == ClipList.NotReady);
        var shown = list ??= waiting.Count == 0 && notReady.Count > 0 ? ClipList.NotReady : ClipList.Waiting;

        var big = all.Find(e => e.Clip.Id == opened && ListOf(e) is not null);
        if (big is null)
            opened = null;
        else if (watched is ClipState.Checking && big.Stored is { State: not ClipState.Checking, HasEdit: false })
            said = "Проверка закончилась.";
        watched = big?.Stored.State;
        if (big is null && shown == ClipList.Waiting)
        {
            big = waiting.Find(e => e.Clip.Id == memory.Current)
                ?? order.SkipWhile(id => id != memory.Current).Select(id => waiting.Find(e => e.Clip.Id == id)).FirstOrDefault(e => e is not null)
                ?? waiting.FirstOrDefault();
            memory.Current = big?.Clip.Id;
        }

        order = waiting.ConvertAll(e => e.Clip.Id);
        var former = clip;
        clip = big is null ? null : Big(big);
        var rows = clip is not null ? new([]) : shown switch
        {
            ClipList.NotReady => NotReady(notReady),
            ClipList.Waiting => new([]),
            _ => new Same<ClipGroup>(all.Where(e => ListOf(e) == shown).Select(Line).ToList() is { Count: > 0 } lines ? [new("", "", new(lines))] : []),
        };
        if (clip?.IsSameFile(former) != true)
            Film = Film.Opening;
        if (clip?.ReasonKey is var reasons && reasons != reasonKey)
            (reasonKey, seenFrom, sawTop, isRead, isHinted) = (reasons ?? "", null, false, false, false);
        if ((clip?.Key ?? string.Join('\n', rows.SelectMany(g => g.Rows).Select(r => $"{r.Id} {r.State} {r.CanRetry} {r.CanReturn}"))) is var what && what != key)
            (key, held) = (what, clock.GetTimestamp());
        return new(shown, waiting.Count, notReady.Count, clip,
            rows, clip is null && rows.Count == 0 ? Empty(shown, notReady.Count) : null, Foot());

        BigClip Big(Entry entry)
        {
            var (recording, item, stored) = entry;
            var isMine = ListOf(entry) == ClipList.Waiting;
            var hasFile = entry.HasFile;
            var (mark, words, _) = StateOf(entry);
            var findings = stored.HasEdit || stored.State is ClipState.Checking or ClipState.Unchecked ? [] : stored.Verdict?.Reasons ?? [];
            var isDoubt = findings.All(f => f.Kind == FindingKind.Doubt);
            List<NoteLine> notes = [];
            if (hasFile && (isMine || stored.State is ClipState.Accepted or ClipState.Declined) && stored.Verdict is { } verdict)
            {
                notes = [.. verdict.Notes.Select(f => Note(f, recording) with { From = f.From })];
                if (stored.State == ClipState.Waiting)
                    if (verdict.Notes.Any(n => n.Part == CheckPart.Speech || n.Category is FindingCategory.DonationsNotChecked or FindingCategory.MusicNotChecked))
                        notes.Add(new(Mark.Done, "Остальные проверки пройдены"));
                    else
                        notes.Insert(0, new(Mark.Done, "Проверки пройдены"));
            }

            var publication = ClipPublication.Of(state, recording, item, isMine, hasFile);
            var accept = publication?.Accept ?? ClipPublication.JustAccept;
            return new(item.Id, recording.Row.Id, entry.Title,
                $"{About(recording)} · с {Russian.Place(item.Start)} · {Math.Round(item.End - item.Start)} с",
                item.Reason.TrimEnd().TrimEnd('.') + ".", $"Балл {Russian.Number(item.Score)}.", item.End - item.Start,
                opened is null ? $"Клип {waiting.IndexOf(entry) + 1} из {waiting.Count}" : "", opened is null && waiting.Count > 1,
                mark, words, findings.Count == 0 ? "" : ClipWords.Of(isDoubt ? ClipState.Doubt : ClipState.Refused), isDoubt,
                new(findings.Select(f => new ReasonLine(Reason(f, isDoubt), hasFile ? f.From : null, f.Kind == FindingKind.Doubt))), new(notes), hasFile ? item.ClipFile : null,
                hasFile ? "" : stored.Verdict?.Reasons.Any(f => f.Category == FindingCategory.FileBroken) == true
                    ? "Файл клипа повреждён, показать нечего." : "Файла клипа нет, показать нечего.",
                !isMine || !hasFile ? "" : stored.State switch { ClipState.Doubt => $"{accept}, несмотря на сомнение", ClipState.Refused => $"{accept}, хотя клип не прошёл проверку", _ => "" },
                isMine && hasFile && stored.State == ClipState.Waiting, CanBeDeclined(entry), isMine, CanReturn(entry), hasFile, stored.Sha256)
            { Publication = publication };
        }
    }

    private string About(RecordingItem recording) => $"{recording.Channel} · " + RecordingPage.Title(state.Recordings, recording.Title, recording.StartedAt, recording.AddedAt)
        + (string.IsNullOrWhiteSpace(recording.Title) || recording.StartedAt is null ? "" : ", " + RecordingPage.Below(state.Recordings, recording.StartedAt, null));

    private NoteLine Note(Finding finding, RecordingItem recording) => (finding.Category, ClipWords.Of(finding)) switch
    {
        (FindingCategory.Music, var words) => new(Mark.Music, words + ". Есть ли на неё права, программа не знает."),
        (FindingCategory.MusicNotChecked, var words) => new(Mark.NoMusic, words + "."),
        // CHN-5: without a video there is nothing to mark the place on.
        (FindingCategory.DonationsNotChecked, var words) when ChannelPage.Newest(state, recording.Channel) is not null =>
            new(Mark.Nothing, words + ". ", "Отметить место", ". Подействует со следующей записи."),
        (FindingCategory.DonationsNotChecked, var words) => new(Mark.Nothing, words + "."),
        (_, var words) => new(Mark.NeedsYou, words + "."),
    };

    /// <param name="isUnderDoubt">The heading has said the word already.</param>
    private static string Reason(Finding finding, bool isUnderDoubt) => ClipWords.Of(finding) is var words && isUnderDoubt && words.StartsWith("Сомнение: ", StringComparison.Ordinal)
        ? char.ToUpperInvariant(words[10]) + words[11..] : words;

    /// <summary>The words of a row; the last: nothing will move the clip but the user.</summary>
    private (Mark Mark, string Words, bool NeedsUser) StateOf(Entry entry)
    {
        var (_, item, stored) = entry;
        var words = ClipWords.Of(stored.State);
        if (stored.HasEdit)
            return (Mark.Works, "Пересобирается", false);
        switch (stored.State)
        {
            case ClipState.Waiting: return (Mark.Waits, words, false);
            case ClipState.Doubt or ClipState.Refused:
                return (stored.State == ClipState.Doubt ? Mark.Doubt : Mark.Error,
                    stored.Verdict?.Reasons is [var first, ..] ? $"{words}. {Reason(first, stored.State == ClipState.Doubt)}" : words, false);
            case ClipState.Accepted: return (Mark.Done, words, false);
            case ClipState.Declined: return (Mark.Declined, words, false);
            case ClipState.Unchecked: return (Mark.Nothing, words, true);
        }

        var step = StepOf(entry);
        var error = item.CheckError ?? (step is { State: StepState.Failed } ? Why(step) : null);
        if (error is not null)
            return (Mark.Broken, stored.State == ClipState.Making ? $"Не собрался: {error}" : ClipWords.Of(stored.State, error: error), true);
        // REC-1: what the step waits for, when it is the user.
        if (step is not null && RecordingWords.Of(state.Recordings, entry.Recording, step, state.Paused).FirstOrDefault(s => s.Mark == Mark.NeedsYou || step.State == StepState.Cancelled) is { } wait)
            return (Mark.NeedsYou, step.State == StepState.Cancelled ? "Вы отменили обработку" : wait.Line, true);
        return (step is { State: StepState.Running } ? Mark.Works : Mark.Waits, ClipWords.Of(stored.State, isGoing: step is { State: StepState.Running }), false);

        static string Why(StepRow step) => Errors.Of(step) is var cause && (cause.Title ?? cause.Why.TrimEnd('.')) is { Length: > 0 } why
            ? char.ToLowerInvariant(why[0]) + why[1..] : "ошибка программы";
    }

    private static bool HasVideo(Entry entry) => entry.Recording is { VideoBytes: not null, Row.VideoDeleted: false };

    /// <summary>CLIP-2.</summary>
    private static bool CanReturn(Entry entry) => entry.Stored is { State: ClipState.Accepted or ClipState.Declined, HasEdit: false } && (entry.Stored.HasRendered || HasVideo(entry)) && !ClipPublication.HasGone(entry.Clip.Release);

    private static bool CanBeDeclined(Entry entry) => entry.Stored is { HasEdit: false } stored
        && (stored.State is not (ClipState.Making or ClipState.Accepted or ClipState.Declined) || stored is { State: ClipState.Making, HasFailed: true });

    private ClipLine Line(Entry entry)
    {
        var (recording, item, stored) = entry;
        var (mark, words, needsUser) = StateOf(entry);
        return new(item.Id, recording.Row.Id, entry.Title, About(recording), mark, words,
            stored.State == ClipState.Declined && !entry.HasFile ? "Файла нет" : ClipPublication.Of(state, recording, item, isMine: false, entry.HasFile)?.Note ?? "", entry.HasFile ? item.ClipFile : null,
            CanWatch: entry.HasFile && stored.State != ClipState.Making, CanShowInFolder: entry.HasFile && stored.State == ClipState.Accepted,
            CanBeDeclined(entry), CanReturn(entry), CanRetry: stored is { State: ClipState.Making, HasFailed: true, HasEdit: false } && HasVideo(entry), // of the check: task 4.9б
            CanOpenRecording: needsUser && mark == Mark.NeedsYou);
    }

    private Same<ClipGroup> NotReady(List<Entry> entries)
    {
        var old = entries.FindAll(e => e.Stored is { State: ClipState.Unchecked, HasEdit: false });
        var stuck = entries.Except(old).Where(e => StateOf(e).NeedsUser).ToList();
        var goes = entries.Except(old).Except(stuck).ToList();
        List<ClipGroup> groups = [];
        if (stuck.Count > 0)
            groups.Add(new("", "", new(stuck.Select(Line))));
        groups.AddRange(old.GroupBy(e => e.Recording.Row.Id).Select(g => new ClipGroup("", "Клипы сделаны до обновления, программа их ещё не проверяла.", new(g.Select(Line)), $"Проверить клипы: {g.Count()}")));
        if (groups.Count > 0)
            groups[0] = groups[0] with { Heading = "Без вас не сдвинутся" };
        if (goes.Count > 0)
            groups.Add(new(state.Paused ? "Программа доделает, когда вы снимете паузу" : "Программа доделает сама", "", new(goes.Select(Line))));
        return new(groups);
    }

    /// <summary>INB-8.</summary>
    private EmptyClips Empty(ClipList shown, int notReady)
    {
        var isWatching = state.Profiles.Any(p => p.Channel.Watched);
        return shown switch
        {
            ClipList.NotReady => new("Здесь пусто", "Все клипы проверены."),
            ClipList.Accepted => new("Здесь пусто", "Вы ещё не приняли ни одного клипа."),
            ClipList.Declined => new("Здесь пусто", "Вы ещё не отклонили ни одного клипа."),
            _ when notReady > 0 => new("Сейчас решать нечего", $"Не готовы: {notReady}.", "Открыть «Не готовы»"),
            _ when state.Recordings.Items.Any(item => item.Clips.Count > 0) => new("Все клипы разобраны",
                isWatching ? "Новые появятся после следующего стрима." : "Новые появятся, когда программа будет следить хотя бы за одним каналом."),
            _ => new("Клипов пока нет", isWatching ? "Они появятся, когда программа обработает первый стрим." : "Они появятся, когда программа будет следить хотя бы за одним каналом."),
        };
    }

    private ClipsFoot Foot()
    {
        if (last is null || Find(last.Clip) is not { } entry)
            return new("", said);
        if (ClipPublication.HasGone(entry.Clip.Release)) // QUE-5: nothing to take back any more
        {
            last = null;
            return new("", said);
        }

        var framing = last is { To: ClipState.Declined, IsFraming: true };
        var hasVideo = framing && ChannelPage.Newest(state, entry.Recording.Channel) is not null;
        return new($"{(last.To == ClipState.Accepted ? "Принят" : "Отклонён")}: {(entry.Clip.Caption == "" ? "клип без подписи" : entry.Clip.Caption)}", said,
            hasVideo ? $"Отметить камеру: {entry.Recording.Channel}" : "", framing && !hasVideo ? "Отметить камеру можно будет на следующей записи." : "");
    }

    private Entry? Find(Guid id) => All(state).FirstOrDefault(e => e.Clip.Id == id);

    /// <summary>Our id of the channel of the clip that was just declined (INB-7) or is shown.</summary>
    public string? Channel => (last?.Clip ?? clip?.Id) is { } id ? Find(id)?.Recording.ChannelId : null;
    public string? ChannelOfShown => clip is null ? null : Find(clip.Id)?.Recording.ChannelId;

    /// <summary>INB-5: to open beforehand: the one that comes after a decision.</summary>
    public (Guid Id, string File)? Next => opened is not null || order.Count < 2 || order.IndexOf(memory.Current ?? default) is not (>= 0 and var at) ? null
        : Find(order[(at + 1) % order.Count]) is { HasFile: true } next ? (next.Clip.Id, next.Clip.ClipFile!) : null;

    /// <summary>INB-5: in a circle. The caller looks again.</summary>
    public void Step(int by)
    {
        if (isBusy || clip is not { HasOthers: true })
            return;
        memory.Current = order[(order.IndexOf(clip.Id) + by + order.Count) % order.Count];
        said = "";
    }

    public IReadOnlyList<ClipMark> Marks => clip is null ? [] : memory.Marks.GetValueOrDefault(clip.Id) ?? Find(clip.Id)?.Stored.Marks ?? [];

    /// <summary>INB-6.</summary>
    public void Toggle(ClipMark mark)
    {
        if (clip is { CanMark: true } && !isBusy)
            memory.Marks[clip.Id] = Marks.Contains(mark) ? [.. Marks.Where(m => m != mark)] : [.. Marks.Append(mark).Order()];
    }

    /// <summary>INB-5: the next step of the speed; at the edge the same one.</summary>
    public static double Faster(double speed, int by) => Speeds[Math.Clamp(Speeds.ToList().IndexOf(speed) + by, 0, Speeds.Count - 1)];

    /// <summary>The key or the swipe to the right (INB-4): a clip it does not accept shows why.</summary>
    public ClipOrder? Right()
    {
        if (CanDecide && clip is { CanMark: true, HasArrow: false })
            isHinted = true;
        return CanAccept ? Order(ClipDeed.Accept, clip!.Id) : null;
    }

    public ClipOrder? AcceptAnyway() => CanAcceptAnyway ? Order(ClipDeed.Accept, clip!.Id) : null;

    /// <param name="row">Null: the clip that is shown.</param>
    public ClipOrder? Decline(Guid? row = null) => CanDecide && (row is not null || clip is { CanDecline: true }) ? Order(ClipDeed.Decline, row ?? clip!.Id) : null;

    public ClipOrder? Return(Guid? row = null) => CanDecide && (row is not null || clip is { CanReturn: true }) ? Order(ClipDeed.Return, row ?? clip!.Id) : null;

    /// <summary>UPD-1: the whole recording of this clip.</summary>
    public ClipOrder? Check(Guid row) => CanDecide ? Order(ClipDeed.Check, row) : null;

    /// <summary>QUE-2: seen by everyone, so as «Принять»: after the 0.9 s and the picture.</summary>
    public bool CanPublish => CanDecide && Film == Film.Seen && clip?.Publication is { CanAsk: true };
    public ClipOrder? Publish() => CanPublish ? Order(ClipDeed.Publish, clip!.Id) : null;

    /// <summary>QUE-5.</summary>
    public ClipOrder? Withdraw() => CanDecide && clip?.Publication is { CanWithdraw: true } ? Order(ClipDeed.Withdraw, clip.Id) : null;

    /// <summary>ONCE-5.</summary>
    public ClipOrder? Resolve(bool isOut) => CanDecide && clip?.Publication?.Asks is { } release && Order(isOut ? ClipDeed.CameOut : ClipDeed.DidNot, clip.Id) is { } order
        ? order with { Release = release } : null;

    /// <param name="isKey">Ctrl+Z does not wait for the 0.9 s.</param>
    public ClipOrder? Undo(bool isKey) => CanUndo && (isKey || CanDecide) ? Order(ClipDeed.Undo, last!.Clip) : null;

    private ClipOrder? Order(ClipDeed deed, Guid id)
    {
        if (Find(id) is not { } entry)
            return null;
        isBusy = true;
        return new(deed, entry.Stored, memory.Marks.GetValueOrDefault(id) ?? entry.Stored.Marks);
    }

    /// <summary>CLIP-3.</summary>
    public ClipOrder? Compare(Guid id) => Find(id) is { } entry ? new(ClipDeed.Compare, entry.Stored, []) : null;

    /// <summary>Not on the thread of the window: reads the whole file.</summary>
    public static ClipOutcome Do(Database database, ClipOrder order)
    {
        var id = order.Shown.Id;
        try
        {
            switch (order.Deed)
            {
                case ClipDeed.Accept: ClipStates.Accept(database, order.Shown, order.Marks); break;
                case ClipDeed.Decline: ClipStates.Decline(database, order.Shown, order.Marks); break;
                case ClipDeed.Undo or ClipDeed.Return when ClipStates.Find(database.Connection, id) is var now && (now.State != order.Shown.State || now.Sha256 != order.Shown.Sha256): return ClipOutcome.Changed;
                case ClipDeed.Undo: ClipStates.Undo(database, id, CheckStep.Versions(new Surroundings().Steps, database.Folder)); break;
                case ClipDeed.Return: ClipStates.Return(database, id); break;
                case ClipDeed.Check: ClipStates.AskCheck(database, order.Shown.Recording); break;
                case ClipDeed.Publish: Releases.Ask(database, order.Shown); break;
                case ClipDeed.Withdraw: Releases.Withdraw(database, id); break;
                case ClipDeed.CameOut or ClipDeed.DidNot: throw new InvalidOperationException("the publisher does this");
                // A clip made before the update gets its first hash here: that is not another file.
                case ClipDeed.Compare: return ClipStates.CompareFile(database, id) || order.Shown is { State: ClipState.Checking, Sha256: null } ? ClipOutcome.Done : ClipOutcome.FileChanged;
            }

            return ClipOutcome.Done;
        }
        catch (RefusedException)
        {
            var now = ClipStates.Find(database.Connection, id);
            return order.Deed == ClipDeed.Accept && now.State == ClipState.Checking ? ClipOutcome.FileChanged
                : order.Deed is ClipDeed.Accept or ClipDeed.Publish && now.State == order.Shown.State && (now.TextToPublish, now.AccountToPublish) != (order.Shown.TextToPublish, order.Shown.AccountToPublish)
                    ? ClipOutcome.PublicationChanged
                : order.Deed != ClipDeed.Accept && ClipPublication.HasGone(Releases.Of(database.Connection, id)) ? ClipOutcome.HasGone : ClipOutcome.Changed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ClipOutcome.FileBusy;
        }
    }

    /// <summary>What is on the screen after it; the caller looks again, at a state read later.</summary>
    /// <param name="why">Of NotSaved, a ready sentence.</param>
    public void Finish(ClipOrder order, ClipOutcome outcome, string? why = null)
    {
        var id = order.Shown.Id;
        if (order.Deed == ClipDeed.Compare)
        {
            if (outcome == ClipOutcome.FileChanged && clip?.Id == id)
                Gone();
            return;
        }

        isBusy = false;
        switch (outcome)
        {
            case ClipOutcome.FileChanged:
                Gone();
                return;
            case ClipOutcome.Changed:
                said = "Клип уже в другом состоянии. Посмотрите на него ещё раз.";
                key = ""; // 0.9 s anew
                return;
            case ClipOutcome.PublicationChanged:
                said = "Ничего не сделано: изменилось то, что будет с клипом в TikTok. Посмотрите на него ещё раз.";
                key = "";
                return;
            case ClipOutcome.HasGone:
                said = $"{Releases.AlreadyGone}. Убрать его можно только там.";
                key = "";
                return;
            case ClipOutcome.FileBusy:
                said = "Клип не принят: его файл занят другой программой.";
                return;
            case ClipOutcome.NotSaved:
                said = why is null ? "Не сохранено: ошибка программы." : $"{char.ToUpperInvariant(why[0])}{why[1..]}";
                return;
        }

        said = "";
        if (order.Deed is not (ClipDeed.Accept or ClipDeed.Decline or ClipDeed.Undo or ClipDeed.Return)) // not a decision: the last one may still be undone
            return;
        if (order.Deed == ClipDeed.Undo)
        {
            (list, opened) = (last!.List, last.Opened);
            if (list == ClipList.Waiting)
                memory.Current = id;
            (last, watched, Film) = (null, null, Film.Opening);
            return;
        }

        last = order.Deed == ClipDeed.Return ? null : new(id, order.Deed == ClipDeed.Accept ? ClipState.Accepted : ClipState.Declined,
            order.Marks.Contains(ClipMark.Framing), list!.Value, opened);
        if (order.Deed == ClipDeed.Return)
            said = order.Shown.HasRendered ? "Клип вернулся. Программа проверит его заново, он в списке «Не готовы»." : "Клип вернулся с прежней ошибкой, он в списке «Не готовы».";
        memory.Marks.Remove(id);
        opened = null;

        void Gone()
        {
            said = "Файл клипа изменился. Программа проверит его заново, он в списке «Не готовы».";
            opened = null;
        }
    }

    /// <summary>INB-4: where the reason is in the window; asked many times a second.</summary>
    /// <param name="top">From the top of what is visible.</param>
    /// <param name="height">Of what is visible; 0: the window is hidden.</param>
    public void Watch(double top, double bottom, double height)
    {
        var fits = bottom - top <= height;
        sawTop |= height > 0 && top >= -1 && top < height;
        if (clip is not { Reasons.Count: > 0 } || height <= 0 || bottom > height + 1 || bottom <= 0 || (fits ? top < -1 : !sawTop))
            seenFrom = null;
        else if (clock.GetElapsedTime(seenFrom ??= clock.GetTimestamp()) >= Reading)
            isRead = true;
    }
}
