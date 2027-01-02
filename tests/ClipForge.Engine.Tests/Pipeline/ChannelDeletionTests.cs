using System.Diagnostics;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Processes;
using ClipForge.Engine.Tests.Publishing;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>DEL-6, CHN-9, ONCE-8. Only temporary folders with invented files.</summary>
[TestClass]
public sealed class ChannelDeletionTests : IDisposable
{
    private const string Queued = "1000000002", Other = "1000000009";
    private const string Done = "Канал «channel_one» удалён вместе с записями и клипами.";

    private readonly Bench bench = new();
    private readonly string outside = Directory.CreateTempSubdirectory("clipforge-test-").FullName;
    private volatile int waits;

    public void Dispose()
    {
        bench.Dispose();
        Directory.Delete(outside, recursive: true);
    }

    private DataFolder Data => bench.Folder.Data;

    /// <summary>Waits for ever: only a button, <see cref="Session.Wake"/> and the exit end the wait.</summary>
    private Surroundings Still => bench.Around with
    {
        Wait = (_, cancel) =>
        {
            waits++;
            return Task.Delay(Timeout.Infinite, cancel);
        },
    };

    private Session Open(Surroundings? around = null) => Session.Open(Data.Root, around ?? Still)!;

    private async Task AddOtherAsync()
    {
        await bench.SetProfileAsync(Bench.Profile.Replace("channel_one", "channel_two"));
        Assert.AreEqual(0, (await bench.DoAsync($"add channel_two {Other}")).Code);
    }

    private string Id(string name) => bench.Look(d => d.Connection.Scalar<string>("SELECT id FROM channels WHERE name = $name", ("$name", name)))!;

    private bool IsThere(string name) => bench.Look(d => d.Connection.Scalar<long>("SELECT count(*) FROM channels WHERE name = $name", ("$name", name))) > 0;

    private async Task<string?> DeleteAsync(Session session) => await session.Actions.DeleteChannelAsync((await session.Actions.AskDeleteChannelAsync(Id("channel_one")))!);

