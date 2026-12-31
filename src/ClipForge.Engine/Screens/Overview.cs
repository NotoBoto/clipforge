using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>UI-6: what the icon next to the words says. Held: something is in the way, but it goes on by itself.</summary>
public enum Mark { Waits, Held, Works, NeedsYou, Error, Done, Nothing }

/// <param name="Id">Of the recording a click opens.</param>
public sealed record OverviewRow(string Id, string Title, string Below, string State, Mark Mark);

/// <summary>
/// The overview until task 3.5: the recordings in the words of `status`. No reasons: they may hold inner words (UI-10).
/// </summary>
public sealed record Overview(string Heading, string Below, IReadOnlyList<OverviewRow> Rows)
{
    public static Overview From(ScreenState state)
    {
        var items = state.Recordings.Items;
        var (heading, below) =
            state.Broken ? ("Обработка остановилась: ошибка программы", "Программа попробует снова через минуту. Подробности — в техническом журнале, папка logs.")
            : state.Paused && state.Recordings.IsGoing ? ("Останавливаем: идущий шаг ещё не закрылся", "Пока включена пауза, новые шаги не начнутся.")
            : state.Paused ? ("Пауза: записи не обрабатываются", "")
            : items.FirstOrDefault(i => i.Row.Has(StepState.Running)) is { } running ? ($"Обрабатывается стрим {running.Channel}", "")
            : items.Any(i => i.Row.State == RecordingState.InQueue) ? ("Обработка скоро продолжится", "")
            : items.Any(i => i.Row.State is RecordingState.Failed or RecordingState.Unavailable or RecordingState.WaitsForUser)
                ? ("Работа ждёт вас", "Причина — на экране записи. Откройте её.")
            : ("Работы нет", "Новые стримы программа пока не замечает. Запись ставит в очередь команда add, когда ClipForge закрыт.");
        return new(heading, below, [.. items.Reverse().Select(Row)]); // the newest on top
    }

    public bool Equals(Overview? other) =>
        other is not null && Heading == other.Heading && Below == other.Below && Rows.SequenceEqual(other.Rows);

    public override int GetHashCode() => HashCode.Combine(Heading, Below, Rows.Count);

    private static OverviewRow Row(RecordingItem item)
    {
        var row = item.Row;
        var going = row.Steps.FirstOrDefault(s => s.State == StepState.Running);
        var (step, mark) = row.State switch
        {
            RecordingState.InQueue => (going ?? row.Next().First(s => !s.ClipDeleted), going is null ? Mark.Waits : Mark.Works),
            RecordingState.Failed => (First(s => s == StepState.Failed), Mark.Error),
            RecordingState.Unavailable => (First(s => s == StepState.Unavailable), Mark.Error),
            RecordingState.WaitsForUser => (First(s => s.WaitsForUser()), Mark.NeedsYou),
            RecordingState.Finished => (null, Mark.Done),
            _ => ((StepRow?)null, Mark.Nothing),
        };
        var words = mark == Mark.Works ? Words.Of(StepState.Running) : Words.Of(row.State);
        if (step is not null)
            words += $": {Words.Of(step.Name)}{Number(step)}" + (mark is Mark.Waits or Mark.NeedsYou && step.State != StepState.Queued ? $", {Words.Of(step.State)}" : "");
        if (row.State == RecordingState.Finished)
            words += $", клипов: {row.Steps.Count(s => s is { Name: StepName.Render, State: StepState.Done, ClipDeleted: false })}";
        if (row.Chat == "none")
            words += "; без чата";
        return new(row.Id, item.Channel, $"запись {row.Id}", char.ToUpperInvariant(words[0]) + words[1..], mark);

        StepRow First(Func<StepState, bool> which) => row.Steps.First(s => which(s.State) && !s.ClipDeleted);

        string Number(StepRow of) => of is not { Clip: { } clip } ? ""
            : $" клипа {row.Steps.Where(s => s.Clip is not null).Select(s => s.Clip!.Value).Distinct().ToList().IndexOf(clip) + 1}";
    }
}
