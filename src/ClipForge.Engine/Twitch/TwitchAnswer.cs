using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClipForge.Engine.Channels;

namespace ClipForge.Engine.Twitch;

/// <param name="UserId">The number of the channel at Twitch.</param>
internal sealed record LiveStream(string Id, string UserId, string? Title, DateTimeOffset StartedAt);

/// <param name="Seconds">Grows while the stream goes on.</param>
/// <param name="UserId">The number of its channel; <paramref name="Owner"/> is the name.</param>
/// <param name="IsStream">Made by Twitch from a stream, and not by the channel itself.</param>
internal sealed record Archive(string Id, string? StreamId, string? Title, DateTimeOffset CreatedAt, double Seconds, string UserId, string? Owner, bool IsStream)
{
    public DateTimeOffset End => CreatedAt.AddSeconds(Seconds);
}

/// <summary>The answers of users, streams and videos: https://dev.twitch.tv/docs/api/reference/. One wrong row makes the whole answer unclear: "we do not know" (WATCH-7).</summary>
internal static partial class TwitchAnswer
{
    public static List<(string Id, string Login)> Users(JsonElement answer) => Rows(answer, user =>
        (Number(user, "id"), Text(user, "login") is { } login && Profile.Login().IsMatch(login.ToLowerInvariant()) ? login.ToLowerInvariant() : throw new FormatException()));

    public static List<LiveStream> Streams(JsonElement answer) => Rows(answer, stream =>
        new LiveStream(Number(stream, "id"), Number(stream, "user_id"), Text(stream, "title"), stream.GetProperty("started_at").GetDateTimeOffset()));

    public static List<Archive> Videos(JsonElement answer) => Rows(answer, video =>
        new Archive(Number(video, "id"), Text(video, "stream_id"), Text(video, "title"), video.GetProperty("created_at").GetDateTimeOffset(), Seconds(Text(video, "duration")),
            Number(video, "user_id"), Text(video, "user_login"), Text(video, "type") == "archive"));

    private static List<T> Rows<T>(JsonElement answer, Func<JsonElement, T> row)
    {
        try
        {
            return [.. answer.GetProperty("data").EnumerateArray().Select(row)];
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new TwitchException(200);
        }
    }

    private static string? Text(JsonElement row, string name) => row.GetProperty(name).GetString() is { Length: > 0 } text ? text : null;

    private static string Number(JsonElement row, string name) =>
        Text(row, name) is { } text && text.All(char.IsAsciiDigit) ? text : throw new FormatException();

    /// <summary>3h8m33s.</summary>
    private static double Seconds(string? duration)
    {
        var parts = Duration().Match(duration ?? "");
        return parts.Success ? (Part(1) * 3600) + (Part(2) * 60) + Part(3) : throw new FormatException();

        double Part(int n) => parts.Groups[n].Success ? int.Parse(parts.Groups[n].ValueSpan, CultureInfo.InvariantCulture) : 0;
    }

    [GeneratedRegex(@"\A(?=.)(?:([0-9]+)h)?(?:([0-9]+)m)?(?:([0-9]+)s)?\z")]
    private static partial Regex Duration();
}
