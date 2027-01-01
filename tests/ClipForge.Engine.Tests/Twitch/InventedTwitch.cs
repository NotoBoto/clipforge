using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Sources;
using ClipForge.Engine.Twitch;

namespace ClipForge.Engine.Tests.Twitch;

/// <summary>Twitch for a whole session, without the network: a key is always good, the answers are of what is put here. Also SRC-3.</summary>
internal sealed class InventedTwitch : IRecordingSource
{
    public sealed record Recording(string Id, string User, DateTimeOffset Began, int Seconds, string Type = "archive", string? Stream = null);

    public ConcurrentDictionary<string, string> Users { get; } = new(); // the number → the name
    public ConcurrentDictionary<string, DateTimeOffset> Live { get; } = new(); // the number of the channel → since
    public ConcurrentQueue<Recording> Recordings { get; } = new();
    public ConcurrentQueue<string> Looked { get; } = new();
    public volatile bool IsDown;

    /// <summary>SRC-3 about every recording; null: open to everybody.</summary>
    public volatile Exception? Closed;

    public const string NoConnection = "net_svyazi", Failure = "sboy_twitch";

    /// <summary>By the address; null: the ordinary answer.</summary>
    public Func<string, HttpResponseMessage?> Answer { get; init; } = _ => null;

    /// <summary>Some channels; the names of two more spoil the answer.</summary>
    public static InventedTwitch Some()
    {
        InventedTwitch twitch = new()
        {
            Users = { ["1"] = "primer_studio", ["2"] = "kofe_i_kod", ["3"] = "lampovo_live" },
            Answer = address => address.EndsWith(NoConnection, StringComparison.Ordinal) ? throw new HttpRequestException("no network")
                : address.EndsWith(Failure, StringComparison.Ordinal) ? new(HttpStatusCode.ServiceUnavailable) : null,
        };
        twitch.Recordings.Enqueue(new("2000000001", "2", DateTimeOffset.UtcNow.AddDays(-2), 15000));
        return twitch;
    }

    /// <summary>A session with this Twitch: the copy of an invented key in a folder of its own, as after the first start.</summary>
    public Surroundings In(Surroundings around, string secrets)
    {
        Directory.CreateDirectory(secrets);
        new KeyFiles(secrets).Save(new("invented", "invented"));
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
            if (twitch.Answer(request.RequestUri!.AbsoluteUri) is { } other)
                return Task.FromResult(other);
            var values = request.RequestUri!.Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToLookup(p => p[0], p => p[^1]);
            object answer = request.RequestUri.AbsolutePath.Split('/')[^1] switch
            {
                "token" => new { access_token = "invented", expires_in = 5000000, token_type = "bearer" },
                "users" => Rows(twitch.Users.Where(u => values["id"].Contains(u.Key) || values["login"].Contains(u.Value)).Select(u => new { id = u.Key, login = u.Value })),
                "streams" => Rows(twitch.Live.Where(s => values["user_id"].Contains(s.Key)).Select(s => new { id = $"9{s.Key}", user_id = s.Key, title = "Прямой эфир", started_at = Time(s.Value) })),
                "videos" => Rows(twitch.Recordings.Where(v => values["id"].Contains(v.Id) || (values["user_id"].Contains(v.User) && v.Type == "archive")).Select(v => new
                {
                    id = v.Id,
                    stream_id = v.Type == "archive" ? v.Stream ?? $"8{v.Id}" : null,
                    user_id = v.User,
                    user_login = twitch.Users.GetValueOrDefault(v.User),
                    title = "Играем в настольные игры",
                    created_at = Time(v.Began),
                    type = v.Type,
                    duration = $"{v.Seconds / 3600}h{v.Seconds / 60 % 60}m{v.Seconds % 60}s",
                })),
                var what => throw new InvalidOperationException(what),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") });
        }

        private static object Rows(IEnumerable<object> rows) => new { data = rows, pagination = new { } };

        private static string Time(DateTimeOffset time) => $"{time.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}";
    }
}
