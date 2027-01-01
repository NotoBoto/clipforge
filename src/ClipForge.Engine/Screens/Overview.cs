using System.Globalization;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>UI-6: what the icon next to the words says. Held: something is in the way, but it goes on by itself.</summary>
public enum Mark { Waits, Held, Works, NeedsYou, Error, Done, Nothing, Live, Doubt, Declined, Broken, Music, NoMusic }

/// <summary>A row of a list: a recording or a stream that has none yet.</summary>
/// <param name="Recording">Its number; null: it is a stream.</param>
/// <param name="Stream">The number of the row of the stream.</param>
/// <param name="Length">In words; empty: not known, there is no tape.</param>
/// <param name="Share">Of the longest stream of the list: how long the tape is.</param>
/// <param name="Done">The part where the speech is recognized.</param>
public sealed record OverviewRow(string? Recording, long Stream, string Title, string Below, string Length, double Share, double Done, Same<TapeMark> Marks, string State, Mark Mark)
{
    public string Id => Recording ?? $"stream {Stream}";

    /// <returns>Null: it is the number of a recording.</returns>
    internal static long? StreamOf(string id) => id.Split(' ') is ["stream", var number] ? long.Parse(number, CultureInfo.InvariantCulture) : null;

    /// <summary>OVR-5: whether anything is needed from the user; empty: a short row.</summary>
    public string Needs { get; init; } = "";

    /// <summary>For the screen reader.</summary>
    public string Aloud => string.Join(", ", new[] { Title, Below, Length }.Where(s => s != "")) + $". {State}" + (Needs == "" ? "" : $". {Needs}");

    /// <summary>A screen reader says this of an item of a list, and a record would say all its fields (UI-7). So in the other rows of the screens.</summary>
    public override string ToString() => Aloud;
}

/// <summary>OVR-5: the recording that goes or waits to go on by itself.</summary>
/// <param name="Steps">Empty: no step goes.</param>
public sealed record NowRow(OverviewRow Row, string Step, Same<StepLine> Steps);

/// <param name="Used">The part of the disk.</param>
public sealed record DiskWords(double Used, string Free, string Recordings);

public sealed record ChannelsWords(string Watched, string Live, bool IsLive);

/// <summary>What the user has opened on the screen.</summary>
/// <param name="Affair">The key of the affair whose recordings are shown.</param>
public sealed record OverviewOpen(bool Affairs = false, string? Affair = null, bool Queue = false, bool Past = false);

