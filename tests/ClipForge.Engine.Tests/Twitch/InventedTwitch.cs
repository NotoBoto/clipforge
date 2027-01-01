using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Sources;

namespace ClipForge.Engine.Tests.Twitch;

/// <summary>Twitch for a whole session, without the network: a key is always good, the answers are of what is put here. Also SRC-3.</summary>
internal sealed class InventedTwitch : IRecordingSource
{
    public sealed record Recording(string Id, string User, DateTimeOffset Began, int Seconds, string Type = "archive");

    public ConcurrentDictionary<string, string> Users { get; } = new(); // the number → the name
    public ConcurrentDictionary<string, DateTimeOffset> Live { get; } = new(); // the number of the channel → since
    public ConcurrentQueue<Recording> Recordings { get; } = new();
    public ConcurrentQueue<string> Looked { get; } = new();
    public volatile bool IsDown;

    /// <summary>SRC-3 about every recording; null: open to everybody.</summary>
    public volatile Exception? Closed;

    /// <summary>A session with this Twitch: an invented key in a folder of its own.</summary>
    public Surroundings In(Surroundings around, string secrets)
    {
        Directory.CreateDirectory(secrets);
        File.WriteAllText(Path.Combine(secrets, "twitch.json"), """{"client_id": "invented", "client_secret": "invented"}""");
        return around with { Secrets = secrets, Network = () => new Handler(this), Source = (_, _) => this };
    }

    public Task<RecordingInfo> AskAsync(string recording, CancellationToken cancel)
    {
        Looked.Enqueue(recording);
        return Closed is { } why ? Task.FromException<RecordingInfo>(why)
            : Recordings.Single(r => r.Id == recording) is var it ? Task.FromResult(new RecordingInfo(it.Began, it.Seconds, null)) : throw new InvalidOperationException();
    }

    public Task<int> VideoAsync(string recording, Quality quality, string file, CancellationToken cancel) => throw new InvalidOperationException("nothing is downloaded");

    public Task ChatAsync(string recording, string file, CancellationToken cancel) => throw new InvalidOperationException("nothing is downloaded");

    private sealed class Handler(InventedTwitch twitch) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (twitch.IsDown)
                throw new HttpRequestException("down");
            var values = request.RequestUri!.Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToLookup(p => p[0], p => p[^1]);
            object answer = request.RequestUri.AbsolutePath.Split('/')[^1] switch
            {
                "token" => new { access_token = "invented", expires_in = 5000000, token_type = "bearer" },
                "users" => Rows(twitch.Users.Where(u => values["id"].Contains(u.Key) || values["login"].Contains(u.Value)).Select(u => new { id = u.Key, login = u.Value })),
                "streams" => Rows(twitch.Live.Where(s => values["user_id"].Contains(s.Key)).Select(s => new { id = $"9{s.Key}", user_id = s.Key, title = "Прямой эфир", started_at = Time(s.Value) })),
                "videos" => Rows(twitch.Recordings.Where(v => values["id"].Contains(v.Id) || (values["user_id"].Contains(v.User) && v.Type == "archive")).Select(v => new
                {
                    id = v.Id,
                    stream_id = v.Type == "archive" ? $"8{v.Id}" : null,
                    user_id = v.User,
                    user_login = twitch.Users.GetValueOrDefault(v.User),
                    title = "Играем в настольные игры",
                    created_at = Time(v.Began),
                    type = v.Type,
                    duration = $"{v.Seconds / 3600}h{v.Seconds / 60 % 60}m{v.Seconds % 60}s",
                })),
                var other => throw new InvalidOperationException(other),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") });
        }

        private static object Rows(IEnumerable<object> rows) => new { data = rows, pagination = new { } };

        private static string Time(DateTimeOffset time) => $"{time.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}";
    }
}
