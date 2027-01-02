using ClipForge.Engine.Data;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>NOTE-1, NOTE-5: reads the state for the window and sounds when it has a matter the user has not been told about. One call at a time, not on the thread of the window.</summary>
/// <param name="change">Null: it was not saved.</param>
/// <param name="sound">Does not wait.</param>
public sealed class Attention(Func<ScreenState> read, Func<Func<Database, HashSet<string>>, HashSet<string>?> change, Action sound, TimeProvider clock)
{
    private static readonly TimeSpan OneSound = TimeSpan.FromSeconds(10);

    private readonly Dictionary<string, object?> lists = []; // by matter: the accounts that were known when it was first seen
    private HashSet<string>? told;
    private long? soundedAt;

    public ScreenState Look()
    {
        var state = read();
        if (state.Disk is null) // could not be read: what is seen is not what there is
            return state;
        told ??= change(d => Notices.Read(d.Connection));
        if (told is null)
            return state;
        if (state.Publish is { } publish)
            state = state with { Publish = publish with { Told = StillTold(state.Accounts) } };
        var affairs = Affairs.Of(state, null, out _).FindAll(a => a.Stops);
        var now = affairs.SelectMany(a => a.Matters).ToHashSet();
        var isNew = affairs.Exists(a => a.Matters.GroupBy(Affairs.Together).Any(one => !one.Any(told.Contains)));
        now.UnionWith(told.Where(m => IsNotKnown(m, state)));
        now.UnionWith(StandingClips.Count(state));
        if (now.SetEquals(told))
            return state;
        told = now; // even if it is not saved: one sound now, one more after a restart
        change(d => d.Write(t =>
        {
            Notices.Write(t, now);
            return now;
        }));
        if (isNew && state.Sound == true && (soundedAt is not { } at || clock.GetElapsedTime(at) >= OneSound))
        {
            soundedAt = clock.GetTimestamp();
            sound();
        }

        return state;
    }

    /// <summary>SET-4.</summary>
    public static Func<Database, Saved> Save(bool sound) => database => database.Write(transaction =>
    {
        CommonSettings.Change(transaction, database.Clock, s => s with { Sound = sound });
        return new Saved(sound ? 1 : 0, null, "");
    });

    /// <summary>NOTE-10: without what a newer answer of Zernio has shown to be over.</summary>
    private HashSet<string> StillTold(IReadOnlyList<Publishing.TikTokAccount>? accounts)
    {
        foreach (var gone in lists.Keys.Except(told!).ToList())
            lists.Remove(gone);
        return [.. told!.Where(m => lists.TryAdd(m, accounts) || ReferenceEquals(lists[m], accounts) || !PublishAffairs.IsOver(m, accounts))];
    }

    /// <summary>After a start Twitch has not answered yet, and a step is on its way to the same check: such a matter is not gone, and must not be new again later.</summary>
    private static bool IsNotKnown(string matter, ScreenState state) =>
        matter == Affairs.Key ? state.Key is null or { File: KeyFile.NotChecked } or { Check: not CheckResult.Good }
        : matter.StartsWith(Affairs.LostChannel, StringComparison.Ordinal) ? state.Channels is null : Affairs.IsAskedAgain(matter, state.Recordings);
}
