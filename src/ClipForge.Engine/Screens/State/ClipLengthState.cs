using ClipForge.Engine.Data;

namespace ClipForge.Engine.Screens.State;

/// <summary>SET-5: the common longest clip and the shortest one of every channel, watched or not; seconds.</summary>
public sealed record ClipLengthState(int Longest, IReadOnlyList<(string Channel, int Shortest)> Channels)
{
    public static ClipLengthState Read(Database database) => new(CommonSettings.Read(database.Connection).MaxLength, database.Connection.Query(
        "SELECT name, json_extract(profile, '$.min_length') FROM channels ORDER BY name", r => (r.GetString(0), r.GetInt32(1))));
}