    private Task LookedAgain(Session session)
    {
        return Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++) // the first round may have begun before the call
            {
                var before = waits;
                session.Wake();
                await FakeStep.Until(() => waits > before, "the loop looked again");
            }
        });
    }

    /// <summary>Every row of every table.</summary>
    private static List<string> Rows(Database database) =>
        [.. database.Connection.Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name", r => r.GetString(0))
            .SelectMany(table => database.Connection.Query($"SELECT * FROM {table}", r => $"{table}: " + string.Join('|', Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "NULL" : r.GetValue(i)))))];

    private Dictionary<string, string> FilesOn() => new[] { Data.Recordings, Data.Clips }.Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories))
        .ToDictionary(f => Data.Relative(f), f => Convert.ToHexString(File.ReadAllBytes(f)));

    private static async Task JunctionAsync(string link, string target)
    {
        using var make = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true })!;
        await make.WaitForExitAsync();
        Assert.AreEqual(0, make.ExitCode);
    }

    /// <summary>A finished recording, one in the queue and a stream that waits go; the other channel, the journal and the strangers are the same to a byte.</summary>
    [TestMethod]
    public async Task Del6_OnlyThisChannelGoes()
    {
        await bench.FillAsync();
        await AddOtherAsync();
        await bench.DoAsync("run");
        await bench.DoAsync($"add channel_one {Queued}");
        var stranger = Path.Combine(Data.Recording(Bench.First), "video.mp4.unknown-20261226-120000");
        File.WriteAllText(stranger, "чужой");
        var frames = Data.AlertFrames(Bench.First);
        string[] strangers = [stranger, Path.Combine(frames, "моё.docx"), Path.Combine(frames, "1.jpg"), Path.Combine(frames, "моё", "000001.jpg"), Path.Combine(ReadyFile.Part(frames), "моё.txt")];
        foreach (var file in strangers[1..])
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "чужой");
        }

        File.WriteAllText(Path.Combine(ReadyFile.Part(frames), "000002.jpg"), "кадр");
        foreach (var file in strangers)
            Assert.Contains(Data.Relative(file), (await bench.DoAsync("status")).Output);
        foreach (var file in new[] { Data.Video(Queued), ReadyFile.Part(Data.Video(Bench.First)) }) // of a copy that was returned to, of a break
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "видео");
        }

        foreach (var clip in bench.Look(d => d.Connection.Query("SELECT recording_id, id FROM clips", r => (r.GetString(0), r.GetGuid(1)))))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Data.SecondTranscript(clip.Item1, clip.Item2))!);
            File.WriteAllText(Data.SecondTranscript(clip.Item1, clip.Item2), "{}");
        }

        using (var database = bench.Folder.Open())
            foreach (var (name, number) in new[] { ("channel_one", "71"), ("channel_two", "72") })
                database.Write(t => WatchedStream.Add(t, new(Id(name), number, bench.Folder.Clock.Time, StreamState.Live)));
        var (channel, rows, files) = (Id("channel_one"), bench.Look(Rows), FilesOn());
        string[] mine = [channel, Bench.First, Queued, .. bench.Look(d => d.Connection.Query("SELECT id FROM clips WHERE recording_id = $id", r => r.GetString(0), ("$id", Bench.First)))];
        bench.Behaviors[StepName.Video] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Failed("не в этом тесте"));

        await using var session = Open(Still with { OnTake = () => throw new InvalidOperationException("a step begins") });
        session.Actions.DoAsync(ScreenAction.Pause).Wait();
        rows = [.. rows.Select(r => r.StartsWith("settings: 1|0|", StringComparison.Ordinal) ? "settings: 1|1|" + r["settings: 1|0|".Length..] : r)];
        var question = (await session.Actions.AskDeleteChannelAsync(channel))!;
        Assert.AreEqual((2, 2, 0, true, null), (question.Recordings, question.Clips, question.Accepted, question.IsGoing, question.Refusal));
        var size = FilesOn().Where(f => mine.Any(f.Key.Contains) && !strangers.Select(Data.Relative).Contains(f.Key)).Sum(f => f.Value.Length / 2);
        Assert.AreEqual(size, question.Bytes);
        CollectionAssert.AreEqual(rows, bench.Look(Rows)); // a question changes nothing
        Assert.AreEqual((5, 0), (question.Unknown, question.UnknownClips));
        Assert.Contains("вернуть их нельзя. В папке данных останутся файлы, которых программа не знает: 5. Пропадут", question.Text);
        Assert.AreEqual("Канал «channel_one» удалён. В папке данных останутся файлы, которых программа не знает: 5. Не нужны — удалите их сами.", await session.Actions.DeleteChannelAsync(question));

        var after = bench.Look(Rows);
        CollectionAssert.AreEqual(rows.Where(r => r.StartsWith("journal: ", StringComparison.Ordinal) || !mine.Any(r.Contains)).ToList(),
            after.Where(r => rows.Contains(r)).ToList());
        var added = after.Except(rows).ToList();
        Assert.HasCount(3, added);
        Assert.IsTrue(added.All(r => r.StartsWith("journal: ", StringComparison.Ordinal) && r.Contains("|User|")));
        CollectionAssert.AreEqual(new[] { "RecordingDeleted", "RecordingDeleted", "ChannelDeleted" }, bench.Look(TestFolder.Events)[^3..]);
        Assert.IsEmpty(bench.Look(d => d.Connection.Query("PRAGMA foreign_key_check", r => r.GetString(0))));
        CollectionAssert.AreEquivalent(files.Where(f => !mine.Any(f.Key.Contains) || strangers.Select(Data.Relative).Contains(f.Key)).ToList(), FilesOn().ToList());
        CollectionAssert.AreEquivalent(new[] { stranger, frames, ReadyFile.Part(frames) }, Directory.GetFileSystemEntries(Data.Recording(Bench.First)));
        Assert.IsFalse(Directory.Exists(Data.Recording(Queued)));
        Assert.IsNull(await session.Actions.DeleteChannelAsync(question)); // pressed twice
        Assert.IsNull(await session.Actions.AskDeleteChannelAsync(channel));
        Assert.HasCount(1, session.Read().Recordings.Items);
    }

    /// <summary>The step of this channel is closed before anything is deleted, that of another one goes on.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Del6_OnlyTheWorkOfThisChannelIsStopped(bool isMine)
    {
        if (isMine)
        {
            await bench.FillAsync();
            await AddOtherAsync();
        }
        else
        {
            await AddOtherAsync();
            await bench.FillAsync();
        }

        var (going, closed) = (new TaskCompletionSource(), false);
        bench.Behaviors[StepName.Speech] = async (job, _, cancel) =>
        {
            if (job.Recording != (isMine ? Bench.First : Other))
                return null;
            going.TrySetResult();
            try
            {
                await Task.Delay(isMine ? Timeout.Infinite : 700, cancel);
            }
            catch (OperationCanceledException)
            {
                Assert.IsTrue(IsThere("channel_one"));
                closed = true;
                throw;
            }

            return null;
        };
        await using var session = Open();
        await going.Task;
        Assert.AreEqual(Done, await DeleteAsync(session));
        Assert.AreEqual(isMine, closed);
        Assert.IsFalse(Directory.Exists(Data.Recording(Bench.First)));
        await FakeStep.Until(() => bench.Row(Other).State == RecordingState.Finished, "the other channel is done");
        Assert.AreEqual(1, bench.Count(StepName.Speech, Other));
    }

    [TestMethod]
    public async Task Del6_AProgramThatDoesNotCloseChangesNothing()
    {
        await bench.FillAsync();
        var (going, end) = (new TaskCompletionSource(), new TaskCompletionSource());
        bench.Behaviors[StepName.Speech] = async (_, _, _) =>
        {
            going.TrySetResult();
            await end.Task;
            return null;
        };
        await using var session = Open(Still with { CloseLimit = TimeSpan.FromMilliseconds(100) });
        await going.Task;
        try
        {
            var files = FilesOn();
            Assert.StartsWith("Канал не удалён: не получилось остановить", await DeleteAsync(session));
            Assert.IsTrue(IsThere("channel_one"));
            CollectionAssert.AreEquivalent(files.ToList(), FilesOn().ToList());
        }
        finally
        {
            end.SetResult();
        }
    }

    /// <summary>DEL-3: nothing is deleted through a link, and nothing else is either.</summary>
    [TestMethod]
    [DataRow("video")]
    [DataRow("recording")]
    [DataRow("recordings")]
    [DataRow("sheets")]
    [DataRow("subs")]
    [DataRow("alerts")]
    [DataRow("clips")]
    public async Task Del6_ALinkOnTheWayIsRefused(string what)
    {
        await bench.FillAsync();
        await bench.DoAsync("run");
        var link = what switch
        {
            "video" => Data.Video(Bench.First),
            "recording" => Data.Recording(Bench.First),
            "recordings" => Data.Recordings,
            "clips" => Data.Clips,
            _ => Path.Combine(Data.Recording(Bench.First), what),
        };
        var target = Path.Combine(outside, "target");
        Directory.Move(link, target); // a file too
        if (what == "video")
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (IOException)
            {
                Assert.Inconclusive("Windows does not let this user make symbolic links");
            }
        else
            await JunctionAsync(link, target);

        var behind = Path.Exists(target) && File.Exists(target) ? [target] : Directory.GetFiles(target, "*", SearchOption.AllDirectories);
        await using (var session = Open())
        {
            var rows = bench.Look(Rows);
            var question = (await session.Actions.AskDeleteChannelAsync(Id("channel_one")))!;
            Assert.IsFalse(question.MayDelete);
            Assert.StartsWith("В папке данных на пути к его файлам стоит ссылка", question.Text);
            Assert.StartsWith("Канал не удалён. В папке данных", await session.Actions.DeleteChannelAsync(question with { Refusal = null })); // it has come since the question
            CollectionAssert.AreEqual(rows, bench.Look(Rows));
        }

        Assert.IsNotEmpty(behind);
        Assert.IsTrue(behind.All(File.Exists));
        if (what != "video")
            Directory.Delete(link); // the junction itself
    }

    /// <summary>DEL-3: a link in the place of any folder of a recording is refused at once, although nothing of ours is behind it: later it would hold the deletion for ever.</summary>
    [TestMethod]
    [DataRow("", false)]
    [DataRow("alerts", false)]
    [DataRow("alerts.part", false)]
    [DataRow("sheets", false)]
    [DataRow("second", false)]
    [DataRow("subs", false)]
    [DataRow("", true)]
    [DataRow("alerts", true)]
    public async Task Del6_AnEmptyLinkInThePlaceOfAFolderIsRefused(string what, bool isBroken)
    {
        await bench.FillAsync();
        var (link, target) = (Path.Combine(Data.Recording(Bench.First), what).TrimEnd('\\'), Path.Combine(outside, "target"));
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        await JunctionAsync(link, target);
        if (isBroken)
            Directory.Delete(target);
        using (var database = bench.Folder.Open())
        {
            var question = ChannelDeletion.Ask(database, Id("channel_one"))!;
            Assert.IsFalse(question.MayDelete);
            Assert.StartsWith("В папке данных на пути к его файлам стоит ссылка", question.Text);
        }

        Directory.Delete(link);
    }

    /// <summary>DEL-6, FILE-4: clips made after the copy are not known to the base: they stay, and both the question and the answer say so.</summary>
    [TestMethod]
    public async Task Del6_ClipsForgottenAfterAReturnToACopyStayAndAreNamed()
    {
        await bench.FillAsync();
        string copy;
        using (var database = bench.Folder.Open())
            copy = Backup.Make(database, Backup.Daily);
        await bench.DoAsync("run");
        var clips = Directory.GetFiles(Data.Clips);
        Assert.HasCount(2, clips);
        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        await using var session = Open();
        var question = (await session.Actions.AskDeleteChannelAsync(Id("channel_one")))!;
        Assert.AreEqual((1, 0, 2), (question.Recordings, question.Clips, question.UnknownClips));
        var left = $"В папке данных останутся файлы, которых программа не знает: {question.Unknown}, из них клипов: 2.";
        Assert.Contains(left, question.Text);
        Assert.AreEqual($"Канал «channel_one» удалён. {left} Не нужны — удалите их сами.", await session.Actions.DeleteChannelAsync(question));
        Assert.HasCount(question.Unknown, FilesOn());
        Assert.IsTrue(clips.All(File.Exists));
        Assert.IsFalse(File.Exists(Data.Video(Bench.First)));
    }

    /// <summary>A link that comes after the channel is gone from the base; and one among the frames of donations.</summary>
    [TestMethod]
    public async Task Del6_ALinkAfterTheMarkKeepsWhatIsBehindIt()
    {
        await bench.FillAsync();
        await bench.DoAsync("run");
        var (home, moved, behind) = (Data.Recording(Bench.First), Path.Combine(outside, "moved"), Path.Combine(outside, "behind"));
        Directory.CreateDirectory(behind);
        File.WriteAllText(Path.Combine(behind, "чужое.txt"), "чужое");
        var link = Path.Combine(Data.AlertFrames(Bench.First), "link");
        await JunctionAsync(link, behind);
        var isFirst = true;
        await using var session = Open(Still with
        {
            OnDelete = point =>
            {
                if (point != "before file" || !isFirst)
                    return;
                isFirst = false;
                Directory.Move(home, moved);
                JunctionAsync(home, moved).GetAwaiter().GetResult();
            },
        });
        Assert.AreEqual($"{Done} Часть файлов пока занята или закрыта для удаления, программа удалит их сама.", await DeleteAsync(session));
        await LookedAgain(session);
        Assert.IsTrue(File.Exists(Path.Combine(moved, "video.mp4")));
        Assert.IsFalse(IsThere("channel_one"));
        Assert.Contains("удалённых записей, чьи файлы ещё не удалены: 1;", (await bench.DoAsync("status")).Output);

        Directory.Delete(home);
        Directory.Move(moved, home);
        await LookedAgain(session);
        CollectionAssert.AreEqual(new[] { Path.GetDirectoryName(link) }, Directory.GetFileSystemEntries(home)); // a stranger's link keeps its folder
        Assert.IsTrue(File.Exists(Path.Combine(behind, "чужое.txt")));
        Directory.Delete(link);
        Assert.AreEqual(0, bench.Look(d => TestFolder.Count(d, "deletions")));
    }

    /// <summary>Killed at any place: all of the channel is there, or none of it is shown and the next start ends the work, on a pause too.</summary>
    [TestMethod]
    [DataRow("before mark", 1)]
    [DataRow("before file", 1)]
    [DataRow("after file", 1)]
    [DataRow("before file", 2)]
    [DataRow("after file", 3)]
    public async Task Del6_BrokenOffAtAnyPointThenAStart(string point, int which)
    {
        await bench.FillAsync();
        await bench.DoAsync("run");
        var (files, seen) = (FilesOn(), 0);
        await using (var session = Open(Still with { OnDelete = at => { if (at == point && Interlocked.Increment(ref seen) >= which) throw new Crash(); } }))
        {
            await session.Actions.DoAsync(ScreenAction.Pause);
            Assert.StartsWith("Не получилось: ошибка программы.", await DeleteAsync(session));
            var state = session.Read();
            Assert.HasCount(point == "before mark" ? 1 : 0, state.Recordings.Items);
            Assert.HasCount(point == "before mark" ? 1 : 0, state.Profiles);
        }

        if (point == "before mark")
        {
            CollectionAssert.AreEquivalent(files.ToList(), FilesOn().ToList());
            Assert.IsTrue(IsThere("channel_one"));
            return;
        }

        Assert.AreNotEqual(0, bench.Look(d => TestFolder.Count(d, "deletions")));
        waits = 0;
        await using var next = Open();
        await FakeStep.Until(() => waits > 0, "the loop waits");
        Assert.IsEmpty(FilesOn());
        Assert.IsFalse(Directory.Exists(Data.Recording(Bench.First)));
        Assert.AreEqual(0, bench.Look(d => TestFolder.Count(d, "deletions")));
        Assert.AreEqual(1, bench.Look(TestFolder.Events).Count(e => e == "ChannelDeleted"));
    }

    /// <summary>A file held by a player; the same channel and the same recording again meanwhile: nothing new is made, and nothing new is deleted.</summary>
    [TestMethod]
    public async Task Del6_ABusyFileGoesLaterAndTheSameRecordingWaitsForIt()
    {
        await bench.FillAsync();
        await bench.DoAsync("run");
        await using var session = Open();
        var (former, step) = (Id("channel_one"), bench.Step(StepName.Video).Id);
        using (File.Open(Data.Video(Bench.First), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.EndsWith("программа удалит их сама.", await DeleteAsync(session));
            Assert.IsEmpty(session.Read().Recordings.Items);
            using (var database = bench.Folder.Open())
            {
                Channel.Set(database, Profile.Parse(Bench.Profile), "1");
                Assert.IsTrue(Channel.AddRecording(database, "channel_one", Bench.First, "запись поставлена пользователем"));
            }

            Assert.AreEqual(step, bench.Step(StepName.Video).Id); // the base gives the numbers of the steps again
            Assert.AreNotEqual(former, Id("channel_one"));
            await LookedAgain(session);
            Assert.AreEqual(1, bench.Count(StepName.Video));
        }

        await LookedAgain(session);
        await FakeStep.Until(() => bench.Row().State == RecordingState.Finished, "made anew");
        Assert.AreEqual(2, bench.Count(StepName.Video));
        Assert.AreEqual("видео", File.ReadAllText(Data.Video(Bench.First)));
        await LookedAgain(session);
        Assert.IsTrue(File.Exists(Data.Video(Bench.First)));
        Assert.AreEqual(bench.Folder.Clock.Time, bench.Look(d => WatchedChannel.Read(d.Connection)).Single().SearchFrom); // WATCH-3: nothing older is looked for
    }

    /// <summary>The numbers are not those of the question any more.</summary>
    [TestMethod]
    public async Task Chn9_AnotherNumberOfRecordingsIsAnotherQuestion()
    {
        await bench.FillAsync();
        await bench.DoAsync("run");
        await using var session = Open();
        await session.Actions.DoAsync(ScreenAction.Pause);
        var question = (await session.Actions.AskDeleteChannelAsync(Id("channel_one")))!;
        using var database = bench.Folder.Open();
        Channel.AddRecording(database, "channel_one", Queued);
        Assert.AreEqual(ChannelDeletion.Changed, await session.Actions.DeleteChannelAsync(question));
        // And between the stop of the work and the transaction.
        Assert.AreEqual(ChannelDeletion.Changed, ChannelDeletion.Delete(database, ChannelDeletion.Ask(database, question.Channel)!, [Bench.First]));
        Assert.IsTrue(IsThere("channel_one"));
    }

    /// <summary>DB-8: a copy from before the deletion gives back the rows without the files; one made in the middle of it does not delete what was made later.</summary>
    [TestMethod]
    public async Task Del6_AReturnToACopy()
    {
        await bench.FillAsync();
        await bench.DoAsync("run");
        string before, middle;
        using (var database = bench.Folder.Open())
            before = Backup.Make(database, Backup.Daily);
        await using (var session = Open())
        {
            await session.Actions.DoAsync(ScreenAction.Pause);
            using (File.Open(Data.Video(Bench.First), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await DeleteAsync(session);
                var copies = Backup.Copies(Data).Count;
                bench.Folder.Clock.Time += TimeSpan.FromDays(1);
                await LookedAgain(session); // the loop makes the copy of the new day itself: one of ours could meet it
                Assert.HasCount(copies + 1, Backup.Copies(Data));
                middle = Backup.Copies(Data)[^1];
            }

            await LookedAgain(session);
        }

        Assert.IsEmpty(FilesOn());
        Assert.AreEqual(0, (await bench.DoAsync($"restore {before}")).Code);
        Assert.Contains("был готов, но файла нет", (await bench.DoAsync("status")).Output);
        await using (var session = Open())
        {
            await FakeStep.Until(() => waits > 0, "the loop waits");
            var item = session.Read().Recordings.Items.Single();
            Assert.IsTrue(item.Clips.Count == 2 && item.Clips.All(c => c.ClipFile is null));
            Assert.IsNotNull(RecordingPage.Of(session.Read(), Bench.First));
            Assert.AreEqual(1, bench.Count(StepName.Video)); // it is not downloaded by itself
            Assert.AreEqual(Done, await DeleteAsync(session)); // and may be deleted again
        }

        Directory.CreateDirectory(Data.Recording(Bench.First));
        File.WriteAllText(Data.Video(Bench.First), "скачано позже копии");
        Assert.AreEqual(0, (await bench.DoAsync($"restore {middle}")).Code);
        await bench.DoAsync("run");
        Assert.IsTrue(File.Exists(Data.Video(Bench.First)));
        Assert.Contains("файлов, которых база не знает: 1", (await bench.DoAsync("status")).Output);
    }

    /// <summary>DB-2, rule 8: the update keeps every row of the journal and its prohibitions.</summary>
    [TestMethod]
    public void Del6_TheUpdateKeepsTheJournal()
    {
        List<string> rows;
        using (var old = Database.Open(Data, bench.Folder.Clock, [.. Database.Migrations.Take(4)]))
        {
            Channel.Set(old, Profile.Parse(Bench.Profile));
            Channel.AddRecording(old, "channel_one", Bench.First, "запись поставлена пользователем");
            rows = Rows(old);
        }

        using var database = bench.Folder.Open();
        CollectionAssert.AreEqual(rows, Rows(database));
        foreach (var change in new[] { "UPDATE journal SET reason = 'x'", "DELETE FROM journal", "INSERT OR REPLACE INTO journal SELECT * FROM journal LIMIT 1" })
            Assert.ThrowsExactly<Microsoft.Data.Sqlite.SqliteException>(() => database.Connection.Execute(change));
        var last = database.Connection.Scalar<long>("SELECT max(id) FROM journal");
        database.Write(t => Journal.Write(t, bench.Folder.Clock, new JournalEntry(Actor.User, JournalEvent.Restored, "x")));
        Assert.AreEqual(last + 1, database.Connection.Scalar<long>("SELECT max(id) FROM journal"));
    }

    /// <summary>NOTE-9: "Понятно" still holds for the recordings that stay.</summary>
    [TestMethod]
    public async Task Del6_TheSeriesWithoutAChatIsNotToldAgain()
    {
        await AddOtherAsync();
        await bench.FillAsync();
        using var database = bench.Folder.Open();
        database.Write(t =>
        {
            database.Connection.Execute("UPDATE recordings SET chat = 'none'");
            Notices.SeeChat(t);
        });
        Assert.AreEqual(Bench.First, Notices.SeenChat(database.Connection));
        Assert.IsNull(ChannelDeletion.Delete(database, ChannelDeletion.Ask(database, Id("channel_one"))!, [Bench.First]));
        Assert.AreEqual(Other, Notices.SeenChat(database.Connection));
    }

    [TestMethod]
    public void Chn9_TheWordsOfTheQuestion()
    {
        ChannelDeletionQuestion question = new("id", "primer", 3, 12, 4, (long)(31.4 * (1L << 30)), true, null);
        Assert.AreEqual("Удалить канал «primer» вместе с записями и клипами?", question.Title);
        Assert.AreEqual("Будет удалено: 3 записи и 12 клипов, из них принятых и ещё не вышедших в TikTok: 4. Освободится около 31,4 ГБ. Файлы удалятся мимо корзины, вернуть их нельзя."
            + " Пропадут и настройки канала: камера, баннеры, слова. Обработка записей этого канала прекратится."
            + " Что уже вышло в TikTok, там и останется. Программа помнит вышедшие моменты и второй раз их не опубликует.", question.Text);
        Assert.StartsWith("Будет удалено: 1 запись. Освободится", (question with { Recordings = 1, Clips = 0, Accepted = 0 }).Text);
        Assert.StartsWith("Записей и клипов у канала нет. Пропадут", (question with { Recordings = 0, Clips = 0, Accepted = 0, IsGoing = false }).Text);
        Assert.AreEqual(("Канал «primer» сейчас удалить нельзя", "причина"), ((question with { Refusal = "причина" }).Title, (question with { Refusal = "причина" }).Text));
    }

    private static readonly TimeSpan Soon = TimeSpan.FromMinutes(2), Gap = TimeSpan.FromHours(2);

    /// <summary>The button of the window on a base with publishing.</summary>
    private static async Task<(ChannelDeletionQuestion Question, string? Answer)> DeleteAsync(PublishBench to, string channel, Action? between = null)
    {
        using var log = TechLog.Daily(Directory.CreateDirectory(Path.Combine(to.Folder.Data.Root, "logs-of-a-button")).FullName, to.Folder.Clock);
        using var database = to.Folder.Open();
        var around = new Surroundings { Clock = to.Folder.Clock, OnDelete = point => { if (point == "before mark") between?.Invoke(); } };
        var actions = new Actions(to.Folder.Data, around, new Loop(database, around, log, _ => { }), log);
        var question = (await actions.AskDeleteChannelAsync(channel))!;
        return (question, await actions.DeleteChannelAsync(question with { Refusal = null }));
    }

    /// <summary>ONCE-8: while it is not known what becomes of a clip, the channel stays, also when the sending has begun after the question.</summary>
    [TestMethod]
    [DataRow(ReleaseState.Sending, false)]
    [DataRow(ReleaseState.Sent, false)]
    [DataRow(ReleaseState.Unknown, false)]
    [DataRow(ReleaseState.Sending, true)]
    public async Task Once8_AClipOnItsWayHoldsTheChannel(ReleaseState state, bool isLate)
    {
        using var to = new PublishBench();
        var other = to.AddChannel("a2");
        to.Accept(0);
        if (!isLate)
            Send();
        var (question, answer) = await DeleteAsync(to, to.Channel, isLate ? Send : null);
        Assert.AreEqual(isLate, question.MayDelete);
        Assert.StartsWith(state == ReleaseState.Unknown ? "Канал не удалён. Неясно, вышел ли его клип в TikTok." : "Канал не удалён. Его клип сейчас отправляется в TikTok.", answer);
        Assert.AreEqual(state, to.Of(0)!.State);
        Assert.IsTrue(File.Exists(to.Folder.Data.Clip(to.Clips[0])));
        StringAssert.StartsWith((await DeleteAsync(to, other)).Answer, "Канал «channel_2» удалён"); // the clip of another channel is not in the way

        void Send() => to.Base.Connection.Execute("UPDATE releases SET state = $state, step = 1", ("$state", state.ToString()));
    }

    /// <summary>ONCE-8, ONCE-7: the queue is left, what went is remembered in both places, and the same moment of the same recording does not go again.</summary>
    [TestMethod]
    public async Task Once8_WhatWentIsRememberedWithoutTheChannel()
    {
        using var to = new PublishBench();
        to.Accept(0);
        var publisher = await to.StepAsync(Soon);
        await to.StepAsync(Soon, publisher);
        to.Accept(1);
        Assert.AreEqual((ReleaseState.Out, ReleaseState.Queued), (to.Of(0)!.State, to.Of(1)!.State));
        var (gone, lines, accounts) = (to.Of(0), to.Lines, to.Settings());
        var (question, answer) = await DeleteAsync(to, to.Channel);
        Assert.AreEqual((2, 1), (question.Clips, question.Accepted));
        Assert.AreEqual(Done, answer);
        Assert.AreEqual((gone, null, accounts), (to.Of(0), to.Of(1), to.Settings()));
        CollectionAssert.AreEqual(lines, to.Lines);
        Assert.AreEqual("канал удалён пользователем", to.Base.Connection.Scalar<string>("SELECT reason FROM journal WHERE event = 'ReleaseWithdrawn'"));
        await to.StepAsync(Gap, publisher);
        Assert.HasCount(1, to.Service.Posts);
        Assert.IsNull(publisher.Problem);

        // The same recording again, under a new channel, with the same two moments.
        Channel.Set(to.Base, Profile.Parse(TestFolder.Profile));
        Channel.AddRecording(to.Base, "channel_one", TestFolder.Recording);
        foreach (var step in Enum.GetValues<StepName>().Where(s => s <= StepName.AlertTexts))
            TestFolder.Complete(to.Base, step);
        SelectionResult.Save(to.Base, TestFolder.Step(to.Base, StepName.Selection), [TestFolder.Clip(1, 110), TestFolder.Clip(2, 200)], TestFolder.Settings);
        to.Clips.Clear();
        to.Clips.AddRange(to.Base.Connection.Query("SELECT id FROM clips ORDER BY start_s", r => r.GetGuid(0)));
        foreach (var clip in to.Clips)
        {
            File.WriteAllText(to.Folder.Data.Clip(clip), $"клип {clip}");
            to.Base.Connection.Execute("UPDATE clips SET state = 'Waiting', sha256 = $sha WHERE id = $id", ("$sha", ClipStates.Sha256(to.Folder.Data.Clip(clip))), ("$id", clip.ToString()));
        }

        PublishSettings.Choose(to.Base, to.Channel, "a2");
        to.Set(s => s with { On = true }, "a2");
        to.Accept(0);
        to.Accept(1);
        Assert.AreEqual((ReleaseState.NotOut, Releases.SameMoment), (to.Of(0)!.State, to.Of(0)!.Reason));
        await to.StepAsync(Soon, publisher);
        Assert.HasCount(2, to.Service.Posts); // the other moment never went
    }

    /// <summary>The channel goes while its clip is being uploaded: the sending has not begun, and it does not.</summary>
    [TestMethod]
    public async Task Once8_DeletedDuringTheUpload()
    {
        using var to = new PublishBench();
        to.Accept(0);
        var answer = "";
        var channel = to.Channel;
        await to.StepAsync(Soon, to.Start(point =>
        {
            if (point == "prepared")
                answer = Task.Run(() => DeleteAsync(to, channel)).GetAwaiter().GetResult().Answer;
        }));
        Assert.AreEqual(Done, answer);
        Assert.IsEmpty(to.Service.Posts);
        Assert.IsFalse(File.Exists(to.Folder.Data.Clip(to.Clips[0])));
        Assert.AreEqual(0, TestFolder.Count(to.Base, "releases"));
    }
}
