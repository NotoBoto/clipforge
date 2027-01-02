using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Publishing;

namespace ClipForge.Engine.Screens.State;

/// <param name="Account">Where its clips go; null: nowhere.</param>
/// <param name="Waiting">Its clips in the queue.</param>
public sealed record StreamerState(string Id, string Name, string? Account, int Waiting);

/// <param name="Problem">What the last look of the publisher has run into with this account only; null: nothing.</param>
/// <param name="Waiting">Clips in its queue.</param>
/// <param name="NextAt">Local time; null: nothing goes.</param>
public sealed record AccountState(PublishSettings Settings, string? Problem = null, int Waiting = 0, DateTimeOffset? NextAt = null)
{
    /// <summary>When a clip was last sent there, as in the base, without one that is being sent now; null: never.</summary>
    public string? LastSent { get; init; }

    /// <summary>The first one of the queue may go now: neither the hours, nor the gap, nor the limit holds it. What the service asked to wait for does not count.</summary>
    public bool IsDue { get; init; }

    /// <summary>When the oldest clip of the queue was put there; null: the queue is empty.</summary>
    public DateTimeOffset? OldestAskedAt { get; init; }

    /// <summary>A clip that stood before all of the queue was taken out of it, and the publisher may still speak of it: it tries the next one within <see cref="Publisher.AfterFailure"/>.</summary>
    public bool HasFirstLeft { get; init; }

    /// <summary>Since when the oldest of the clips that the service is still asked about waits for the answer; null: none is asked about.</summary>
    public DateTimeOffset? AskedSince { get; init; }
}

/// <summary>SET-8: publishing as the base and the engine know it; the names of the accounts are only at Zernio (<see cref="PublishDesk"/>).</summary>
/// <param name="Problem">What stands in the way of all the accounts; null: nothing.</param>
/// <param name="Now">Local time.</param>
public sealed record PublishState(PublishCommon Common, bool HasKey, string? Problem, IReadOnlyList<StreamerState> Streamers, IReadOnlyList<AccountState> Accounts, DateTimeOffset Now)
{
    /// <summary>What to do without <see cref="HasKeyFolder"/>.</summary>
    public const string NoFolder = "Сам ключ программа не трогала. Проверьте переменную Windows CLIPFORGE_SECRETS и папку, которую она называет, и запустите ClipForge заново.";

    /// <summary>False: the key cannot be looked for, and it must not be said that there is none.</summary>
    public bool HasKeyFolder { get; init; } = true;

    /// <summary>NOTE-10: the matters the user has been told about; <see cref="Attention"/> puts them here.</summary>
    public IReadOnlySet<string> Told { get; init; } = new HashSet<string>();

    /// <summary>NOTE-10: for so long the address of a clip is waited for (TIME-4), and a refusal may be about that only.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromHours(1);

    /// <param name="known">The connected accounts, if they are known: a new one has no row in the base yet.</param>
    public static PublishState Read(Database database, Publisher publisher, IReadOnlyList<TikTokAccount>? known)
    {
        var (connection, zone) = (database.Connection, database.Clock.LocalTimeZone);
        var queue = Releases.Queue(connection, null);
        var streamers = WatchedChannel.Read(connection).ConvertAll(c => new StreamerState(c.Id, c.Name, PublishSettings.AccountOf(connection, c.Id), queue.Count(r => r.Channel == c.Id)));
        // Also one that publishes and is known to nobody: it must be possible to turn it off.
        var ids = (known ?? []).Select(a => a.Id).Concat(streamers.Select(s => s.Account).OfType<string>()).Concat(PublishSettings.All(connection).Where(s => s.On).Select(s => s.Account)).Distinct();
        return new(PublishCommon.Read(connection), publisher.HasKey, publisher.Problem, streamers,
            [.. ids.Select(id => new AccountState(PublishSettings.Read(connection, id), publisher.ProblemOf(id), queue.Count(r => r.Account == id),
                Releases.NextAt(database, id) is { } at ? TimeZoneInfo.ConvertTime(at, zone) : null)
            {
                LastSent = connection.Scalar<string>("SELECT max(sent_at) FROM releases WHERE account = $id AND state <> 'Sending'", ("$id", id)),
                IsDue = Releases.NextAt(database, id, database.Clock.GetUtcNow()) <= database.Clock.GetUtcNow(),
                OldestAskedAt = Releases.Read(connection, "account = $id AND state IN ('Queued', 'Sending')", ("$id", id)).Min(r => (DateTimeOffset?)r.AskedAt),
                HasFirstLeft = connection.Scalar<long>(
                    """
                    SELECT count(*) FROM journal WHERE event = 'ReleaseWithdrawn' AND at > $since AND json_extract(details, '$.release.Account') = $id
                        AND julianday(json_extract(details, '$.release.ChangedAt')) <= (SELECT min(julianday(asked_at)) FROM releases WHERE account = $id AND state IN ('Queued', 'Sending'))
                    """, ("$id", id), ("$since", Database.Stamp(database.Clock.GetUtcNow() - Publisher.AfterFailure))) > 0,
                AskedSince = Releases.Read(connection, "account = $id AND (state = 'Sent' OR state = 'Out' AND url IS NULL AND post_id IS NOT NULL AND changed_at > $since)",
                    ("$id", id), ("$since", Database.Stamp(database.Clock.GetUtcNow() - Patience))).Min(r => (DateTimeOffset?)r.ChangedAt),
            })],
            TimeZoneInfo.ConvertTime(database.Clock.GetUtcNow(), zone))
        { HasKeyFolder = publisher.HasKeyFolder };
    }
}
