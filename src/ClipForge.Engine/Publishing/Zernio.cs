using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClipForge.Engine.Publishing;

/// <summary>The service gave no useful answer. Nothing of the answer or the request is here (rule 10), only its short code.</summary>
/// <param name="status">Null: no answer at all.</param>
internal sealed class ZernioException(int? status, string? code = null, TimeSpan? wait = null, Exception? inner = null, bool isOfAccount = false)
    : Exception($"Zernio: {status?.ToString(CultureInfo.InvariantCulture) ?? "no answer"} {code}".TrimEnd(), inner)
{
    /// <summary>For the user.</summary>
    public string Short => $"{status} {code}".TrimEnd();

    /// <summary>By the documentation: the free plan of the service has no room. Never seen live.</summary>
    public bool IsAboutThePlan => status == 402 || code is "usage_limit_reached" or "profile_over_limit" or "platform_account_limit";

    public int? Status => status;
    public string? Code => code;

    /// <summary>Rule 3: how long the service asked to wait.</summary>
    public TimeSpan? Wait => wait;

    /// <summary>The service said that the limit is that of the account. Whatever else it says, or nothing, may be that of the key.</summary>
    public bool IsOfAccount => isOfAccount;
}

/// <summary>Where the service is: a test gives its own on 127.0.0.1.</summary>
/// <param name="Old">The old API only gives the link with the right to post and nothing more (docs/stage01/16_zernio.md, 16.1).</param>
public sealed record ZernioAddress(Uri Api, Uri Old)
{
    public static ZernioAddress Real { get; } = new(new("https://api.zernio.com/v2/"), new("https://zernio.com/api/v1/"));
}

public sealed record TikTokAccount(string Id, string Name)
{
    /// <summary>ACC-7: what TikTok itself knows it by; null: the service did not say.</summary>
    internal string? User { get; init; }

    /// <summary>The access has run out.</summary>
    internal bool NeedsLogin { get; init; }
}

