using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Sources;

namespace ClipForge.Engine.Twitch;

/// <summary>WATCH-4: the newest recording of a channel, not in the program yet. The time is local.</summary>
public sealed record LastOffer(string Id, DateTimeOffset StartedAt, double Seconds, long Bytes);

/// <param name="Offer">Null: nothing to offer.</param>
/// <param name="AskAgain">It is not known which recording is the last one.</param>
public sealed record LastAnswer(LastOffer? Offer, bool AskAgain = false);

/// <param name="Done">Nothing more to do with the link.</param>
public sealed record LinkAnswer(string Words, bool Done = false)
{
    public Mark Mark => Done ? Mark.Done : Mark.Error;
}

/// <summary>CHN-3, CHN-7: <see cref="ByHand"/> for the window, in words; not on its thread. Nothing is thrown.</summary>
public sealed class HandDesk
{
    private readonly ByHand hand;
    private readonly TimeProvider clock;
    private readonly TechLog log;
    private readonly Func<KeyState?> key;
    private readonly Func<bool> paused;
    private readonly Action queued;
    private readonly CancellationToken stop;
    private readonly Lock gate = new();
    private Task all = Task.CompletedTask;

    internal HandDesk(ByHand hand, TimeProvider clock, TechLog log, Func<KeyState?> key, Func<bool> paused, Action queued, CancellationToken stop) =>
        (this.hand, this.clock, this.log, this.key, this.paused, this.queued, this.stop) = (hand, clock, log, key, paused, queued, stop);

    /// <param name="channel">Our id.</param>
    public Task<LastAnswer> LastAsync(string channel) => Run(async () =>
    {
        try
        {
            return new LastAnswer(await hand.LastAsync(channel, stop) is var (recording, info)
                ? new(recording.Id, TimeZoneInfo.ConvertTime(recording.CreatedAt, clock.LocalTimeZone), info.Seconds, info.Bytes) : null);
        }
        catch (Exception e)
        {
            if (e is not (TwitchException or RecordingGoneException or OperationCanceledException)) // these are answers
                log.Write("the last recording", e);
            return new(null, AskAgain: true);
        }
    });

    /// <param name="channel">Our id.</param>
    /// <param name="link">A link or a number.</param>
    /// <param name="isLast">It is the offer of CHN-3: nobody has typed a link.</param>
    public Task<LinkAnswer> PutAsync(string channel, string link, bool isLast = false) => Run(async () =>
    {
        try
        {
            var (result, owner) = await hand.PutAsync(channel, link.Trim(), stop);
            if (result == PutResult.Queued)
                queued();
            return result switch
            {
                PutResult.Queued => new("Запись в очереди." + (paused() ? " Программа на паузе: скачивание начнётся, когда вы снимете паузу." : ""), Done: true),
                PutResult.Skipped => new("Запись короче 10 минут, программа её пропустила. Если она нужна, откройте её в списке и нажмите «Всё равно обработать».", Done: true),
                PutResult.Waits => new("Запись ещё не готова. Программа подождёт и сама решит: от 10 минут — в очередь, короче — пропустит.", Done: true),
                PutResult.AlreadyThere => new("Эта запись уже в списке."),
                PutResult.OtherChannel => new($"Это запись другого канала{(owner is null ? "" : $": {owner}")}. Обработать её можно на экране того канала."),
                PutResult.NotAStream => new LinkAnswer("Это не запись стрима, а нарезка или загруженное видео. Такие программа не берёт."),
                PutResult.NotFound => new("Twitch не находит эту запись. Возможно, её удалили." + (isLast ? "" : " Проверьте ссылку.")),
                _ => throw new InvalidOperationException($"{result}"),
            };
        }
        catch (RefusedException)
        {
            return new("Нужна ссылка на запись, например twitch.tv/videos/1000000001, или её номер.");
        }
        catch (TwitchException e)
        {
            return new(TwitchBlock.From(key()) is { Heading: not null, Affair: { } noKey } ? $"{noKey}, поэтому запись не проверить. Подробности — в настройках."
                : $"{(e.Check == CheckResult.NoConnection ? "Нет связи с Twitch" : "Twitch ответил ошибкой")}. {(isLast ? "Попробуйте" : "Ссылка осталась в поле, попробуйте")} ещё раз позже.");
        }
        catch (Exception e)
        {
            if (!stop.IsCancellationRequested)
                log.Write("the link", e);
            return new("Не получилось: ошибка программы. Подробности — в техническом журнале, папка logs.");
        }
    });

    /// <summary>The exit: what has begun ends, the base is no longer used.</summary>
    internal Task FinishAsync()
    {
        lock (gate)
            return all;
    }

    internal Task<T> Run<T>(Func<Task<T>> work)
    {
        lock (gate)
        {
            var task = Task.Run(work);
            all = Task.WhenAll(all, task);
            return task;
        }
    }
}
