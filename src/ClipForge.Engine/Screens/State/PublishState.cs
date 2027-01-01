using ClipForge.Engine.Data;
using ClipForge.Engine.Publishing;

namespace ClipForge.Engine.Screens.State;

/// <summary>SET-8: publishing as the base and the engine know it; the names of the accounts are only at Zernio (<see cref="PublishDesk"/>).</summary>
/// <param name="Problem">What the last look of the publisher has run into; null: nothing.</param>
/// <param name="Waiting">Clips in the queue.</param>
/// <param name="NextAt">Local time; null: nothing goes.</param>
/// <param name="Now">Local time.</param>
public sealed record PublishState(PublishSettings Settings, bool HasKey, string? Problem, int Waiting, DateTimeOffset? NextAt, DateTimeOffset Now)
{
    public static PublishState Read(Database database, Publisher publisher)
    {
        var (next, zone) = (Releases.NextAt(database), database.Clock.LocalTimeZone);
        return new(PublishSettings.Read(database.Connection), publisher.HasKey, publisher.Problem, Releases.Queue(database.Connection).Count,
            next is { } at ? TimeZoneInfo.ConvertTime(at, zone) : null, TimeZoneInfo.ConvertTime(database.Clock.GetUtcNow(), zone));
    }
}
