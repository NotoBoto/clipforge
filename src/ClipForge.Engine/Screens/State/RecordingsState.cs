using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Publishing;

namespace ClipForge.Engine.Screens.State;

/// <summary>A clip whose place in the stream is known; whether it is made says its step.</summary>
/// <param name="ClipFile">The full path; null: not on the disk.</param>
public sealed record ClipItem(Guid Id, double Start, double End, double Score, string Reason, string Caption, string? ClipFile)
{
    /// <summary>CLIP-1; null only in a state invented for a test.</summary>
    public StoredClip? Stored { get; init; }

    /// <summary>CHK-6: why the check has not ended.</summary>
    public string? CheckError { get; init; }

    /// <summary>ONCE-1: its way to TikTok; null: there was none.</summary>
    public Release? Release { get; init; }
}

/// <param name="ChannelId">Ours; the name may change (WATCH-7).</param>
/// <param name="StartedAt">When the stream began; null: not asked yet.</param>
/// <param name="LengthS">The length of the stream; null: not asked yet.</param>
public sealed record RecordingItem(RecordingRow Row, string ChannelId, string Channel, DateTimeOffset AddedAt, DateTimeOffset? StartedAt, double? LengthS)
{
    /// <summary>Null: Twitch was not asked (WIN-7).</summary>
    public string? Title { get; init; }

    /// <summary>The size of the downloaded file; null: there is none.</summary>
    public long? VideoBytes { get; init; }

    /// <summary>FILE-2, DB-8: a file under the name of the video that the base does not know, as after a return to a copy; a whole one is not downloaded again.</summary>
    public bool UnknownVideo => UnknownBytes is not null;

    /// <summary>The size of that file.</summary>
    public long? UnknownBytes { get; init; }

    /// <summary>DON-1: nothing to look for, the place is not marked.</summary>
    public bool NoDonationPlace { get; init; }

    /// <summary>CH-4: nobody has said yet where the camera is.</summary>
    public bool NoCamera { get; init; }

    /// <summary>In the order of their numbers, the deleted ones too.</summary>
    public IReadOnlyList<ClipItem> Clips { get; init; } = [];

    /// <summary>WATCH-2: its row in the table of streams, if it has one.</summary>
    public WatchedStream? Stream { get; init; }

    /// <summary>DEL-4: marked as deleted, but the file is still here.</summary>
    public bool VideoLeft => Row.VideoDeleted && VideoBytes is not null;
}

public sealed record StreamItem(WatchedStream Row, string Channel);

/// <summary>The recordings, in the order they were added. Times are local.</summary>
public sealed record RecordingsState(IReadOnlyList<RecordingItem> Items)
{
    /// <summary>All rows of the table, also of streams whose recording is in <see cref="Items"/>.</summary>
    public IReadOnlyList<StreamItem> Streams { get; init; } = [];

    /// <summary>NOTE-9: <see cref="Notices.SeenChat"/>.</summary>
    public string? SeenChat { get; init; }

    /// <summary>When it was read.</summary>
    public DateTimeOffset At { get; init; }

    /// <summary>How far the going step is, if it says so.</summary>
    public GoingStep? Going { get; init; }

    /// <summary>WIN-2: also for a moment after a pause, until the programs of the step are closed.</summary>
    public bool IsGoing => Items.Any(i => i.Row.Has(StepState.Running));

    /// <summary>DISK-1: every screen says about the limit what is true for this place on the disk.</summary>
    internal RecordingsState With(DiskState disk) =>
        this with { Items = [.. Items.Select(i => i with { Row = i.Row with { Steps = [.. i.Row.Steps.Select(s => RecordingsLimit.Now(s, disk))] } })] };

    /// <summary>One moment of the base, whatever the loop writes meanwhile.</summary>
    public static RecordingsState Read(Database database)
    {
        using var snapshot = database.Connection.BeginTransaction(deferred: true);
        var (connection, folder, zone) = (database.Connection, database.Folder, database.Clock.LocalTimeZone);
        var rows = Queue.Read(database).ToDictionary(r => r.Id);
        // shortcut: looks at every file each second; past some thousands of clips look only at those of the opened recording.
        var stored = ClipStates.Read(connection).ToDictionary(c => c.Id);
        var errors = connection.Query("SELECT clip_id, min(error) FROM checks WHERE error IS NOT NULL GROUP BY clip_id", r => (r.GetGuid(0), r.GetString(1))).ToDictionary();
        var clips = connection.Query("SELECT recording_id, id, start_s, end_s, score, reason, caption FROM clips ORDER BY rowid",
            r => (Recording: r.GetString(0), Clip: new ClipItem(r.GetGuid(1), r.GetDouble(2), r.GetDouble(3), r.GetDouble(4), r.GetString(5), r.GetString(6),
                folder.Clip(r.GetGuid(1)) is var file && File.Exists(file) ? file : null)
            { Stored = stored[r.GetGuid(1)], CheckError = errors.GetValueOrDefault(r.GetGuid(1)), Release = Releases.Of(connection, r.GetGuid(1)) })).ToLookup(c => c.Recording, c => c.Clip);
        var channels = connection.Query("SELECT id, name FROM channels", r => (r.GetString(0), r.GetString(1))).ToDictionary();
        var streams = WatchedStream.Read(connection).ConvertAll(s => new StreamItem(s with { StartedAt = Local(s.StartedAt) }, channels[s.ChannelId]));
        return new(connection.Query(
            """
            SELECT r.id, c.name, r.added_at, r.stream_started_at, r.length_s, r.title,
                json_extract(coalesce(r.profile_speech, c.profile), '$.donation_area') IS NULL,
                json_extract(coalesce(r.profile_selection, c.profile), '$.camera') IS NULL, c.id
            FROM recordings r JOIN channels c ON c.id = r.channel_id ORDER BY r.added_at, r.rowid
            """,
            r =>
            {
                var row = rows[r.GetString(0)];
                var video = new FileInfo(folder.Video(row.Id));
                return new RecordingItem(row, r.GetString(8), r.GetString(1), Local(r.GetDateTimeOffset(2)), r.Time(3) is { } start ? Local(start) : null,
                    r.IsDBNull(4) ? null : r.GetDouble(4))
                {
                    Title = r.Text(5),
                    VideoBytes = row.Steps.Single(s => s.Name == StepName.Video).OwnsFiles && video.Exists ? video.Length : null, // FILE-4
                    UnknownBytes = !row.Steps.Single(s => s.Name == StepName.Video).OwnsFiles && video.Exists ? video.Length : null,
                    NoDonationPlace = r.GetBoolean(6),
                    NoCamera = r.GetBoolean(7),
                    Clips = [.. clips[row.Id]],
                    Stream = streams.Find(s => s.Row.RecordingId == row.Id)?.Row,
                };
            }))
        {
            Streams = streams,
            SeenChat = Notices.SeenChat(connection),
            At = database.Clock.GetLocalNow(),
        };

        DateTimeOffset Local(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, zone);
    }
}
