using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>Where a button of an affair leads.</summary>
public enum AffairButton { None, Settings, Folder, Channel, Publishing, Clip }

/// <summary>OVR-3: one thing that waits for the user.</summary>
/// <param name="Key">The same while it is the same affair, whatever its words are.</param>
/// <param name="Stops">OVR-4: it changes the icon in the tray and sounds.</param>
/// <param name="Can">REC-1: what can be done with its recordings.</param>
public sealed record Affair(string Key, string Title, string Text, Mark Mark, bool Stops = true, ScreenAction Can = ScreenAction.None)
{
    public AffairButton Button { get; init; }

    /// <summary>The main button, for all its recordings at once.</summary>
    public ScreenAction Do => Can.HasFlag(ScreenAction.Retry) ? ScreenAction.Retry : Can & ~(ScreenAction.OpenData | ScreenAction.DoNotProcess);

    public string DoWords => Do switch
    {
        ScreenAction.None => "",
        ScreenAction.Retry when About.Count > 1 => "Повторить все",
        ScreenAction.Continue when About.Count > 1 => "Продолжить все",
        ScreenAction.MarkCamera when Channel is not null => $"{ScreenActions.Of(ScreenAction.MarkCamera)}: {Channel}",
        var one => ScreenActions.Of(one),
    };

    /// <summary>The words on the button of <see cref="ScreenAction.DoNotProcess"/>; empty: there is none. Several are not cancelled by one press.</summary>
    public string CancelWords => Can.HasFlag(ScreenAction.DoNotProcess) && About.Count == 1 ? ScreenActions.Of(ScreenAction.DoNotProcess) : "";

    /// <summary>The words on <see cref="Button"/>; empty: there is none.</summary>
    public string ButtonWords => Button switch { AffairButton.Settings or AffairButton.Publishing => "Открыть настройки", AffairButton.Clip => "Открыть клип", AffairButton.Folder => "Открыть папку", AffairButton.Channel => Channel is null ? "Открыть каналы" : "Открыть канал", _ => "" };

    /// <summary>What <see cref="AffairButton.Folder"/> opens; null: the data folder.</summary>
    public string? Folder { get; init; }

    /// <summary>What <see cref="AffairButton.Channel"/> opens, or whose camera is marked; null: all of them, or the one of the recording.</summary>
    public string? Channel { get; init; }

    /// <summary>What <see cref="AffairButton.Clip"/> opens.</summary>
    public Guid? ClipId { get; init; }

    /// <summary>The recordings and streams it is about.</summary>
    public Same<OverviewRow> About { get; init; } = new([]);

    /// <summary>NOTE-1: what is one matter for the sound, however the block puts them together.</summary>
    public Same<string> Matters { get; init; } = new([Key]);

    public bool IsOpen { get; init; }

    /// <summary>The second button; empty: there is nothing to look at.</summary>
    public string More => About.Count switch { 0 => "", 1 => "Подробнее", _ => IsOpen ? "Свернуть" : "Показать" };

    public override string ToString() => Title;
}

/// <summary>OVR-4: every affair, in the order they are shown.</summary>
internal static class Affairs
{
    /// <summary>The matters that only Twitch can take away.</summary>
    internal const string Key = "key", LostChannel = "lost ";

    private const string Gone = "Его могли переименовать или удалить. Новых стримов с него программа не увидит.", Space = "space", Camera = "camera", LimitTitle = "Записи дошли до предела", Restored = "restored", Full = "limit", SwearWords = "Нет словаря брани";
    private const int SpacePlace = 7; // and after it the limit
    internal const string EarlyCamera = "Видео уже скачано. Без отметки обработка остановится перед выбором моментов.";

    private const string MarkCamera = "Нажмите «Отметить камеру»: без отметки клипов не будет.",
        ReturnFile = "Верните файл в папку данных и нажмите «Проверить ещё раз».", NotReady = "Запись не готова";

