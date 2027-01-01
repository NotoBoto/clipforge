using ClipForge.Engine.Cameras;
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

    public override string ToString() => Aloud;
}

public enum ChannelButton { None, Watch, Unwatch, Last }

/// <summary>A message on top of the screen of a channel with its button.</summary>
/// <param name="Title">May be empty.</param>
public sealed record ChannelBox(string Title, string Text, Mark Mark, ChannelButton Button, string ButtonWords)
{
    /// <summary>CHN-8: the button to the field of CHN-1; empty: there is none.</summary>
    public string AddWords { get; init; } = "";

    public override string ToString() => Title == "" ? Text : Title;
}

/// <summary>What the screen of a channel has opened or asked.</summary>
/// <param name="Last">CHN-3; null: nothing to offer, or not known.</param>
/// <param name="Busy">That recording is being put into the queue.</param>
public sealed record ChannelOpen(bool All = false, LastOffer? Last = null, bool Busy = false);

/// <summary>The screen of a channel (CHN-3…CHN-8), and the list of them (CHN-2).</summary>
/// <param name="CameraButton">CHN-4; as the other buttons: empty: there is none.</param>
/// <param name="GiveUp">CAM-12: only while there is a draft.</param>
/// <param name="Near">CHN-5; empty: nothing to warn of.</param>
/// <param name="More">As in <see cref="Overview"/>.</param>
public sealed record ChannelPage(string Name, MarkedWords Live, Same<ChannelBox> Boxes, MarkedWords Camera, string CameraButton, string GiveUp, string Banners, string BannerButton, int MinLength, int ClipCount, string Near, string Language,
    string Donations, string DonationButton, string SelectionCard, string CaptionCard, Same<OverviewRow> Records, string More, bool Watched)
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
        var video = Newest(state, it.Name) is not null;
        var draft = it.Draft is null ? null : CameraDraft.Parse(it.Draft);
        var isLost = draft is not null && !state.Recordings.Items.Any(i => i.Row.Id == draft.Recording && HasVideo(i)); // its frames
        var banners = profile.Banners?.Values.Sum(b => b.Count) ?? 0;
        var camera = CameraOf(profile);
        return new(it.Name, LiveOf(state, it), new(Boxes()),
            camera with
            {
                Text = camera.Text + profile.Camera?.Kind switch
                {
                    null => video ? ". Без отметки клипы с этого канала не делаются." : ". Отметить можно будет, как только скачается запись: программа напомнит.",
                    CameraKind.Places => ". Если стример поменял оформление, отметьте заново: сама программа этого не заметит.",
                    _ => ".",
                } + (draft is not null ? $" Есть отметка, которую вы не сохранили.{(isLost ? $" {CameraMessage.Gone.Title}." : "")}"
                    : video || profile.Camera is null ? "" : $" {NoFrames(state.Recordings.Items.Any(i => i.Channel == it.Name && i.Row.VideoDeleted) ? CameraMessage.Gone : CameraMessage.NotYet)}"),
            },
            draft is not null ? isLost ? "" : "Продолжить отметку" : !video ? "" : profile.Camera?.Kind switch { null => "Отметить камеру", CameraKind.Places => "Изменить отметку", _ => "Изменить ответ" },
            draft is null ? "" : "Отменить изменения",
            profile.Camera is null ? "" : banners > 0
                ? $"Размыто: {Places(banners)}. Реклама на новом месте останется видна: добавьте его сами."
                : "Не отмечены: реклама на экране стримера будет видна в клипах. Отмечать не обязательно.",
            draft is not null || !video || profile.Camera is null ? "" : banners > 0 ? "Изменить баннеры" : "Отметить баннеры",
            profile.MinLength, profile.Clips, state.ClipLength is { } length ? ClipLengthBlock.Warn(length.Longest, profile.MinLength) : "",
            $"Язык речи: {(profile.Language == "ru" ? "русский" : profile.Language)}",
            profile.DonationArea is null ? "Место не отмечено, поэтому слова донатов не отличаются от речи стримера." : "Место отмечено.",
            !video ? "" : profile.DonationArea is null ? "Отметить место" : "Изменить место",
            profile.SelectionCard ?? "", profile.CaptionCard ?? "",
            Overview.Rows(records.Take(open.All ? int.MaxValue : Few).Select(r => r.Row)), Overview.More(open.All, records.Count - Few, "остальные"), it.Watched);

        IEnumerable<ChannelBox> Boxes()
        {
            if (!it.Watched)
                yield return new("Программа не следит за этим каналом: новые стримы она не заметит.",
                    state.Recordings.Items.Any(i => i.Channel == it.Name && Overview.IsTaken(i)) ? WillFinish : "", Mark.NeedsYou, ChannelButton.Watch, "Следить");
            else if (it.Gone)
                yield return new("Twitch больше не находит этот канал", "Его могли переименовать или удалить. Готовые записи и клипы на месте.", Mark.Error, ChannelButton.Unwatch, "Перестать следить за каналом") { AddWords = "Добавить под новым именем" };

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

    private static string NoFrames(CameraMessage message) => $"{message.Title}. {message.Text}";

    private static bool HasVideo(RecordingItem item) => item is { VideoBytes: not null, Row.VideoDeleted: false, LengthS: > 0 };

    /// <summary>CHN-4, CHN-5: the newest recording whose video is on the disk; null: there is none.</summary>
    public static RecordingItem? Newest(ScreenState state, string channel) =>
        state.Recordings.Items.Where(i => i.Channel == channel && HasVideo(i)).MaxBy(i => i.StartedAt ?? i.AddedAt);

    /// <summary>CHN-5: the screen of the place of the donations.</summary>
    public static string UnderDonations(RecordingItem recording, DateTimeOffset now) => (recording.StartedAt ?? recording.AddedAt).ToLocalTime() is var at
        ? $"Обведите место, где всплывает донат. Кадры взяты из записи {Russian.Day(at, now)}, {Russian.Time(at)}." : "";

    public static string WhereDonations(double at, double length) => $"Найдите в записи донат: {Russian.Place(at)} из {Russian.Place(length)}";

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
