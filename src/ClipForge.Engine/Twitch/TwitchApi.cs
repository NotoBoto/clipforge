using System.Globalization;
using System.Net;
using System.Text.Json;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Twitch;

/// <summary>Twitch gave no useful answer. No text of the answer and nothing of the request is here (rule 10).</summary>
/// <param name="status">Null: no answer at all.</param>
/// <param name="refused">SET-6: a clear "wrong key or secret"; everything else is a failure, and the key may be good.</param>
public sealed class TwitchException(int? status, bool refused = false, Exception? inner = null)
    : Exception($"Twitch: {status?.ToString(CultureInfo.InvariantCulture) ?? "no answer"}", inner)
{
    public int? Status => status;
    public bool Refused => refused;

    /// <summary>OVR-1. The inner error is that of the network.</summary>
    public CheckResult Check { get; init; } = inner is null ? CheckResult.Failed : CheckResult.NoConnection;
}

/// <summary>
/// The requests to the official API: https://dev.twitch.tv/docs/api/guide/. One request, one answer: the pause before
/// a repeat is with the caller, and after a limit nothing is sent until Twitch allows it (rule 3).
/// </summary>
internal sealed class TwitchApi(HttpMessageHandler handler, TimeProvider clock) : IDisposable
{
    private static readonly Uri Login = new("https://id.twitch.tv/oauth2/token"), Api = new("https://api.twitch.tv/helix/");
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1); // the bucket of Twitch is refilled in a minute

    private readonly HttpClient http = new(handler) { Timeout = TimeSpan.FromSeconds(30) };
    // Not by the clock of the PC, which may be wrong or be set. This time goes on while Windows sleeps, as the limit does.
    private long limitedAt;
    private TimeSpan limit;

    /// <summary>A redirect would carry the key to another address.</summary>
    public static HttpMessageHandler Network() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };

    public async Task<string> TokenAsync(TwitchKey key, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Login)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = key.ClientId,
                ["client_secret"] = key.ClientSecret,
                ["grant_type"] = "client_credentials",
            }),
        };
        var answer = await SendAsync(request, cancel);
        return Text(answer, "access_token") is { Length: > 0 } token ? token : throw new TwitchException(200);
    }

    /// <param name="path">For example <c>streams?user_id=1</c>.</param>
    public async Task<JsonElement> GetAsync(TwitchKey key, string token, string path, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Api, path));
        // Without validation: its error would hold the value.
        request.Headers.TryAddWithoutValidation("Client-Id", key.ClientId);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        return await SendAsync(request, cancel);
    }

    public void Dispose() => http.Dispose();

    private static string? Text(JsonElement of, string name) =>
        of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        if (clock.GetElapsedTime(limitedAt) < limit)
            throw new TwitchException(429);
        try
        {
            using var answer = await http.SendAsync(request, cancel);
            KeepLimit(answer);
            var status = (int)answer.StatusCode;
            JsonElement body;
            try
            {
                using var parsed = JsonDocument.Parse(await answer.Content.ReadAsStreamAsync(cancel));
                body = parsed.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new TwitchException(status);
            }

            if (answer.IsSuccessStatusCode && body.ValueKind == JsonValueKind.Object)
                return body;
            // "invalid client" (400), "invalid client secret" (403): not in the documentation and not seen by us.
            throw new TwitchException(status, refused: request.RequestUri == Login && status is 400 or 401 or 403
                && Text(body, "message")?.StartsWith("invalid client", StringComparison.OrdinalIgnoreCase) == true);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !cancel.IsCancellationRequested)
        {
            throw new TwitchException(null, inner: e);
        }
    }

    private void KeepLimit(HttpResponseMessage answer)
    {
        if (answer.StatusCode != HttpStatusCode.TooManyRequests && Number("Ratelimit-Remaining") != 0)
            return;
        limitedAt = clock.GetTimestamp();
        limit = Number("Ratelimit-Reset") - answer.Headers.Date?.ToUnixTimeSeconds() is { } wait and > 0 ? TimeSpan.FromSeconds(Math.Min(wait, 120)) : Minute;

        long? Number(string name) => answer.Headers.TryGetValues(name, out var values)
            && long.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
    }
}