    /// <param name="Title">Of several recordings, before their number.</param>
    /// <param name="One">Of one recording.</param>
    private sealed record Kind(int Place, string Key, string Title, string One, string Text);

    /// <param name="Stands">The work on it waits for the user. False: it will.</param>
    private sealed record Found(Kind Kind, Said Said, string ChannelId, string Channel, string Day, OverviewRow Row, bool Stands);

    /// <param name="open">The key of the affair whose recordings are shown.</param>
    /// <param name="standing">How many recordings and streams wait for the user; not those where other clips go on.</param>
    public static List<Affair> Of(ScreenState state, string? open, out int standing)
    {
        var all = state.Recordings;
        var found = all.Items.SelectMany(i => Find(all, i, state.Paused))
            .Concat(all.Streams.Where(s => all.Items.All(i => i.Row.Id != s.Row.RecordingId))
                .SelectMany(s => RecordingWords.Of(all, s).Boxes.Select(Own).Select(b => Make(b, s.Row.ChannelId, s.Channel, s.Row.StartedAt, () => Overview.Row(all, s))).OfType<Found>())).ToList();
        standing = found.Where(f => f.Stands).DistinctBy(f => f.Row.Id).Count();
        var manyCameras = found.Where(f => f.Kind.Key == Camera).DistinctBy(f => f.ChannelId).Count() > 2;
        var recordings = found.GroupBy(f => f.Kind.Key == Camera && !manyCameras ? $"{Camera} {f.ChannelId}" : f.Kind.Key)
            .Select(g => (g.First().Kind.Place, Affair: Together(g.Key, [.. g.DistinctBy(f => f.Row.Id)]))).OrderBy(a => a.Place).ToLookup(a => a.Place < SpacePlace, a => a.Affair);
        // What does not stop the work is below everything that does.
        return [.. ((IEnumerable<Affair>)[.. OfTwitch(state), .. recordings[true], .. Lost(state.Channels), .. PublishAffairs.Of(state), .. recordings[false], .. found.Exists(f => f.Kind.Key == Full) ? [] : Limit(state.Disk), .. Chat(all)]).OrderBy(a => !a.Stops)];

        IEnumerable<Found> Find(RecordingsState all, RecordingItem item, bool paused)
        {
            var made = RecordingWords.Of(all, item, paused).Boxes.Select(Own).Select(b => Make(b, item.ChannelId, item.Channel, item.StartedAt ?? item.AddedAt, () => Overview.Row(state, item))).OfType<Found>().ToList();
            // NOTE-1: as soon as the video is here, not only when everything else is done.
            if (WillAskForCamera(item))
                made.Add(Make(new(Mark.NeedsYou, "", Can: ScreenAction.MarkCamera), item.ChannelId, item.Channel, default, () => Overview.Row(state, item))! with { Stands = false });
            return Overview.IsTaken(item) ? made.ConvertAll(f => f with { Stands = false }) : made;
        }

        Found? Make(Said said, string channelId, string channel, DateTimeOffset day, Func<OverviewRow> row) =>
            KindOf(said) is { } kind ? new(kind, said, channelId, channel, $"{Russian.Day(day, all.At)}, {Russian.Time(day)}", row(), true) : null;

        Affair Together(string key, List<Found> group)
        {
            var (kind, said) = (group[0].Kind, group[0].Said);
            var one = group.Count == 1;
            var channels = group.Select(f => f.Channel).Distinct().ToList();
            var records = Russian.Count(group.Count, "запись", "записи", "записей");
            var (title, text) = kind.Key switch
            {
                Camera => ("Отметьте камеру: " + (channels.Count > 1 ? Russian.Count(channels.Count, "канал", "канала", "каналов") : channels[0]), (group.Exists(f => f.Stands)
                    ? "Запись разобрана и ждёт только этого. Без отметки клипы не делаются."
                    : EarlyCamera)),
                Restored => (one ? kind.One : $"{kind.Title}: {records}", (one ? $"{group[0].Channel}, {group[0].Day}. " : "") + $"{kind.Text} {Again(group)}"),
                Space => ("Мало места: " + Russian.Count(group.Count, "запись ждёт", "записи ждут", "записей ждут"), kind.Text),
                Full => (LimitTitle, $"{Overview.LimitWords(state.Disk)} Новые ждут.".TrimStart()),
                _ => (one ? kind.One.Replace("{канал}", group[0].Channel) : $"{kind.Title}: {records}",
                    (one ? $"{group[0].Channel}, {group[0].Day}. " : "") + kind.Text),
            };
            return new(key, title, text.TrimEnd(), said.Mark == Mark.Error ? Mark.Error : Mark.NeedsYou, Can: said.Can)
            {
                Button = said.Can.HasFlag(ScreenAction.OpenData) ? AffairButton.Folder : AffairButton.None,
                About = Overview.Rows(group.Select(f => f.Row)),
                IsOpen = open == key && !one,
                Channel = kind.Key == Camera && channels.Count > 1 ? channels[0] : null,
                Matters = new(kind.Key switch
                {
                    Camera => group.Select(f => $"{Camera} {f.ChannelId}").Distinct(),
                    Space or Full or SwearWords => all.Items.Where(i => group.Exists(f => f.Row.Id == i.Row.Id))
                        .SelectMany(i => i.Row.Steps.Where(s => s.State is StepState.WaitsForSpace or StepState.WaitsForLimit or StepState.WaitsForSwearWords).Select(s => Check(kind.Key, i, s)))
                        .Concat(kind.Key == Full && Overview.IsFull(state.Disk) ? [Full] : []),
                    _ => group.Select(f => $"{kind.Key} {f.Row.Id}"),
                }),
            };
        }

        // The base of the copy cannot tell which of them were deleted or cancelled after it (DB-8).
        string Again(List<Found> group)
        {
            var items = all.Items.Where(i => group.Exists(f => f.Row.Id == i.Row.Id)).ToList();
            if (items is [var only])
                return $"{RecordingWords.Again(only)} Если вы потом удалили видео или отменили запись, она всё равно вернётся в работу.";
            var gone = items.FindAll(RecordingWords.NoVideo);
            var sizes = gone.Select(RecordingWords.Download).OfType<long>().ToList();
            var size = sizes.Count == 0 ? "сколько это места, неизвестно" : $"около {Russian.Gb(sizes.Sum())}" + (sizes.Count < gone.Count ? $" и ещё {gone.Count - sizes.Count} неизвестного размера" : "");
            return (gone.Count == 0 ? "Видео у всех на месте." : $"Заново придётся скачать {Russian.Count(gone.Count, "запись", "записи", "записей")} из {items.Count}: {size}.")
                + " Вернутся в работу и те, что вы потом удалили или отменили.";
        }
    }

