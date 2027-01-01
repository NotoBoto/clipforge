using System.Net;
using System.Text.Json;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Tests.Pipeline;
using ClipForge.Engine.Tests.Twitch;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>CHN-1 with a real session, an imitation of Twitch and a clock that stands.</summary>
[TestClass]
public sealed class NewChannelTests : IDisposable
{
    private const string Added = "Канал добавлен.", There = "Этот канал уже добавлен.", Wrong = "Нужно имя канала или ссылка на него.",
        Unknown = "Twitch не знает такого канала. Проверьте имя: оно стоит в адресе канала после twitch.tv/.";

    private readonly Bench bench = new();

    public void Dispose() => bench.Dispose();

    private Session Open(InventedTwitch? twitch = null, bool? hasKey = true)
    {
        var around = (twitch ?? InventedTwitch.Some()).In(bench.Around, Path.Combine(bench.Folder.Data.Root, "keys"));
        return Session.Open(bench.Folder.Data.Root, around with
        {
            Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel),
            Secrets = hasKey is null ? null : hasKey.Value ? around.Secrets : Directory.CreateDirectory(Path.Combine(bench.Folder.Data.Root, "empty")).FullName,
        })!;
    }

    private List<WatchedChannel> Channels() => bench.Look(d => WatchedChannel.Read(d.Connection));

    [TestMethod]
    [DataRow("primer_studio")]
    [DataRow("  Primer_Studio ")]
    [DataRow("https://www.twitch.tv/primer_studio")]
    [DataRow("HTTP://m.twitch.tv/Primer_Studio/")]
    [DataRow("twitch.tv/primer_studio/videos?filter=archives#top")]
    [DataRow("twitch.tv/primer_studio?sr=a")]
    public async Task Chn1_ANameOrALink(string typed)
    {
        await using var session = Open();
        Assert.AreEqual(("primer_studio", Added), await session.AddChannelAsync(typed));
        var channel = Channels().Single();
        Assert.AreEqual(("primer_studio", true, "1", bench.Folder.Clock.GetUtcNow()), (channel.Name, channel.Watched, channel.TwitchId, channel.SearchFrom!.Value)); // WATCH-3
        Assert.AreEqual("""{"name":"primer_studio","language":"ru","min_length":20,"clips":10,"words":{},"zoom":true}""",
            bench.Look(d => d.Connection.Scalar<string>("SELECT profile FROM channels"))); // CH-2: a name is enough
        Assert.AreEqual(1, bench.Look(d => d.Connection.Scalar<long>("SELECT count(*) FROM journal WHERE event = 'ChannelAdded' AND actor = 'User'")));
    }

    [TestMethod]
    [DataRow("", Wrong)]
    [DataRow("имя по-русски", Wrong)]
    [DataRow("two words", Wrong)]
    [DataRow("primer_studio/videos", Wrong)]
    [DataRow("https://example.com/primer_studio", Wrong)]
    [DataRow("https://www.twitch.tv/", Wrong)]
    [DataRow("https://www.twitch.tv/videos/1000000001", Wrong)]
    [DataRow("https://www.twitch.tv/directory", Wrong)]
    [DataRow("https://clips.twitch.tv/primer_studio", Wrong)]
    [DataRow("abcdefghijklmnopqrstuvwxyz", Wrong)]
    [DataRow("a&login=primer_studio", Wrong)]
    [DataRow("lampovo", Unknown)]
    [DataRow("https://www.twitch.tv/KOFE_I_KOD", There)]
    [DataRow(InventedTwitch.NoConnection, "Нет связи с Twitch. Имя сохранено в поле, нажмите «Добавить» ещё раз, когда связь появится.")]
    [DataRow(InventedTwitch.Failure, "Проверить канал не получилось. Имя сохранено в поле, нажмите «Добавить» ещё раз через минуту.")]
    public async Task Chn1_EveryRefusalChangesNothing(string typed, string words)
    {
        await using var session = Open();
        Assert.AreEqual(("kofe_i_kod", Added), await session.AddChannelAsync("kofe_i_kod"));
        Assert.AreEqual((null, words), await session.AddChannelAsync(typed));
        Assert.AreEqual("kofe_i_kod", Channels().Single().Name);
    }

    [TestMethod]
    [DataRow(null, "Не найден ключ Twitch, поэтому канал не проверить. Подробности — в настройках.")] // the variable is not set: the channels are never checked
    [DataRow(false, "Не найден ключ Twitch, поэтому канал не проверить. Подробности — в настройках.")]
    [DataRow(true, "Twitch не принял ключ, поэтому канал не проверить. Подробности — в настройках.")]
    public async Task Chn1_WithoutAKey(bool? hasKey, string words)
    {
        await using var session = Open(new InventedTwitch { Answer = _ => new(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message": "invalid client secret"}""") } }, hasKey);
        Assert.AreEqual((null, words), await session.AddChannelAsync("primer_studio"));
        Assert.IsEmpty(Channels());
        Assert.IsTrue(Overview.From(session.Read()).NoChannels);
    }

    [TestMethod]
    public async Task Chn1_AnErrorOfTheProgram()
    {
        await using var session = Open();
        using (var database = bench.Folder.Open())
            database.Connection.Execute("CREATE TRIGGER broken AFTER INSERT ON journal BEGIN SELECT RAISE(ABORT, 'x'); END");
        Assert.AreEqual((null, "Канал не добавлен: ошибка программы. Подробности — в техническом журнале, папка logs."), await session.AddChannelAsync("primer_studio"));
        Assert.IsEmpty(Channels());
    }

    /// <summary>What has begun ends before the folder is given away; what the exit has cancelled is not an error.</summary>
    [TestMethod]
    [Timeout(60_000)] // when it fails, what it holds would never end
    [DataRow(false)]
    [DataRow(true)]
    public async Task Chn1_TheExitWaitsForTheCheck(bool isCancelled)
    {
        TaskCompletionSource asked = new();
        using ManualResetEventSlim hold = new();
        var session = Open(new InventedTwitch
        {
            Users = { ["1"] = "primer_studio" },
            Answer = address =>
            {
                if (!address.Contains("login=", StringComparison.Ordinal))
                    return null;
                asked.SetResult();
                hold.Wait();
                return isCancelled ? throw new OperationCanceledException() : null;
            },
        });
        var adding = session.AddChannelAsync("primer_studio");
        await asked.Task;
        var waits = !session.Hand.FinishAsync().IsCompleted; // the exit waits for this
        var exit = session.DisposeAsync().AsTask();
        hold.Set();
        await exit;
        var (name, _) = await adding;
        Assert.IsTrue(waits);
        Assert.AreEqual(isCancelled ? null : "primer_studio", name);
        Assert.HasCount(isCancelled ? 0 : 1, Channels());
        foreach (var file in Directory.GetFiles(bench.Folder.Data.Logs))
            Assert.DoesNotContain("a new channel", File.ReadAllText(file));
    }

    /// <summary>WATCH-7: renamed, and the program does not know it yet: two rows of one channel would take its streams twice.</summary>
    [TestMethod]
    public async Task Chn1_TheSameChannelUnderAnotherName()
    {
        // Without a session: its watching would meet the new name by itself.
        using (var database = bench.Folder.Open())
            Channel.Set(database, new Profile { Name = "former_name" }, "1");
        var answer = JsonSerializer.SerializeToElement(new { data = new[] { new { id = "1", login = "primer_studio" } } });
        Assert.AreEqual((null, "Этот канал уже добавлен под прежним именем: former_name."), await NewChannel.AddAsync("primer_studio", bench.Folder.Data, bench.Folder.Clock, (_, _) => Task.FromResult(answer), () => null, default));
        Assert.AreEqual("former_name", Channels().Single().Name);
    }

    [TestMethod]
    [DataRow(180, 20)]
    [DataRow(20, 20)]
    [DataRow(15, 15)]
    public async Task Chn1_TheShortestClipFitsTheLongest(int longest, int shortest)
    {
        await using var session = Open();
        using (var database = bench.Folder.Open())
            database.Write(t => CommonSettings.Change(t, database.Clock, s => s with { MaxLength = longest }));
        await session.AddChannelAsync("primer_studio");
        Assert.AreEqual(shortest, Profile.Parse(bench.Look(d => d.Connection.Scalar<string>("SELECT profile FROM channels"))!).MinLength);
    }
}