/// <summary>The calls checked live in docs/stage01/16_zernio.md and 17_zernio_direct.md. One call — one attempt.</summary>
internal sealed partial class Zernio(HttpClient http, ZernioAddress address, string key) : IRecipient
{
    public const string MorePages = "more_pages",
        Plan = "Не хватает тарифа Zernio: на бесплатном — до двух аккаунтов TikTok. Программа сама ничего не оплачивает";
    private const string NotJson = "not_json";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30), UploadLimit = TimeSpan.FromMinutes(10);

    /// <summary>Rule 3: 429 without Retry-After.</summary>
    internal static readonly TimeSpan WaitUnsaid = TimeSpan.FromMinutes(1);

    /// <summary>A profile that keeps nothing (decision of 24.12.2026), null: there is none. Also the check of the key.</summary>
    public async Task<string?> ProfileAsync(CancellationToken cancel)
    {
        var answer = await CallAsync(HttpMethod.Get, "profiles", null, null, cancel);
        return Items(answer, "data").Where(p => Text(p, "effectiveContentRetention") == "none").Select(Id).FirstOrDefault() ?? (HasMore(answer) ? throw new ZernioException(200, MorePages) : null);
    }

    public async Task<string> NewProfileAsync(CancellationToken cancel) =>
        Id(await CallAsync(HttpMethod.Post, "profiles", new { name = "ClipForge", contentRetention = "none" }, Guid.NewGuid(), cancel));

    /// <summary>The page where the user lets the service in, with the right to post only.</summary>
    public async Task<Uri> LinkAsync(string profile, CancellationToken cancel) => Address(Text(await SendAsync(
        new(HttpMethod.Get, new Uri(address.Old, $"connect/tiktok?profileId={profile}&scopes=posting")), Limit, cancel), "authUrl"));

    public async Task<List<TikTokAccount>> AccountsAsync(string profile, CancellationToken cancel)
    {
        var answer = await CallAsync(HttpMethod.Get, $"accounts?profileId={profile}", null, null, cancel);
        return HasMore(answer) ? throw new ZernioException(200, MorePages) : [.. Items(answer, "data")
            .Where(a => Text(a, "platform") == "tiktok" && Text(a, "status") == "connected").Select(a => new TikTokAccount(Id(a), Text(a, "username") ?? "")
            {
                User = Text(a, "platformUserId") is { } user && !string.IsNullOrWhiteSpace(user) ? user : null,
                NeedsLogin = Field(a, "needsReconnection") is { ValueKind: JsonValueKind.True },
            })];
    }

    public async Task<Prepared> PrepareAsync(Stream video, string account, string text, CancellationToken cancel)
    {
        var upload = await CallAsync(HttpMethod.Post, "media/uploads", new { filename = "video.mp4", contentType = "video/mp4", size = video.Length }, Guid.NewGuid(), cancel);
        var put = new HttpRequestMessage(HttpMethod.Put, Address(Text(upload, "uploadUrl"))) { Content = new StreamContent(video) };
        put.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        await SendAsync(put, UploadLimit, cancel, isOurs: false); // another host: no key goes there
        var done = await CallAsync(HttpMethod.Post, $"media/uploads/{Id(upload)}/complete", null, Guid.NewGuid(), cancel);
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            content = text,
            mediaItems = new[] { new { type = "video", url = Address(Text(done, "url") ?? Text(upload, "url")).AbsoluteUri } },
            platforms = new[]
            {
                new
                {
                    platform = "tiktok",
                    accountId = account,
                    // Decisions of 24.12.2026 and 01.01.2027: seen by everyone; comments, duets and stitches on; the consent is given once.
                    platformOptions = new
                    {
                        draft = false,
                        privacyLevel = "PUBLIC_TO_EVERYONE",
                        allowComment = true,
                        allowDuet = true,
                        allowStitch = true,
                        contentPreviewConfirmed = true,
                        expressConsentGiven = true,
                    },
                },
            },
            publishNow = true,
        });
        var check = await CallAsync(HttpMethod.Post, "posts/validations", body, null, cancel);
        if (Field(check, "valid") is { ValueKind: JsonValueKind.False })
            return new(body, $"Сервис не принял клип ({Codes(check, "issues")})");
        // Anything unclear stops, as in check 17: it is asked again later. No warning was ever seen in the probes, so none is known to be harmless.
        return Field(check, "valid") is { ValueKind: JsonValueKind.True } && Field(check, "issues") is { ValueKind: JsonValueKind.Array } && Items(check, "destinations") is [var one] && Text(one, "platform") == "tiktok"
            && Field(one, "tiktokDirectPost") is { } direct && Field(direct, "canPublish") is { ValueKind: JsonValueKind.True }
            && Text(direct, "reason") is { } reason && !string.IsNullOrWhiteSpace(reason) && !reason.Contains("draft", StringComparison.OrdinalIgnoreCase)
            ? new(body, null, Items(check, "issues").Count > 0 ? Codes(check, "issues") : null)
            : throw new ZernioException(200, "cannot_publish_now");
    }

    public async Task<Outcome> SendAsync(Guid release, Prepared prepared)
    {
        JsonElement answer;
        try
        {
            // Not cancelled by the exit: a broken call would leave the outcome unknown.
            answer = await CallAsync(HttpMethod.Post, "posts", prepared.Body, release, CancellationToken.None);
        }
        catch (ZernioException e)
        {
            var wait = e.Wait ?? (e.Status == 429 ? WaitUnsaid : null);
            var stops = e.Status is 401 or 402 or 403 or 404 or 429;
            // What is not JSON was not said by the service itself. 409: the same was sent already, or is being sent.
            return (stops || e.Status is 400 or 422) && e.Code != NotJson
                ? new(Progress.NotOut, Reason: $"Сервис не принял клип ({e.Short})" + (e.IsAboutThePlan ? $". {Plan}" : ""), Stops: stops, StopsAll: e.Status is 401 or 402, Wait: wait, IsWaitOfAccount: e.IsOfAccount || e.Status != 429)
                : new(Progress.Unknown, Reason: e.Status is null ? "Сервис не ответил, неясно, вышел ли клип" : $"Ответ сервиса непонятен ({e.Short}), неясно, вышел ли клип", Stops: stops, StopsAll: e.Status is 401 or 402, Wait: wait, IsWaitOfAccount: e.IsOfAccount || e.Status != 429);
        }

        return Text(answer, "id") is { } post && Plain().IsMatch(post)
            ? See(answer) with { Post = post, Reason = Items(answer, "warnings").Count > 0 ? $"Сервис принял клип с предупреждением ({Codes(answer, "warnings")})" : null }
            : new(Progress.Unknown, Reason: "Сервис не назвал номер публикации, неясно, вышел ли клип");
    }

    public async Task<Outcome> LookAsync(string post, CancellationToken cancel)
    {
        try
        {
            return See(await CallAsync(HttpMethod.Get, $"posts/{post}", null, null, cancel));
        }
        catch (ZernioException e) when (e.Status == 404)
        {
            return new(Progress.Unknown, Reason: "Сервис не помнит эту публикацию, неясно, вышел ли клип");
        }
    }

    public async Task<bool> CancelAsync(string post, CancellationToken cancel)
    {
        try
        {
            await CallAsync(HttpMethod.Delete, $"posts/{post}", null, Guid.NewGuid(), cancel);
            return true;
        }
        catch (ZernioException e) when (e.Status is >= 400 and < 500 and not (401 or 429))
        {
            return false; // it will not stop it; the user is told that the clip may have gone anyway
        }
    }

    private static Outcome See(JsonElement post)
    {
        var legs = Items(post, "platforms");
        if (legs is [var leg] && Text(leg, "status") == "published")
            return new(Progress.Out, Url: Text(leg, "platformPostUrl") is { } url && Seen().IsMatch(url) ? url : null);
        // "failed" does not prove that there is no video (decision of 25.12.2026).
        if (legs.Append(post).Any(l => Text(l, "status") is "failed" or "cancelled"))
            return new(Progress.Unknown, Reason: "Сервис сообщил об ошибке, но клип мог выйти");
        return new(legs.Any(l => Field(l, "deferral") is not null || Field(l, "hold") is not null) ? Progress.Postponed : Progress.Going);
    }

    private Task<JsonElement> CallAsync(HttpMethod method, string path, object? body, Guid? once, CancellationToken cancel)
    {
        var request = new HttpRequestMessage(method, new Uri(address.Api, path));
        if (once is { } id)
            request.Headers.Add("Idempotency-Key", id.ToString());
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body as byte[] ?? JsonSerializer.SerializeToUtf8Bytes(body));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        return SendAsync(request, Limit, cancel);
    }

    /// <param name="isOurs">False: the storage of files, which gets no key and whose answer is not read.</param>
    private async Task<JsonElement> SendAsync(HttpRequestMessage request, TimeSpan limit, CancellationToken cancel, bool isOurs = true)
    {
        using var own = request;
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        both.CancelAfter(limit);
        if (isOurs) // without validation: its error would hold the value
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
        try
        {
            using var answer = await http.SendAsync(request, both.Token);
            var status = (int)answer.StatusCode;
            var wait = answer.Headers.RetryAfter?.Delta ?? (answer.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow);
            JsonElement body = default;
            try
            {
                if (isOurs)
                    body = JsonSerializer.Deserialize<JsonElement>(await answer.Content.ReadAsByteArrayAsync(both.Token));
            }
            catch (JsonException)
            {
                throw new ZernioException(status, NotJson, wait);
            }

            return answer.IsSuccessStatusCode ? body
                : throw new ZernioException(status, Field(body, "error") is { } error ? Code(Text(error, "code")) : null, wait,
                    isOfAccount: Field(body, "error") is { } why && Field(why, "details") is { } details && string.Equals(Text(details, "scope"), "account", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !cancel.IsCancellationRequested)
        {
            throw new ZernioException(null, inner: e);
        }
    }

    /// <summary>Never another scheme than that of the service itself, which is https.</summary>
    private Uri Address(string? text) => Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == address.Api.Scheme ? uri : throw new ZernioException(200, "no_address");

    /// <summary>It becomes a part of an address.</summary>
    private static string Id(JsonElement of) => Text(of, "id") is { } id && Plain().IsMatch(id) ? id : throw new ZernioException(200, "no_id");

    private static JsonElement? Field(JsonElement of, string name) =>
        of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var field) && field.ValueKind != JsonValueKind.Null ? field : null;

    private static string? Text(JsonElement of, string name) => Field(of, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    private static List<JsonElement> Items(JsonElement of, string name) => Field(of, name) is { ValueKind: JsonValueKind.Array } field ? [.. field.EnumerateArray()] : [];

    private static bool HasMore(JsonElement answer) => Field(answer, "pagination") is { } page && Field(page, "hasMore") is { ValueKind: JsonValueKind.True };

    private static string Codes(JsonElement of, string name) => string.Join(", ", Items(of, name).Select(i => Code(Text(i, "code"))));

    /// <summary>It is shown and logged, so only a short word may be there.</summary>
    private static string Code(string? code) => code is { Length: <= 60 } && Plain().IsMatch(code) ? code : "?";

    [GeneratedRegex(@"\A[A-Za-z0-9_-]+\z")]
    private static partial Regex Plain();

    [GeneratedRegex(@"\Ahttps://(www\.)?tiktok\.com/[^\s""]+\z")]
    private static partial Regex Seen();
}
