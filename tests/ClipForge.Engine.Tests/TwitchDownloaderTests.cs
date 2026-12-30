using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TwitchDownloaderCore;
using TwitchDownloaderCore.Models;
using TwitchDownloaderCore.Options;

namespace ClipForge.Engine.Tests;

/// <summary>SRC-2: what our copy of TwitchDownloader no longer does.</summary>
[TestClass]
[DoNotParallelize] // the tests share the stub and its list of requests
public class TwitchDownloaderTests
{
    // Stays for the whole run: a client remembers the proxy it started with.
    private static readonly RefusingProxy Proxy = new();

    [ClassInitialize]
    public static void NoNetwork(TestContext _) => HttpClient.DefaultProxy = Proxy;

    [TestInitialize]
    public void Reset() => Proxy.Requests.Clear();

    [TestMethod]
    public void Src2_UnavailableQualitiesAreNotAdded()
    {
        const string unavailable = """
            [{"STABLE-VARIANT-ID":"1440p60","IVS_NAME":"1440p60","BANDWIDTH":9000000,"CODECS":"avc1.640032,mp4a.40.2","RESOLUTION":"2560x1440","FRAME-RATE":60.0,"IVS-VARIANT-SOURCE":"transcode","IVS-GROUPS":["1440p60"]}]
            """;
        var playlist = $"""
            #EXTM3U
            #EXT-X-SESSION-DATA:DATA-ID="com.amazon.ivs.unavailable-media",VALUE="{Convert.ToBase64String(Encoding.UTF8.GetBytes(unavailable))}"
            #EXT-X-STREAM-INF:BANDWIDTH=6000000,CODECS="avc1.64002A,mp4a.40.2",RESOLUTION=1920x1080,FRAME-RATE=60.000,STABLE-VARIANT-ID="1080p60",IVS-NAME="1080p60",IVS-VARIANT-SOURCE="source"
            https://video.invalid/abc/chunked/index-dvr.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=3000000,CODECS="avc1.4D401F,mp4a.40.2",RESOLUTION=1280x720,FRAME-RATE=60.000,STABLE-VARIANT-ID="720p60",IVS-NAME="720p60",IVS-VARIANT-SOURCE="transcode"
            https://video.invalid/abc/720p60/index-dvr.m3u8
            """;

        var qualities = VideoQualities.FromM3U8(M3U8.Parse(playlist));

        CollectionAssert.AreEqual(new[] { "1080p60", "720p60" }, qualities.Qualities.Select(x => x.Name).ToArray());
        Assert.AreEqual("1080p60", qualities.BestQuality()?.Name);
    }

    [TestMethod]
    public async Task Src2_MutedPlaylistErrorIsOneRequestAndFailure()
    {
        const string url = "http://video.invalid/abc/720p60/index-muted-ABC123.m3u8";
        var downloader = new VideoDownloader(new VideoDownloadOptions { TempFolder = Path.GetTempPath() }, StubTaskProgress.Instance);
        // The public way in needs Twitch's GraphQL answers first; this is the step that used to retry.
        var fetch = typeof(VideoDownloader).GetMethod("GetVideoPlaylist", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => (Task)fetch.Invoke(downloader, [url, CancellationToken.None])!);

        Assert.AreEqual(HttpStatusCode.Forbidden, error.StatusCode);
        CollectionAssert.AreEqual(new[] { $"GET {url}" }, Proxy.Requests.ToArray());
    }

    [TestMethod]
    public async Task Src2_TlsErrorIsOneRequestAndFailure()
    {
        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => TwitchHelper.GetVideoPlaylist(1, "token", "sig"));

        Assert.IsInstanceOfType<AuthenticationException>(error.InnerException);
        Assert.Contains("TwitchHelper.GetVideoPlaylist(", error.ToString()); // SRC-3: by this the engine knows which request was refused
        CollectionAssert.AreEqual(new[] { "CONNECT usher.ttvnw.net:443" }, Proxy.Requests.ToArray());
    }

    [TestMethod]
    [DataRow("include_unavailable")]
    [DataRow("twitch-downloader-proxy")]
    [DataRow("Xabe")]
    public void Src2_SourcesDoNotMention(string removed)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "ClipForge.slnx")))
            root = root.Parent!;

        string[] kinds = [".cs", ".csproj", ".md", ".txt", ".resx"];
        var sources = new DirectoryInfo(Path.Combine(root.FullName, "third_party", "TwitchDownloader"))
            .EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(x => kinds.Contains(x.Extension))
            .Where(x => !x.FullName.Contains(@"\obj\") && !x.FullName.Contains(@"\bin\"))
            .ToList();

        Assert.IsGreaterThan(100, sources.Count);
        var found = sources.Where(x => File.ReadAllText(x.FullName).Contains(removed, StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual("", string.Join(", ", found.Select(x => x.Name)));
    }

    /// <summary>
    /// Every request to another host comes here instead of the network: plain HTTP is answered
    /// with 403, HTTPS with bytes that are not TLS.
    /// </summary>
    private sealed class RefusingProxy : IWebProxy
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = new();

        public RefusingProxy()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    try
                    {
                        await AnswerAsync(client.GetStream());
                    }
                    catch (IOException)
                    {
                        // The client dropped the connection; what it asked for is already recorded.
                    }
                }
            });
        }

        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination) => new($"http://{_listener.LocalEndpoint}");

        public bool IsBypassed(Uri host) => host.IsLoopback;

        private async Task AnswerAsync(NetworkStream stream)
        {
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var request = await reader.ReadLineAsync() ?? "";
            while (await reader.ReadLineAsync() is { Length: > 0 }) { }

            Requests.Enqueue(request[..request.LastIndexOf(' ')]);
            if (request.StartsWith("CONNECT", StringComparison.Ordinal))
            {
                await stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray());
                await stream.WriteAsync("this is not TLS"u8.ToArray());
                // Until the client hangs up: closing with its TLS hello unread resets the
                // connection, and the client sees a network error instead of a TLS one.
                await stream.CopyToAsync(Stream.Null);
            }
            else
            {
                await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
            }
        }
    }
}
