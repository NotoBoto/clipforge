using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <param name="Clips">The heading above the clips; empty: there are none.</param>
/// <param name="VideoGone">DEL-4: said when the video is deleted and its file too.</param>
public sealed record RecordingHead(string Channel, string Title, string Below, string Clips, string VideoGone);

/// <summary>A place in the stream a clip was taken from, as parts of its length.</summary>
/// <param name="Tip">Which clip it is: the number may be hidden behind another one.</param>
public sealed record TapeMark(string Number, double At, double Length, string Tip);

/// <param name="Length">In words; empty: not known yet, there is no tape.</param>
/// <param name="Done">The part where the speech is recognized.</param>
public sealed record Tape(string Length, double Done, IReadOnlyList<TapeMark> Marks);

/// <summary>REC-6.</summary>
/// <param name="ClipFile">Null: the file is not on the disk.</param>
public sealed record ClipRow(string Title, string Below, string Why, string? ClipFile)
{
    public override string ToString() => Title;
}

/// <param name="IsNow">What the recording has come to.</param>
/// <param name="Aloud">For the screen reader: the icon says it to the others (UI-6).</param>
public sealed record StepLine(string Name, string Note, Mark Mark, bool IsNow, bool IsLast, string Aloud)
{
    public override string ToString() => Aloud;
}

/// <summary>The screen of one recording or of a stream without a recording yet (REC-1…REC-3, REC-6).</summary>
/// <param name="Boxes">Only with the buttons that already work.</param>
/// <param name="Steps">Empty: nothing to tell about them, the recording is not taken yet.</param>
public sealed record RecordingPage(RecordingHead Head, Tape Tape, IReadOnlyList<Said> Boxes, IReadOnlyList<ClipRow> Clips, IReadOnlyList<StepLine> Steps)
{
    /// <summary>WIN-3: it can be cancelled, and no box has the button.</summary>
    public bool OffersCancel { get; init; }

    /// <summary>REC-4; null: there is no video to delete.</summary>
    public DeletionQuestion? Deletion { get; init; }

    private const int NumbersOnTape = 12;

    /// <summary>For the user there are seven steps: the layout and the montage are one (OVR-5).</summary>
    public static (string Name, string Going) Of(StepName step) => step switch
    {
        StepName.Video => ("Скачать видео", "Скачивается видео"),
        StepName.Chat => ("Скачать чат", "Скачивается чат"),
        StepName.Speech => ("Распознать речь", "Распознаётся речь"),
        StepName.AlertWindows => ("Найти донаты в кадре", "Ищутся донаты в кадре"),
        StepName.AlertTexts => ("Прочитать донаты", "Читаются донаты"),
        StepName.Selection => ("Выбрать моменты", "Выбираются моменты"),
        StepName.Layout or StepName.Render => ("Собрать клипы", "Собираются клипы"),
        _ => throw new ArgumentOutOfRangeException(nameof(step)),
    };

    /// <param name="recording">The number of the recording, or <see cref="OverviewRow.Id"/> of a stream.</param>
    /// <returns>Null: there is no such recording.</returns>
    public static RecordingPage? Of(ScreenState state, string recording)
    {
        if (OverviewRow.StreamOf(recording) is { } stream)
            return Of(state, stream);
        var all = state.Recordings;
        if (all.Items.FirstOrDefault(i => i.Row.Id == recording) is not { } item)
            return null;
        var row = item.Row;
        var words = RecordingWords.Of(all, item, state.Paused);
        var ready = item.Clips.Select((clip, n) => (Clip: clip, Number: n + 1))
            .Where(c => row.Steps.Any(s => s.Clip == c.Clip.Id && s is { Name: StepName.Render, State: StepState.Done, ClipDeleted: false })).ToList();
        var speech = row.Steps.FirstOrDefault(s => s.Name == StepName.Speech);
        List<Said> boxes = [.. words.Boxes.Select(b => b with { Can = b.Can & ScreenActions.Working })];
        if (Affairs.WillAskForCamera(item))
            boxes.Add(new(Mark.NeedsYou, "", "Отметьте камеру", Affairs.EarlyCamera, ScreenAction.MarkCamera));
        var isTaken = row.State != RecordingState.Unavailable && item.Stream is null or { State: Channels.StreamState.Queued };
        return new(
            new(item.Channel, Title(all, item.Title, item.StartedAt, item.AddedAt), Below(all, item.StartedAt, item.LengthS), ready.Count == 0 ? "" : Russian.Clips(ready.Count),
                row.VideoDeleted && !item.VideoLeft ? "Видео записи удалено." : ""),
            item.LengthS is not { } length || length <= 0 ? new("", 0, []) : new(Russian.Length(length),
                speech is { State: StepState.Running } && all.Going is { } going && going.Id == speech.Id ? Math.Min(1, going.Progress.Done / length) : 0,
                [.. ready.Select(c => new TapeMark(ready.Count > NumbersOnTape ? "" : $"{c.Number}", Math.Min(1, c.Clip.Start / length), (c.Clip.End - c.Clip.Start) / length,
                    $"Клип {c.Number}, {Russian.Place(c.Clip.Start)}"))]),
            boxes,
            [.. ready.Select(c => new ClipRow($"{c.Number}. {(c.Clip.Caption == "" ? "Без подписи" : c.Clip.Caption)}",
                $"{Russian.Place(c.Clip.Start)} · {Math.Round(c.Clip.End - c.Clip.Start)} с",
                $"{c.Clip.Reason.TrimEnd().TrimEnd('.')}. Балл {Russian.Number(c.Clip.Score)}.", c.Clip.ClipFile))],
            isTaken ? Lines(all, item, state.Paused) : [])
        {
            OffersCancel = words.Can.HasFlag(ScreenAction.DoNotProcess) && !boxes.Exists(b => b.Can.HasFlag(ScreenAction.DoNotProcess)),
            Deletion = DeletionQuestion.Of(all, item),
        };
    }

