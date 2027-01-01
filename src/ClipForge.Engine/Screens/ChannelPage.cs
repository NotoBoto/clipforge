using ClipForge.Engine.Channels;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Twitch;

namespace ClipForge.Engine.Screens;

/// <summary>UI-6: a state in words with its icon.</summary>
public sealed record MarkedWords(string Text, Mark Mark);

/// <summary>CHN-2.</summary>
/// <param name="Id">Ours.</param>
/// <param name="Day">Of the last recording.</param>
public sealed record ChannelRow(string Id, string Name, MarkedWords Live, MarkedWords Camera, string Day, MarkedWords Last)
{
    public string Aloud => $"{Name}. {Live.Text}. {Camera.Text}. {(Day == "" ? "" : $"{Day}. ")}{Last.Text}";
}

public enum ChannelButton { None, Watch, Unwatch, Last }

/// <summary>A message on top of the screen of a channel with its button.</summary>
/// <param name="Title">May be empty.</param>
public sealed record ChannelBox(string Title, string Text, Mark Mark, ChannelButton Button, string ButtonWords);

/// <summary>What the screen of a channel has opened or asked.</summary>
/// <param name="Last">CHN-3; null: nothing to offer, or not known.</param>
/// <param name="Busy">That recording is being put into the queue.</param>
public sealed record ChannelOpen(bool All = false, LastOffer? Last = null, bool Busy = false);

