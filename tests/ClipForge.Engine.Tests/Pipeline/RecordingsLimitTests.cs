using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>DISK-1, DEL-1: the limit of the recordings. Only temporary folders with invented files.</summary>
[TestClass]
public class RecordingsLimitTests
{
    private const string Third = "1000000003";

    private readonly Bench bench = new();

    [TestCleanup]
    public void Cleanup() => bench.Dispose();

    private string Video(string recording = Bench.First) => bench.Folder.Data.Video(recording);

    private void Write(string sql)
    {
        using var database = bench.Folder.Open();
        database.Write(_ => { database.Connection.Execute(sql); });
    }

    /// <summary>One recording is done, the limit is 1 GB, and each of these asks for so much.</summary>
    private async Task FillAsync(params (string Recording, long Size)[] sizes)
    {
        await bench.FillAsync();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Write("UPDATE settings SET recordings_limit_gb = 1");
        foreach (var (recording, _) in sizes)
            await bench.DoAsync($"add channel_one {recording}");
        bench.Behaviors[StepName.Video] = (job, _, _) =>
        {
            job.RequireSpaceFor(sizes.Single(s => s.Recording == job.Recording).Size);
            return Task.FromResult<StepResult?>(null);
        };
    }

    private long Rest => Bench.GiB - new FileInfo(Video()).Length;

    /// <summary>Everything that the user could lose, with its contents.</summary>
    private string Files() => string.Join('\n', new[] { bench.Folder.Data.Recordings, bench.Folder.Data.Clips }
        .SelectMany(f => Directory.GetFiles(f, "*", SearchOption.AllDirectories)).Order().Select(f => $"{f}: {File.ReadAllText(f)}"));

    /// <summary>`run` that is stopped when it has waited for so long.</summary>
    private async Task<string> RunForAsync(TimeSpan time)
    {
        using var stop = new CancellationTokenSource();
        var end = bench.Folder.Clock.Time + time;
        bench.OnWait = () =>
        {
            if (bench.Folder.Clock.Time >= end)
                stop.Cancel();
        };
        var (code, output) = await bench.DoAsync("run", stop.Token);
        Assert.AreEqual(4, code);
        return output;
    }

    [TestMethod]
    public async Task Disk1_JustTheLimitIsAllowedAndAByteMoreIsNot()
    {
        await FillAsync((Bench.Second, 0));
        var rest = Rest;
        bench.Behaviors[StepName.Video] = (job, _, _) =>
        {
            job.RequireSpaceFor(rest + 1);
            return Task.FromResult<StepResult?>(null);
        };
        var output = await RunForAsync(TimeSpan.FromMinutes(5));
        Assert.Contains("ждёт места из-за предела записей: занято 0 ГиБ, нужно ещё 1 ГиБ, предел 1 ГиБ", output);
        Assert.AreEqual((StepState.WaitsForLimit, 0L), bench.Step(StepName.Video, Bench.Second) is var step ? (step.State, step.Attempts) : default);
        Assert.AreEqual(1, bench.Count(StepName.Video, Bench.Second), "the size is not asked for every minute");
        Assert.IsFalse(File.Exists(Video(Bench.Second)));
        Assert.Contains("ждёт места из-за предела записей (занято", (await bench.DoAsync("status")).Output);

        bench.OnWait = null;
        bench.Behaviors[StepName.Video] = (job, _, _) =>
        {
            job.RequireSpaceFor(rest);
            return Task.FromResult<StepResult?>(null);
        };
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.IsTrue(File.Exists(Video(Bench.Second)));
    }

    /// <summary>DEL-1: hours on the limit; what is there stays and what is downloaded goes on.</summary>
    [TestMethod]
    public async Task Disk1_NothingIsDeletedForTheLimit()
    {
        await FillAsync((Bench.Second, Bench.GiB), (Third, 1));
        var before = Files();
        await RunForAsync(TimeSpan.FromHours(6));
        Assert.StartsWith(before, string.Join('\n', Files().Split('\n').Where(before.Split('\n').Contains)));
        Assert.AreEqual(before.Split('\n').Length, Files().Split('\n').Count(before.Split('\n').Contains));
        Assert.AreEqual((RecordingState.Finished, StepState.WaitsForLimit), (bench.Row(Third).State, bench.Step(StepName.Video, Bench.Second).State)); // one that has room does not wait
        Assert.AreEqual(0, bench.Look(Data.TestFolder.Events).Count(e => e is "VideoDeleted" or "ClipDeleted"));
    }