    /// <summary>Every unfinished recording can be cancelled (WIN-3); for the block it is an answer only when the recording is not ready. The log is opened from the recording (REC-3).</summary>
    private static Said Own(Said said) => said.Title == NotReady ? said : said with { Can = said.Can & ~(ScreenAction.DoNotProcess | ScreenAction.OpenLogs) };

    /// <summary>OVR-5: what the user has to do about the recording.</summary>
    /// <param name="going">Only the going one goes on after a pause: one deleted on Twitch does not.</param>
    public static string Needs(ScreenState state, RecordingItem item, bool going = false) =>
        WillAskForCamera(item) ? MarkCamera : Needs(RecordingWords.Of(state.Recordings, item, going && state.Paused).Boxes);

    public static string Needs(IReadOnlyList<Said> boxes) => boxes.OrderBy(b => b.Mark != Mark.Error).Select(Own).Select(Do).FirstOrDefault(d => d is not null)
        ?? (boxes.Any(b => b.Can == ScreenAction.Resume) ? "Обработка продолжится, когда вы снимете паузу." : "От вас ничего не нужно");

    private static string? Do(Said said) => (said.Mark, said.Can) switch
    {
        (Mark.Error, _) => said.Text.Split('\n')[^1],
        (_, ScreenAction.Retry) => "Можно попробовать ещё раз: нажмите «Повторить».",
        (_, ScreenAction.CheckAgain) when said.Text.StartsWith("Стрим ещё идёт", StringComparison.Ordinal) => "Когда стрим закончится, нажмите «Проверить ещё раз».",
        (_, ScreenAction.Continue) => "Нажмите «Продолжить обработку». Не нужна — откройте запись и снимите её с обработки.",
        (_, ScreenAction.CheckAgain | ScreenAction.OpenData) => ReturnFile,
        (_, ScreenAction.MarkCamera) => MarkCamera,
        (_, ScreenAction.CheckAgain | ScreenAction.DoNotProcess) => "Нажмите «Проверить ещё раз». Не нужна — нажмите «Не обрабатывать эту запись».",
        (_, ScreenAction.FreeSpace) => "Освободите место на диске: программа продолжит сама.",
        (_, ScreenAction.OpenDisk) => "Удалите ненужные видео или увеличьте предел: программа продолжит сама.",
        (_, ScreenAction.DeleteAgain) => "Откройте запись и нажмите «Удалить файл ещё раз».",
        _ => null,
    };

