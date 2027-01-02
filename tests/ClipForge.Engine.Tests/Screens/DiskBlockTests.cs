using ClipForge.App;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using static ClipForge.Engine.Tests.Screens.RecordingPageTests;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>SET-1…SET-3 without a window.</summary>
[TestClass]
public class DiskBlockTests
{
    private const long Gb = 1L << 30;

    [TestMethod]
    public void Set2_OnlyWhatCanBeDeletedTheBiggestOnTop()
    {
        var state = OverviewTests.State([.. new[]
        {
            Item(StepName.Video, StepState.Queued), // not downloaded
            Item(StepName.Render, StepState.Done) with { VideoBytes = 3 * Gb },
            With(Item(StepName.Selection, StepState.Cancelled), r => r with { VideoDeleted = true }) with { VideoBytes = 9 * Gb }, // left
            With(Item(StepName.Render, StepState.Done), r => r with { VideoDeleted = true }) with { VideoBytes = null },
            Item(StepName.Speech, StepState.Queued) with { VideoBytes = null, UnknownBytes = 2 * Gb },
            Item(StepName.Speech, StepState.Running) with { VideoBytes = 5 * Gb },
        }.Select((item, n) => OverviewTests.Numbered(n + 1, item))]);
        var block = DiskBlock.From(state, new(Asked: "1000000002"))!;
        CollectionAssert.AreEqual(new[]
        {
            "1000000003, 9 ГБ, Отменено: видео удалено, но файл остался, Удалить файл ещё раз, False",
            "1000000006, 5 ГБ, Распознаётся речь, Удалить видео, False",
            "1000000002, 3 ГБ, Готово: 10 клипов, Удалить видео, True",
        }, block.Rows.Select(r => $"{r.Row.Id}, {r.Deletion.Size}, {r.Row.State.Split(':')[0] switch { "Распознаётся речь" => "Распознаётся речь", _ => r.Row.State }}, {r.Offer}, {r.IsAsked}").ToList());
        Assert.AreEqual("2 ГБ занимают видео, которых нет в списке: в базе не отмечено, что их скачала программа. Так бывает после возврата к копии базы. "
            + @"Сама программа эти файлы не удаляет. Они лежат в папке данных: recordings\1000000005\video.mp4.", block.Others);
        Assert.AreEqual((200, "", Overview.From(state).Disk), (block.Limit, block.More, block.Room));
        foreach (var row in block.Rows)
            Assert.AreEqual(DeletionQuestion.Of(state.Recordings, state.Recordings.Items.Single(i => i.Row.Id == row.Row.Id)), row.Deletion);

        // Its own video under the ready name without the mark "done": the step is just ending, or the program was stopped right there.
        foreach (var own in new[] { StepState.Running, StepState.Queued })
            Assert.AreEqual("", DiskBlock.From(OverviewTests.State(Item(StepName.Video, own) with { VideoBytes = 3 * Gb }), new())!.Others);

        var many = OverviewTests.State([.. Enumerable.Range(1, 7).Select(n => OverviewTests.Numbered(n, Item(StepName.Render, StepState.Done)))]);
        Assert.AreEqual((5, "Показать остальные 2"), DiskBlock.From(many, new()) is { } few ? (few.Rows.Count, few.More) : default);
        Assert.AreEqual((7, "Свернуть"), DiskBlock.From(many, new(All: true)) is { } all ? (all.Rows.Count, all.More) : default);
        Assert.AreEqual(DiskBlock.From(many, new()), DiskBlock.From(many, new())); // or it would be redrawn every second
        Assert.AreEqual("", DiskBlock.From(many, new())!.Others);
        var unknown = DiskBlock.From(OverviewTests.State([.. Enumerable.Range(1, 7).Select(n => OverviewTests.Numbered(n, Item(StepName.Speech, StepState.WaitsAfterRestore) with { VideoBytes = null, UnknownBytes = Gb }))]), new())!;
        Assert.StartsWith("7 ГБ занимают видео, которых нет в списке", unknown.Others);
        Assert.EndsWith(@"recordings\1000000005\video.mp4 и ещё 2.", unknown.Others);
        Assert.IsNull(DiskBlock.From(many with { Disk = null }, new()));
    }

