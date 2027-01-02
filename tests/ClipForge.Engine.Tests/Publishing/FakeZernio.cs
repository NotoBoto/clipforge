using System.Net;
using System.Text;
using System.Text.Json;
using ClipForge.Engine.Publishing;

namespace ClipForge.Engine.Tests.Publishing;

/// <summary>The service on 127.0.0.1; the answers are those of docs/stage01/16_zernio.md and 17_zernio_direct.md, with invented values.</summary>
internal sealed class FakeZernio : IDisposable
{
    public const string Key = "sk_invented-key", Address = "https://www.tiktok.com/@invented/video/1";

    private readonly HttpListener server;
    private readonly string root;
    private readonly Task work;

    public FakeZernio()
    {
        while (true)
        {
            server = new();
            server.Prefixes.Add(root = $"http://127.0.0.1:{Random.Shared.Next(20000, 48000)}/");
            try
            {
                server.Start();
                break;
            }
            catch (HttpListenerException e) when (e.ErrorCode is 32 or 183) // the port is taken
            {
            }
        }

        work = Task.Run(ServeAsync);
    }

    public ZernioAddress At => new(new(root + "v2/"), new(root + "v1/"));

    /// <summary>"POST posts": what came, in order.</summary>
    public List<(string Call, string Body, string? Once, string? Key)> Calls { get; } = [];
    public IEnumerable<(string Call, string Body, string? Once, string? Key)> Posts => Calls.Where(c => c.Call == "POST posts");

    /// <summary>What to answer instead of the usual: the status and the body; status 0 breaks the connection.</summary>
    public Dictionary<string, (int Status, string Body)> Instead { get; } = [];

    /// <summary>The leg of the post, as the next look shows it.</summary>
    public string Leg { get; set; } = $$"""{"status": "published", "platformPostUrl": "{{Address}}"}""";

    /// <summary>Called when a request has come, before the answer.</summary>
    public Action<string> OnCall { get; set; } = _ => { };

    public string? RetryAfter { get; set; }

    /// <summary>What is connected: the id, the login and the id of TikTok, which the service may leave out.</summary>
    public Dictionary<string, (string Name, string? User)> Connected { get; } = new() { ["a1"] = ("invented", null) };

    public static string Error(string code) => $$$"""{"error": {"code": "{{{code}}}", "message": "текст с именем"}}""";

    public void Dispose()
    {
        server.Close();
        work.Wait();
    }

    private async Task ServeAsync()
    {
        while (true)
        {
            HttpListenerContext call;
            try
            {
                call = await server.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            var name = $"{call.Request.HttpMethod} {call.Request.Url!.AbsolutePath.Replace("/v2/", "").Replace("/v1/", "").TrimStart('/')}";
            using var reader = new StreamReader(call.Request.InputStream);
            string body;
            try
            {
                body = await reader.ReadToEndAsync();
            }
            catch (HttpListenerException) // the program broke off
            {
                call.Response.Abort();
                continue;
            }

            Calls.Add((name, body, call.Request.Headers["Idempotency-Key"], call.Request.Headers["Authorization"]));
            OnCall(name);
            var (status, text) = Instead.TryGetValue(name, out var other) ? other
                : call.Request.Headers["Authorization"] != $"Bearer {Key}" && name != "PUT storage" ? (401, Error("unauthorized"))
                : Usual(name);
            if (status == 0)
            {
                call.Response.Abort();
                continue;
            }

            if (RetryAfter is not null)
                call.Response.Headers["Retry-After"] = RetryAfter;
            call.Response.StatusCode = status;
            await call.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text));
            call.Response.Close();
        }
    }

    private (int, string) Usual(string name) => name switch
    {
        "GET profiles" => (200, """{"data": [{"id": "p0", "effectiveContentRetention": "standard"}, {"id": "p1", "effectiveContentRetention": "none"}]}"""),
        "POST profiles" => (201, """{"id": "p2"}"""),
        "GET connect/tiktok" => (200, $$"""{"authUrl": "{{root}}login"}"""),
        "GET accounts" => (200, JsonSerializer.Serialize(new
        {
            data = Connected.Select(a => new { id = a.Key, platform = "tiktok", status = "connected", username = a.Value.Name, platformUserId = a.Value.User })
                .Append(new { id = "b1", platform = "tiktok", status = "disconnected", username = "old", platformUserId = (string?)null })
                .Append(new { id = "b2", platform = "x", status = "connected", username = "other", platformUserId = (string?)null }),
        })),
        "POST media/uploads" => (201, $$"""{"id": "u1", "uploadUrl": "{{root}}storage", "url": "{{root}}file.mp4"}"""),
        "PUT storage" => (200, ""),
        "POST media/uploads/u1/complete" => (200, $$"""{"id": "u1", "url": "{{root}}file.mp4"}"""),
        "POST posts/validations" => (200, """{"valid": true, "issues": [], "destinations": [{"platform": "tiktok", "tiktokDirectPost": {"canPublish": true, "reason": "Account can publish now."}}]}"""),
        "POST posts" => (202, """{"id": "post1", "status": "scheduled", "platforms": [{"status": "pending", "deferral": null, "hold": null}]}"""),
        "GET posts/post1" => (200, $$"""{"id": "post1", "status": "publishing", "platforms": [{{Leg}}]}"""),
        "DELETE posts/post1" => (200, """{"id": "post1", "deleted": true}"""),
        _ => (500, JsonSerializer.Serialize(name)),
    };
}
