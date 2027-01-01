using System.Net;
using System.Text.Json;
using ClipForge.Engine.Twitch;

namespace ClipForge.Engine.Tests.Twitch;

/// <summary>An imitation of the API that knows some invented names; nobody is live and there are no recordings. Nothing goes to the network.</summary>
internal sealed class FakeTwitch : HttpMessageHandler
{
    public const string NoConnection = "net_svyazi", Failure = "sboy_twitch";
    public static readonly string[] Names = ["primer_studio", "kofe_i_kod", "lampovo_live"];

    /// <summary>The answers, one by one; null: the ordinary ones.</summary>
    public Func<string, HttpResponseMessage?> Answer { get; init; } = _ => null;

    /// <summary>A folder with the copy of an invented key, as after the first start of the program.</summary>
    public static string Secrets(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "secrets")).FullName;
        new KeyFiles(folder).Save(new("invented", "invented"));
        return folder;
    }

    public static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(JsonSerializer.Serialize(body)) };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        var address = request.RequestUri!.AbsoluteUri;
        if (Answer(address) is { } other)
            return Task.FromResult(other);
        if (address.Contains("/oauth2/", StringComparison.Ordinal))
            return Task.FromResult(Json(new { access_token = "invented" }));
        if (address.Contains(NoConnection, StringComparison.Ordinal))
            throw new HttpRequestException("no network");
        if (address.Contains(Failure, StringComparison.Ordinal))
            return Task.FromResult(Json(new { }, HttpStatusCode.ServiceUnavailable));
        var asked = request.RequestUri.Query.TrimStart('?').Split('&');
        return Task.FromResult(Json(new
        {
            data = Names.Select((login, n) => new { id = $"{n + 1}", login })
                .Where(u => address.Contains("/users?", StringComparison.Ordinal) && (asked.Contains($"login={u.login}") || asked.Contains($"id={u.id}"))),
        }));
    }
}