    /// <summary>NOTE-1: as soon as the video is here.</summary>
    internal static bool WillAskForCamera(RecordingItem item) =>
        item is { NoCamera: true, Row.State: RecordingState.InQueue } && item.Row.Steps.Any(s => s is { Name: StepName.Video, State: StepState.Done });

    /// <summary>Null: nothing for the block. DEL-4 is only in the row of the recording (REC-5), and so is a recording that is deleted or not open to all.</summary>
    private static Kind? KindOf(Said said)
    {
        // Without the advice to press the button that is next to it.
        var why = said.Text.Split('\n')[0] is var first && first.Contains("«Повторить»", StringComparison.Ordinal) ? "" : said.Text.Split('\n')[0];
        const string notGiven = "Twitch не отдал запись", notReady = "Запись так и не готова", still = "Запись не скачана: стрим ещё идёт";
        return (said.Mark, said.Can) switch
        {
            (Mark.Error, _) when said.Title.EndsWith(RecordingWords.NotChecked, StringComparison.Ordinal) => new(0, "checks", "Проверка клипов не закончилась", said.Title, why),
            (Mark.Error, _) => said.Title.StartsWith("Клип", StringComparison.Ordinal) ? new(0, "clips", "Клипы не собрались", said.Title, why) : new(0, said.Title, said.Title, said.Title, why),
            (Mark.NeedsYou, ScreenAction.Continue) => new(1, Restored, said.Title, said.Title, "Копия не помнит, что было потом, поэтому сама программа не продолжает."),
            (Mark.NeedsYou, ScreenAction.CheckAgain | ScreenAction.OpenData) => new(2, said.Title, said.Title, said.Title,
                $"{why} {ReturnFile}"),
            (Mark.NeedsYou, ScreenAction.MarkCamera) => new(3, Camera, "", "", ""),
            (Mark.Nothing, ScreenAction.CheckAgain) when said.Line == "Недоступна: стрим ещё идёт" => new(4, still, still, still, "Сама программа к ней не вернётся."),
            (Mark.NeedsYou, ScreenAction.Retry) => new(5, notGiven, notGiven, notGiven + ": {канал}", why),
            (Mark.NeedsYou, ScreenAction.CheckAgain | ScreenAction.DoNotProcess) => new(6, notReady, notReady, notReady + ": {канал}", why),
            (Mark.NeedsYou, ScreenAction.FreeSpace) => new(SpacePlace, Space, "", "", why),
            (Mark.NeedsYou, ScreenAction.OpenDisk) => new(SpacePlace + 1, Full, "", "", ""),
            _ => null,
        };
    }