    /// <summary>OVR-1, OVR-3: recordings that wait for the limit, though the files themselves are under it.</summary>
    [TestMethod]
    public void Disk1_OnTheOverview()
    {
        const string reason = "занято 195.3 ГиБ, нужно ещё 10.7 ГиБ, предел 200 ГиБ";
        var state = OverviewTests.State([.. Enumerable.Range(1, 2).Select(n => OverviewTests.Numbered(n, Item(StepName.Video, StepState.WaitsForLimit, reason)))]);
        var now = Overview.From(state);
        Assert.AreEqual(("Новые записи не скачиваются: достигнут предел", "Записям разрешено занимать не больше 200 ГБ.", 2), (now.Heading, now.Below, now.Queue.Count));
        var affair = now.Affairs.Single();
        Assert.AreEqual(("Записи дошли до предела", "Записям разрешено занимать не больше 200 ГБ. Новые ждут.", "Открыть место на диске", "Показать", true), (affair.Title, affair.Text, affair.DoWords, affair.More, affair.Stops));
        Assert.HasCount(1, Overview.From(state with { Disk = state.Disk! with { Recordings = state.Disk.Limit } }).Affairs); // one affair, not two
        Assert.AreEqual("Вы разрешили записям занимать не больше 200 ГБ. Сейчас они занимают 195,3 ГБ, а этой нужно ещё 10,7 ГБ. Удалите ненужные видео или увеличьте предел: программа продолжит сама.",
            RecordingPage.Of(state, "1000000001")!.Boxes.Single().Text);

        // An error for want of room: the button that goes on with the work is the main one.
        var error = Overview.From(OverviewTests.State(Item(StepName.Speech, StepState.Failed, "место кончилось посреди шага: свободно 1.5 ГиБ, нужно 5 ГиБ; 3 раза подряд", 1))).Affairs.Single();
        Assert.AreEqual("Повторить", error.DoWords);
    }

    /// <summary>WIN-2, DISK-1: there is room again while the pause is on. Nothing was being downloaded, so no step is "on pause"; the one that was interrupted is.</summary>
    [TestMethod]
    public void Disk1_TheWaitThatEndedOnPauseWasNotGoing()
    {
        var state = OverviewTests.State(OverviewTests.Numbered(1, Item(StepName.Video, StepState.WaitsForLimit, "занято 195.3 ГиБ, нужно ещё 10.7 ГиБ, предел 200 ГиБ")),
            OverviewTests.Numbered(2, Item(StepName.Speech, StepState.Queued))) with
        { Paused = true };
        state = state with { Recordings = state.Recordings.With(state.Disk!) }; // 60 of 200 GB
        var now = Overview.From(state);
        Assert.AreEqual("1000000002", now.Now!.Row.Id);
        Assert.DoesNotContain("На паузе, шаг", now.Queue.Single().State);
        Assert.DoesNotContain("На паузе, шаг", RecordingWords.Of(state.Recordings, state.Recordings.Items[0], paused: true).Line);
    }

    /// <summary>SET-3 on an invented registry; the real one is not touched.</summary>
    [TestMethod]
    public void Set3_TurnedOnAndOff()
    {
        Dictionary<string, object?> registry = [];
        var autostart = new Autostart(registry.GetValueOrDefault, (key, value) =>
        {
            registry.Remove(key);
            if (value is not null)
                registry[key] = value;
        }, @"D:\Primer\Clip Forge\ClipForge.App.exe");
        Assert.IsFalse(autostart.IsOn);
        Assert.IsEmpty(registry);

        autostart.IsOn = true;
        Assert.AreEqual((true, "\"D:\\Primer\\Clip Forge\\ClipForge.App.exe\" --tray", 1), (autostart.IsOn, registry[Autostart.Run], registry.Count));
        registry[Autostart.Approved] = new byte[] { 2, 0, 0 };
        Assert.IsTrue(autostart.IsOn);
        registry[Autostart.Approved] = new byte[] { 3, 0, 0 }; // turned off in the task manager
        Assert.IsFalse(autostart.IsOn);
        autostart.IsOn = true;
        Assert.IsTrue(autostart.IsOn);
        autostart.IsOn = false;
        Assert.IsFalse(autostart.IsOn);
        Assert.IsEmpty(registry);

        registry[Autostart.Run] = "\"D:\\Old\\ClipForge.App.exe\" --tray"; // another copy of the program
        Assert.IsFalse(autostart.IsOn);
    }

    /// <summary>SET-3: only a record of ours that leads nowhere is corrected; turned off stays turned off.</summary>
    [TestMethod]
    public void Set3_AfterAMoveWindowsStartsThisFile()
    {
        const string here = @"D:\Primer\Clip Forge\ClipForge.App.exe", ours = $"\"{here}\" --tray";
        foreach (var (former, after) in new (string?, string?)[]
        {
            (null, null),
            ("\"D:\\no such folder\\ClipForge.App.exe\" --tray", ours),
            ($"\"{Environment.ProcessPath}\" --tray", $"\"{Environment.ProcessPath}\" --tray"), // another copy that is still there
            ("\" --tray", "\" --tray"),
            ("D:\\other.exe", "D:\\other.exe"),
        })
        {
            Dictionary<string, object?> registry = new() { [Autostart.Run] = former, [Autostart.Approved] = new byte[] { 3 } };
            new Autostart(registry.GetValueOrDefault, (key, value) => registry[key] = value, here).Follow();
            Assert.AreEqual(after, registry[Autostart.Run]);
            Assert.HasCount(1, (byte[])registry[Autostart.Approved]!);
        }

        new Autostart(_ => "\"D:\\no such folder\\ClipForge.App.exe\" --tray", (_, _) => throw new UnauthorizedAccessException(), here).Follow();
        // INST-4: the former build, opened by hand after a break between the renames.
        new Autostart(_ => "\"D:\\no such folder\\ClipForge.App.exe\" --tray", (_, _) => Assert.Fail(), @"D:\Primer\app.previous\ClipForge.App.exe").Follow();
    }
}