    /// <summary>The same for a stream; once its recording is in the queue, it is the screen of the recording.</summary>
    /// <param name="stream">The number of its row in the table of streams.</param>
    public static RecordingPage? Of(ScreenState state, long stream)
    {
        var all = state.Recordings;
        return all.Streams.FirstOrDefault(s => s.Row.Id == stream) is not { } item ? null
            : all.Items.Any(i => i.Row.Id == item.Row.RecordingId) ? Of(state, item.Row.RecordingId!)
            : new(new(item.Channel, Title(all, item.Row.Title, item.Row.StartedAt, all.At), Below(all, item.Row.StartedAt, item.Row.LastLength), "", ""),
                new("", 0, []), [.. RecordingWords.Of(all, item).Boxes.Select(b => b with { Can = b.Can & ScreenActions.Working })], [], []);
    }

    /// <summary>REC-1: never the number of the recording.</summary>
    internal static string Title(RecordingsState state, string? title, DateTimeOffset? started, DateTimeOffset added) =>
        !string.IsNullOrWhiteSpace(title) ? title
        : started is { } at ? $"Стрим {Russian.Day(at, state.At)}"
        : $"Запись, добавлена {Russian.Day(added, state.At)}";

    internal static string Below(RecordingsState state, DateTimeOffset? started, double? length) => string.Join(" · ", new[]
    {
        started is { } at ? $"{Russian.Day(at, state.At)}, {Russian.Time(at)}" : "",
        length is { } seconds ? Russian.Length(seconds) : "",
    }.Where(s => s != ""));

    private static List<StepLine> Lines(RecordingsState state, RecordingItem item, bool paused)
    {
        var next = item.Row.Next().ToList();
        return [.. Enum.GetValues<StepName>().Select(n => Of(n).Name).Distinct().Select(name =>
        {
            var steps = item.Row.Steps.Where(s => Of(s.Name).Name == name && !s.ClipDeleted).ToList();
            var (note, mark, aloud) = Note(name, steps);
            return new StepLine(name, note, mark, mark != Mark.Done && steps.Exists(s => s.State == StepState.Failed || (next.Contains(s) && s.State != StepState.Cancelled)),
                name == Of(StepName.Render).Name, $"{name}: {aloud}");
        })];

        (string Note, Mark Mark, string Aloud) Note(string name, List<StepRow> steps)
        {
            var (chat, isChat) = (item.Row.Chat, name == Of(StepName.Chat).Name);
            var going = item.Row.State is not (RecordingState.NoClips or RecordingState.Cancelled or RecordingState.Finished);
            if (steps.Exists(s => s.State == StepState.Failed))
            {
                var titles = RecordingWords.Failed(item with { Row = item.Row with { Steps = [.. item.Row.Steps.Where(s => steps.Contains(s) || s.State != StepState.Failed)] } });
                return (string.Join(". ", titles.Select(t => t.Title)), Mark.Error, "ошибка");
            }

            if (steps.Count > 0 && steps.TrueForAll(s => s.State == StepState.Done))
                return isChat && chat == "none" ? ($"Не получилось. Моменты {(going ? "выбираются" : "выбирались")} без чата", Mark.NeedsYou, "не получилось")
                    : isChat && chat == "empty" ? ("Чат пуст: сообщений в записи нет. Это не ошибка", Mark.Done, "готово")
                    : item.NoDonationPlace && steps[0].Name is StepName.AlertWindows or StepName.AlertTexts ? ("Пропущен: место доната не отмечено", Mark.Nothing, "пропущен")
                    : ("", Mark.Done, "готово");
            if (steps.Find(s => next.Contains(s)) is not { } now || item.Row.NoClipsReason is not null)
                return isChat && going && steps is [{ Attempts: 2 }] // SRC-6
                    ? ("Не скачался дважды. Третья попытка — перед выбором моментов, запись пока идёт дальше", Mark.Held, "отложен")
                    : ("", Mark.Nothing, "ещё не начат");
            if (now.State == StepState.Running && !paused)
                return (RecordingWords.Progress(state, item, now) is { } done ? $"Сделано: {done}" : "Идёт", Mark.Works, "идёт");
            var said = steps.Where(next.Contains).SelectMany(s => RecordingWords.Of(state, item, s, paused)).DistinctBy(s => s.Line).ToList();
            return said.Count == 0 ? (paused ? "В очереди, начнётся после паузы" : "В очереди", Mark.Waits, "в очереди") : (string.Join(". ", said.Select(s => s.Line)), said[0].Mark, "сейчас");
        }
    }
}