/// <summary>The main screen (OVR-1, OVR-3, OVR-4, OVR-5).</summary>
/// <param name="MoreAffairs">The words on the button that opens the rest of the list; empty: everything is shown.</param>
/// <param name="Empty">Said when there are no recordings and streams at all.</param>
/// <param name="Disk">Null: not known yet.</param>
/// <param name="Channels">Null: the first check has not ended yet.</param>
public sealed record Overview(string Heading, string Below, Same<Affair> Affairs, string MoreAffairs, NowRow? Now,
    Same<OverviewRow> Queue, string MoreQueue, Same<OverviewRow> Past, string MorePast, string Empty, DiskWords? Disk, ChannelsWords? Channels)
{
    private const int InQueue = 4, InPast = 8;

    /// <summary>OVR-2: nothing but the field for the first channel, and the affairs: without a key it cannot be added.</summary>
    public bool NoChannels { get; init; }

    /// <summary>INB-9: the words on the button that opens the clips; empty: nobody waits, there is none.</summary>
    public string Waiting { get; init; } = "";

    /// <summary>OVR-1: what the recording waits for by itself, by the title of its box (REC-1).</summary>
    private static readonly Dictionary<string, string> Waits = new()
    {
        ["Ждёт видеокарту"] = "Ждём свободную видеокарту",
        ["Видеокарта горячая"] = "Ждём, пока остынет видеокарта",
        ["Видеокарта не отвечает"] = "Ждём ответа видеокарты",
        ["Видео пока не скачалось"] = "Скачивание скоро повторится",
        ["Чат пока не скачался"] = "Скачивание скоро повторится",
    };

    public static Overview From(ScreenState state, OverviewOpen? open = null)
    {
        open ??= new();
        var all = state.Recordings;
        var affairs = Screens.Affairs.Of(state, open.Affair, out var standing);
        var now = all.Items.FirstOrDefault(i => i.Row.Has(StepState.Running))
            ?? all.Items.FirstOrDefault(i => state.Paused && IsTaken(i) && i.Row.Next().Any(s => s is { State: StepState.Queued, Begun: true }))
            ?? all.Items.FirstOrDefault(i => Wait(i) is not null);
        var queue = all.Items.Where(i => i != now && IsTaken(i)).ToList();
        var past = all.Items.Where(i => i != now && !IsTaken(i)).Select(i => (At: i.StartedAt ?? i.AddedAt, Row: (Func<bool, OverviewRow>)(last => last ? Last(state, i) : Row(state, i))))
            .Concat(all.Streams.Where(s => all.Items.All(i => i.Row.Id != s.Row.RecordingId)).Select(s => (At: s.Row.StartedAt, Row: (Func<bool, OverviewRow>)(last => Row(all, s) with { Needs = last ? Screens.Affairs.Needs(RecordingWords.Of(all, s).Boxes) : "" }))))
            .OrderByDescending(p => p.At).Select(p => p.Row).ToList();
        var (heading, below) = Say();
        var few = affairs.Count > 4 ? 3 : 4;
        return new(heading, below,
            new(affairs.Take(open.Affairs ? int.MaxValue : few)), More(open.Affairs, affairs.Count - few, "ещё"),
            now is null ? null : Going(state, now),
            Rows(queue.Take(open.Queue ? int.MaxValue : InQueue).Select(i => Row(state, i))), More(open.Queue, queue.Count - InQueue, "ещё"),
            Rows(past.Take(open.Past ? int.MaxValue : InPast).Select((row, n) => row(n == 0))), More(open.Past, past.Count - InPast, "остальные"),
            all.Items.Count + all.Streams.Count > 0 ? "" : "Записей пока нет." + (state.Channels is not { Polls: true } ? "" : " Первая появится здесь, когда закончится стрим и Twitch выложит запись."),
            Room(state.Disk),
            state.Channels is not { } channels ? null : Watched(channels))
        { NoChannels = state.Channels is { Items.Count: 0 }, Waiting = ClipsPage.CountWaiting(state) is > 0 and var waiting ? $"Разобрать клипы: {waiting}" : "" };

        string? Wait(RecordingItem item) => RecordingWords.Of(all, item, state.Paused).Boxes.Select(b => Waits.GetValueOrDefault(b.Title)).FirstOrDefault(h => h is not null);

        bool AnyWaits(StepState why) => all.Items.Any(i => i.Row.Next().Any(s => s.State == why && s.Counts));

        // The first that is true.
        (string, string) Say()
        {
            var watches = state.Channels is { Polls: true };
            var what = now is null ? "" : string.Join(" · ", new[] { Row(state, now).Title, RecordingPage.Below(all, now.StartedAt, null) }.Where(s => s != ""));
            if (state.Channels is { Items.Count: 0 })
                return ("Добавьте первый канал", "Когда стрим на нём закончится, программа скачает запись и сделает из неё вертикальные клипы.");
            if (state.Broken)
                return ("Обработка остановилась: ошибка программы", "Программа попробует снова через минуту. Подробности — в техническом журнале, папка logs.");
            if (state.Paused && all.IsGoing)
                return ("Останавливаем: идущий шаг ещё не закрылся", "Пока включена пауза, новые шаги не начнутся.");
            if (state.Paused)
                return ("Пауза: записи не обрабатываются", watches ? "Новые стримы программа замечает и ставит в очередь." : "");
            if (now is not null)
                return (Wait(now) is { } wait && !now.Row.Has(StepState.Running) ? wait : $"Обрабатывается стрим {now.Channel}", what);
            if (TwitchBlock.From(state.Key).Heading is { } noKey)
                return (noKey, "Что делать — ниже.");
            if (IsFull(state.Disk) || AnyWaits(StepState.WaitsForLimit))
                return ("Новые записи не скачиваются: достигнут предел", LimitWords(state.Disk));
            if (AnyWaits(StepState.WaitsForSpace))
                return ("Записи ждут места на диске", "Программа продолжит, когда места хватит.");
            if (standing > 0)
                return ("Работа ждёт вас", Russian.Count(standing, "запись стоит", "записи стоят", "записей стоят")
                    + $", пока вы не решите, что с {(standing == 1 ? "ней" : "ними")} делать." + (watches ? " Новые стримы программа продолжает замечать." : ""));
            if (Check(state) is not CheckResult.Good and var check)
                return (TwitchBlock.Of(check), "Новые стримы сейчас не видны. Проверим снова через минуту.");
            if (state.Channels is { Items.Count: > 0 } && !state.Channels.Items.Any(c => c.Watched))
                return ("Новые стримы не видны: ни за одним каналом не следим", "");
            if (queue.Count > 0) // between two steps
                return ("Обработка скоро продолжится", "");
            return state.Channels switch
            {
                null => (TwitchBlock.From(null).Title, ""), // the first seconds
                _ => ("Ждём новых стримов", "Каналы проверяются раз в минуту."),
            };
        }

        ChannelsWords Watched(ChannelsState channels)
        {
            var live = channels.Items.Where(c => c is { Watched: true, Live: true }).Select(c => c.Name).ToList();
            return new($"{Russian.Count(channels.Items.Count(c => c.Watched), "канал", "канала", "каналов")} под наблюдением",
                Check(state) != CheckResult.Good ? "Кто в эфире, сейчас не узнать" : live.Count == 0 ? "Сейчас никто не в эфире"
                    : $"Сейчас в эфире: {string.Join(", ", live.Take(3))}" + (live.Count > 3 ? $" и ещё {live.Count - 3}" : ""), live.Count > 0 && Check(state) == CheckResult.Good);
        }
    }

    internal static CheckResult Check(ScreenState state) => state.Key is { Check: not CheckResult.Good and var check } ? check : state.Channels?.Check ?? CheckResult.Good;

    /// <summary>DISK-1.</summary>
    internal static bool IsFull(DiskState? disk) => disk is not null && disk.Recordings >= disk.Limit;

    internal static string LimitWords(DiskState? disk) => disk is null ? "" : $"Записям разрешено занимать не больше {Russian.Gb(disk.Limit)}.";

    internal static DiskWords? Room(DiskState? state) => state is not { Total: > 0 } disk ? null
        : new(1 - (disk.Free / (double)disk.Total), $"Свободно {Gb(disk.Free)} ГБ из {Gb(disk.Total)}", $"Записи занимают {Gb(disk.Recordings)} ГБ");

    internal static OverviewRow Row(ScreenState state, RecordingItem item)
    {
        var (words, tape) = (RecordingWords.Of(state.Recordings, item, state.Paused), RecordingPage.Of(state, item.Row.Id)!.Tape);
        return new(item.Row.Id, 0, RecordingPage.Title(state.Recordings, item.Title, item.StartedAt, item.AddedAt), Sub(item.Channel, RecordingPage.Below(state.Recordings, item.StartedAt, null)),
            tape.Length, item.LengthS ?? 0, tape.Done, new(tape.Marks), words.Line, words.Mark);
    }

    /// <summary>OVR-5: the last recording also says whether anything is needed and how many clips there are in spite of an error.</summary>
    private static OverviewRow Last(ScreenState state, RecordingItem item)
    {
        var (row, ready) = (Row(state, item), RecordingWords.Ready(item));
        var failed = item.Row.Steps.Where(s => s is { Clip: not null, State: StepState.Failed, Counts: true }).DistinctBy(s => s.Clip).Count();
        return row with
        {
            State = ready > 0 && failed > 0 ? $"Готово: {Russian.Clips(ready)}, {Russian.Count(failed, "не получился", "не получились", "не получились")}" + (item.VideoLeft ? ". Видео удалено, но файл остался" : "")
                : row.State.Replace(". Делать ничего не нужно", ""), // said below
            Needs = Screens.Affairs.Needs(state, item),
        };
    }

    internal static OverviewRow Row(RecordingsState all, StreamItem stream)
    {
        var words = RecordingWords.Of(all, stream);
        return new(null, stream.Row.Id, RecordingPage.Title(all, stream.Row.Title, stream.Row.StartedAt, all.At), Sub(stream.Channel, RecordingPage.Below(all, stream.Row.StartedAt, null)),
            "", 0, 0, new([]), words.Line, words.Mark);
    }

    /// <summary>The day is not broken between two lines.</summary>
    private static string Sub(string channel, string day) => day == "" ? channel : $"{channel} · {day.Replace(' ', '\u00a0')}";

    /// <summary>In the queue, also when one clip has failed and others are still to be made, and not back to waiting for its recording (WATCH-2).</summary>
    internal static bool IsTaken(RecordingItem item) => item.Stream is null or { State: StreamState.Queued } && (item.Row.State == RecordingState.InQueue
        || item.Row.Next().Any(s => s is { Counts: true, State: StepState.Queued or StepState.WaitsForGpu or StepState.WaitsForSpace or StepState.WaitsForLimit }));

    private static NowRow Going(ScreenState state, RecordingItem item)
    {
        var steps = RecordingPage.Of(state, item.Row.Id)!.Steps;
        var at = steps.ToList().FindIndex(s => s.IsNow);
        return new(Row(state, item) with { Share = 1, Needs = Screens.Affairs.Needs(state, item, going: true) }, at < 0 ? "" : $"шаг {at + 1} из {steps.Count}",
            new(at >= 0 && item.Row.Steps.Any(s => s.State == StepState.Running || (state.Paused && s is { State: StepState.Queued, Begun: true })) ? steps : []));
    }

    internal static Same<OverviewRow> Rows(IEnumerable<OverviewRow> rows)
    {
        var all = rows.ToList();
        var longest = Math.Max(1, all.Select(r => r.Share).DefaultIfEmpty().Max());
        return new(all.Select(r => r with { Share = r.Share / longest }));
    }

    internal static string More(bool isOpen, int left, string what) => left <= 0 ? "" : isOpen ? "Свернуть" : $"Показать {what} {left}";

    private static long Gb(long bytes) => (long)Math.Round(bytes / (double)(1L << 30));
}