/// <summary>The screen of a channel (CHN-3…CHN-8), and the list of them (CHN-2).</summary>
/// <param name="Near">CHN-5; empty: nothing to warn of.</param>
/// <param name="More">As in <see cref="Overview"/>.</param>
public sealed record ChannelPage(string Name, MarkedWords Live, Same<ChannelBox> Boxes, MarkedWords Camera, string Banners, int MinLength, int Clips, string Near, string Language,
    string Donations, string SelectionCard, string CaptionCard, Same<OverviewRow> Records, string More, bool Watched)
{
    public const string WillFinish = "Записи, которые уже в очереди, обработаются до конца.";
    private const int Few = 6;

    public static Same<ChannelRow> List(ScreenState state) => new(state.Profiles.Select(p =>
    {
        var last = Of(state, p.Channel.Name).FirstOrDefault();
        return new ChannelRow(p.Channel.Id, p.Channel.Name, LiveOf(state, p.Channel), CameraOf(p.Profile), last is null ? "" : $"Последняя запись, {last.Day}",
            last is null ? new("Записей ещё не было", Mark.Nothing) : new(last.Row.State, last.Row.Mark));
    }));

    /// <param name="channel">Our id.</param>
    /// <returns>Null: there is no such channel.</returns>
    public static ChannelPage? Of(ScreenState state, string channel, ChannelOpen open)
    {
        if (state.Profiles.FirstOrDefault(p => p.Channel.Id == channel) is not var (it, profile))
            return null;
        var records = Of(state, it.Name);
        var video = state.Recordings.Items.Any(i => i.Channel == it.Name && i.VideoBytes is not null && !i.Row.VideoDeleted);
        var camera = CameraOf(profile);
        return new(it.Name, LiveOf(state, it), new(Boxes()),
            camera with
            {
                Text = camera.Text + profile.Camera?.Kind switch
                {
                    null => video ? ". Без отметки клипы с этого канала не делаются." : ". Отметить можно будет, как только скачается запись: программа напомнит.",
                    CameraKind.Places => ". Если стример поменял оформление, отметьте заново: сама программа этого не заметит.",
                    _ => ".",
                },
            },
            profile.Camera is null ? "" : profile.Banners?.Values.Sum(b => b.Count) is > 0 and var places
                ? $"Размыто: {Places(places)}. Реклама на новом месте останется видна: добавьте его сами."
                : "Не отмечены: реклама на экране стримера будет видна в клипах. Отмечать не обязательно.",
            profile.MinLength, profile.Clips, state.ClipLength is { } length ? ClipLengthBlock.Warn(length.Longest, profile.MinLength) : "",
            $"Язык речи: {(profile.Language == "ru" ? "русский" : profile.Language)}",
            profile.DonationArea is null ? "Место не отмечено, поэтому слова донатов не отличаются от речи стримера." : "Место отмечено.",
            profile.SelectionCard ?? "", profile.CaptionCard ?? "",
            Overview.Rows(records.Take(open.All ? int.MaxValue : Few).Select(r => r.Row)), Overview.More(open.All, records.Count - Few, "остальные"), it.Watched);

        IEnumerable<ChannelBox> Boxes()
        {
            if (!it.Watched)
                yield return new("Программа не следит за этим каналом: новые стримы она не заметит.",
                    state.Recordings.Items.Any(i => i.Channel == it.Name && Overview.IsTaken(i)) ? WillFinish : "", Mark.NeedsYou, ChannelButton.Watch, "Следить");
            else if (it.Gone)
                yield return new("Twitch больше не находит этот канал", "Его могли переименовать или удалить. Готовые записи и клипы на месте.", Mark.Error, ChannelButton.Unwatch, "Перестать следить за каналом");

            // Meanwhile the program may have taken it by itself.
            var last = state.Recordings.Items.Any(i => i.Row.Id == open.Last?.Id) || state.Recordings.Streams.Any(s => s.Row.RecordingId is { } id && id == open.Last?.Id) ? null : open.Last;
            var next = it is { Watched: true, Gone: false } && records.Count == 0
                ? $"После следующего стрима программа скачает запись{(profile.Camera is null ? ", попросит отметить камеру" : "")} и сделает клипы." : "";
            if (last is null)
            {
                if (next != "")
                    yield return new("", next, Mark.Waits, ChannelButton.None, "");
                yield break;
            }

            yield return new("", (next == "" ? "Можно взять последнюю запись с Twitch" : $"{next} Можно не ждать и взять последнюю запись")
                + $": {Russian.Day(last.StartedAt, state.Recordings.At)}, {Russian.Length(last.Seconds)}, скачать нужно около {Russian.Gb(last.Bytes)}."
                + (state.Paused ? " Программа на паузе: запись встанет в очередь, а скачивание начнётся, когда вы снимете паузу." : ""),
                Mark.Waits, ChannelButton.Last, open.Busy ? "Проверяем…" : "Обработать последнюю запись");
        }
    }

    private sealed record Record(DateTimeOffset At, string Day, OverviewRow Row);

    /// <summary>The recordings of a channel and its streams that have none yet, the newest first.</summary>
    private static List<Record> Of(ScreenState state, string channel)
    {
        var all = state.Recordings;
        return [.. all.Items.Where(i => i.Channel == channel).Select(i => Make(i.StartedAt ?? i.AddedAt, i.StartedAt, Overview.Row(state, i)))
            .Concat(all.Streams.Where(s => s.Channel == channel && all.Items.All(i => i.Row.Id != s.Row.RecordingId)).Select(s => Make(s.Row.StartedAt, s.Row.StartedAt, Overview.Row(all, s))))
            .OrderByDescending(r => r.At)];

        Record Make(DateTimeOffset at, DateTimeOffset? started, OverviewRow row) =>
            new(at, Russian.Day(at, all.At), row with { Below = RecordingPage.Below(all, started, null) }); // not the name of the channel: all are of this one
    }

    private static MarkedWords LiveOf(ScreenState state, WatchedChannel channel) =>
        !channel.Watched ? new("Не следим", Mark.Nothing)
        : channel.Gone ? new("Twitch не находит канал", Mark.Error)
        : TwitchBlock.From(state.Key) is { Heading: not null, Affair: { } noKey } ? new(noKey, Mark.Error)
        : state.Channels is not { } seen ? new(TwitchBlock.From(null).Title, Mark.Waits)
        : Overview.Check(state) is not CheckResult.Good and var check ? new(TwitchBlock.Of(check), Mark.Held)
        : seen.Items.Any(c => c.Name == channel.Name && c.Live) ? new("В эфире", Mark.Live) : new("Не в эфире", Mark.Nothing);

    private static MarkedWords CameraOf(Profile profile) => profile.Camera switch
    {
        null => new("Камера не отмечена", Mark.NeedsYou),
        { Kind: CameraKind.Places } camera => new($"Камера отмечена: {Places(camera.Places.Count)}", Mark.Done),
        { Kind: CameraKind.NoWindow } => new("Окошка нет: лицо в клипе крупно, экран целиком", Mark.Done),
        _ => new("Камеры нет: в клипе экран целиком", Mark.Done),
    };

    private static string Places(int n) => Russian.Count(n, "место", "места", "мест");
}