    /// <summary>In the window: the button of 3.4 and a greater limit let the recording go; the pause and the disk have no say in it.</summary>
    [TestMethod]
    [DataRow("delete")]
    [DataRow("greater")]
    public async Task Disk1_ADeletedVideoOrAGreaterLimitEndsTheWait(string what)
    {
        await FillAsync((Bench.Second, Bench.GiB));
        var minute = new TaskCompletionSource();
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with
        {
            Wait = async (time, cancel) =>
            {
                await minute.Task.WaitAsync(cancel);
                cancel.ThrowIfCancellationRequested();
                bench.Folder.Clock.Time += time;
                await Task.Delay(1, cancel);
            },
        })!;
        await FakeStep.Until(() => bench.Step(StepName.Video, Bench.Second).State == StepState.WaitsForLimit, "it waits for the limit");
        var state = session.Read();
        Assert.AreEqual((Bench.GiB, new FileInfo(Video()).Length), (state.Disk!.Limit, state.Disk.Recordings));
        Assert.IsTrue(Overview.From(state).Affairs.Any(a => a.Title == "Записи дошли до предела")); // though the files are far from it
        if (what == "delete")
            Assert.IsNull(await session.Actions.DeleteVideoAsync(DeletionQuestion.Of(state.Recordings, state.Recordings.Items[0])!));
        else
            Assert.AreEqual(50, session.Change(database => DiskBlock.Save(database, "1"))!.Value);
        minute.SetResult();
        await FakeStep.Until(() => bench.Row(Bench.Second).State == RecordingState.Finished, "it is downloaded");
        Assert.AreEqual(what != "delete", File.Exists(Video()));
    }

    /// <summary>
    /// OVR-3: the loop does not look at the wait, for the step of another recording goes or the stream is live again. The screens still say what is true:
    /// there is room for the recording, or how much is taken now.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    [DataRow("speech", false, "delete")]
    [DataRow("speech", true, "delete")]
    [DataRow("speech", false, "greater")]
    [DataRow("live", false, "delete")]
    [DataRow("live", true, "delete")]
    public async Task Ovr3_TheAffairLeavesWithItsReason(string busy, bool stays, string what)
    {
        await FillAsync([(Bench.Second, stays ? Bench.GiB + 1 : Bench.GiB * 3 / 4), .. busy == "speech" ? [(Third, 1L)] : Array.Empty<(string, long)>()]);
        using (var file = File.OpenWrite(Video()))
            file.SetLength(Bench.GiB / 2);
        bench.Behaviors[StepName.Speech] = async (_, _, cancel) =>
        {
            await Task.Delay(Timeout.Infinite, cancel);
            return null;
        };
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        await FakeStep.Until(() => bench.Step(StepName.Video, Bench.Second).State == StepState.WaitsForLimit && (busy == "live" || bench.Step(StepName.Speech, Third).State == StepState.Running), "the loop is busy");
        if (busy == "live")
            Write($"""
                INSERT INTO streams (channel_id, stream_id, started_at, state, recording_id)
                SELECT channel_id, '4000000001', '2026-12-25T16:05:00.000Z', 'Live', id FROM recordings WHERE id = '{Bench.Second}'
                """);
        var state = session.Read();
        Assert.IsTrue(Overview.From(state).Affairs.Any(a => a.Title == "Записи дошли до предела"));
        Assert.Contains($"Сейчас они занимают 0,5 ГБ, а этой нужно ещё {(stays ? "1,1" : "0,8")} ГБ", string.Concat(RecordingPage.Of(state, Bench.Second)!.Boxes.Select(b => b.Text)));

        if (what == "delete")
            Assert.IsNull(await session.Actions.DeleteVideoAsync(DeletionQuestion.Of(state.Recordings, state.Recordings.Items[0])!));
        else
            Write("UPDATE settings SET recordings_limit_gb = 50");
        state = session.Read();
        var words = string.Concat(RecordingPage.Of(state, Bench.Second)!.Boxes.Select(b => b.Text));
        Assert.AreEqual(stays, Overview.From(state).Affairs.Any(a => a.Title == "Записи дошли до предела"));
        Assert.AreEqual(stays, words.Contains("Сейчас они занимают 0 ГБ, а этой нужно ещё 1,1 ГБ", StringComparison.Ordinal));
        Assert.AreEqual(stays, words.Contains("предел", StringComparison.Ordinal));
        Assert.AreEqual(StepState.WaitsForLimit, bench.Step(StepName.Video, Bench.Second).State); // the loop has not looked
    }

    /// <summary>SET-1, SET-2, FILE-4: after a return to a copy the video is in the count, and the screen says where it is. The same count holds the download back.</summary>
    [TestMethod]
    public async Task Set1_TheScreenAndTheLimitCountTheSame()
    {
        await FillAsync((Bench.Second, Bench.GiB));
        Write($"UPDATE steps SET state = 'WaitsAfterRestore', begun = 0 WHERE recording_id = '{Bench.First}'"); // as DB-8 leaves them
        using (var file = File.OpenWrite(Video()))
            file.SetLength(3 * Bench.GiB);
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        await FakeStep.Until(() => bench.Step(StepName.Video, Bench.Second).State == StepState.WaitsForLimit, "it waits for the limit");
        var state = session.Read();
        Assert.AreEqual((3 * Bench.GiB, 3 * Bench.GiB), (state.Disk!.Recordings, bench.Look(RecordingsLimit.Used)));
        var block = DiskBlock.From(state, new())!;
        Assert.IsEmpty(block.Rows);
        Assert.StartsWith("3 ГБ занимают видео, которых нет в списке", block.Others);
        Assert.Contains(bench.Folder.Data.Relative(Video()), block.Others);
        Assert.IsTrue(File.Exists(Video()));
    }

    /// <summary>Both the limit and the disk are in the way: the limit is said, before the question to Twitch, right after it and a minute later.</summary>
    [TestMethod]
    public async Task Disk1_TheLimitIsSaidBeforeTheDisk()
    {
        await FillAsync((Bench.Second, 30 * Bench.GiB));
        bench.Free = () => 60 * Bench.GiB; // 80 are needed
        Assert.DoesNotContain("ждёт места:", await RunForAsync(TimeSpan.FromMinutes(3)));
        Assert.AreEqual(StepState.WaitsForLimit, bench.Step(StepName.Video, Bench.Second).State);

        Write("UPDATE settings SET recordings_limit_gb = 40"); // now only the disk is
        Assert.Contains("ждёт места:", await RunForAsync(TimeSpan.FromMinutes(3)));
        Assert.AreEqual((StepState.WaitsForSpace, "свободно 60 ГиБ, нужно 80 ГиБ"), bench.Step(StepName.Video, Bench.Second) is var step ? (step.State, step.Reason) : default);
        Assert.AreEqual(2, bench.Count(StepName.Video, Bench.Second));

        using (var file = File.OpenWrite(Video())) // over the limit already: the size of the new one does not matter
            file.SetLength(Bench.GiB + 1);
        Write("UPDATE settings SET recordings_limit_gb = 1");
        bench.Free = () => 0;
        await RunForAsync(TimeSpan.FromMinutes(3));
        Assert.AreEqual((StepState.WaitsForLimit, "занято 1 ГиБ, предел 1 ГиБ"), bench.Step(StepName.Video, Bench.Second) is var last ? (last.State, last.Reason) : default);
        Assert.AreEqual(2, bench.Count(StepName.Video, Bench.Second));
    }

    /// <summary>A video that is deleted but left, and one the base does not know, take the place too; a whole one is taken and not held back.</summary>
    [TestMethod]
    public async Task Disk1_WhatCounts()
    {
        await FillAsync((Bench.Second, Bench.GiB));
        long Used() => bench.Look(RecordingsLimit.Used);
        var one = new FileInfo(Video()).Length;
        Assert.AreEqual(one, Used());
        Write($"UPDATE recordings SET video_deleted_at = '2026-12-01T00:00:00.000Z' WHERE id = '{Bench.First}'");
        Assert.AreEqual(one, Used());
        Directory.CreateDirectory(Path.GetDirectoryName(Video(Bench.Second))!);
        File.Copy(Video(), Video(Bench.Second)); // as after a return to a copy
        Assert.AreEqual(2 * one, Used());
        using (var file = File.OpenWrite(Video()))
            file.SetLength(2 * Bench.GiB);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((RecordingState.Finished, 0), (bench.Row(Bench.Second).State, bench.Count(StepName.Video, Bench.Second)));
        File.Delete(Video(Bench.Second)); // known to the base, but gone
        Assert.AreEqual(2 * Bench.GiB, Used());
    }

    [TestMethod]
    public async Task Disk1_200GbUntilTheUserChangesIt()
    {
        await bench.FillAsync();
        Assert.AreEqual(200, bench.Look(d => CommonSettings.Read(d.Connection)).LimitGb);
        foreach (var (typed, value, words) in new[] { ("300,4", 300, "Можно от 50 до 100000. Сохранено: 300"), ("49", 50, "Можно от 50 до 100000. Сохранено: 50"), ("100001", 100_000, "Можно от 50 до 100000. Сохранено: 100000"), ("", 100_000, "Можно от 50 до 100000. Сохранено: 100000"), ("200", 200, "Сохранено") })
        {
            using var database = bench.Folder.Open();
            var before = CommonSettings.Read(database.Connection).LimitGb;
            Assert.AreEqual(new Saved(value, value == before ? null : before, words), DiskBlock.Save(database, typed));
            Assert.AreEqual(value, CommonSettings.Read(database.Connection).LimitGb);
        }
    }
}