    private static string Check(string kind, RecordingItem item, StepRow step) => $"{kind} {item.Row.Id} {step.Id}";

    /// <summary>NOTE-1: a start of the program makes the step ask for this once more. Until it is done nobody knows whether the matter is gone.</summary>
    internal static bool IsAskedAgain(string matter, RecordingsState state) => state.Items.Any(i => i.Row.Steps.Any(s => s.State is StepState.Queued or StepState.WaitsForGpu or StepState.Running
        && (matter == Check(Space, i, s) || matter == Check(Full, i, s) || matter == Check(SwearWords, i, s))));

    /// <summary>NOTE-1: the place and the limit are one for all the steps that wait for them.</summary>
    internal static string Together(string matter) => matter.Split(' ')[0] is (Space or Full) and var one ? one : PublishAffairs.Together(matter);

    /// <summary>NOTE-9: the recordings after the last one with a chat; those that are not asked for it yet do not count.</summary>
    private static IEnumerable<Affair> Chat(RecordingsState all)
    {
        var without = all.Items.Where(i => i.Row.Chat is not null).Reverse().TakeWhile(i => i.Row.Chat == "none").Select(i => i.Row.Id).ToList();
        return without.Count < 3 || without.Contains(all.SeenChat!) ? []
            : [new("chat", "Чат не скачался у трёх записей подряд", "Без чата программа хуже выбирает моменты. Клипы всё равно делаются. У следующих записей она снова попробует скачать чат.", Mark.NeedsYou, Can: ScreenAction.Understood)];
    }

    private static IEnumerable<Affair> OfTwitch(ScreenState state)
    {
        var key = TwitchBlock.From(state.Key);
        if (key.Heading is null && Overview.Check(state) is not CheckResult.Good and var check) // without a key there is nothing to connect with
            yield return new("connection", TwitchBlock.Of(check), (check == CheckResult.Failed ? "Twitch ответил ошибкой или непонятно, либо это сбой самой программы. " : "") + "Проверим снова через минуту. Скачанные записи обрабатываются дальше.", Mark.Error, Stops: false);

        if (key.Affair is { } title)
        {
            var toDelete = state.Key is { File: KeyFile.Accepted, Copy: KeyCopy.Works };
            yield return new(Key, title, key.Stops ? "Программа не видит, когда заканчиваются стримы." : $"{key.Title} {key.Below}".TrimEnd(), key.Mark, key.Stops)
            {
                Button = toDelete ? AffairButton.Folder : AffairButton.Settings,
                Folder = toDelete ? key.Folder : null,
            };
        }
    }

    private static IEnumerable<Affair> Lost(ChannelsState? channels)
    {
        var lost = channels?.Items.Where(c => c is { Watched: true, Lost: true }).Select(c => c.Name).ToList() ?? [];
        return lost.Count > 2
            ? [new("lost", $"Twitch не находит {Russian.Count(lost.Count, "канал", "канала", "каналов")}",
                $"{string.Join(", ", lost)}. Их могли переименовать или удалить. Новых стримов с них программа не увидит.", Mark.Error) { Matters = new(lost.Select(name => LostChannel + name)), Button = AffairButton.Channel }]
            : lost.Select(name => new Affair(LostChannel + name, $"Twitch не находит канал {name}", Gone, Mark.Error) { Button = AffairButton.Channel, Channel = name });
    }

    private static IEnumerable<Affair> Limit(DiskState? disk) => !Overview.IsFull(disk) ? []
        : [new(Full, LimitTitle, $"{Overview.LimitWords(disk)} Новые ждут.", Mark.NeedsYou, Can: ScreenAction.OpenDisk)];
}
