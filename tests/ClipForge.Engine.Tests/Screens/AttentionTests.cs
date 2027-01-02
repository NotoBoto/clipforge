using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Pipeline;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>NOTE-1, NOTE-3, NOTE-5, NOTE-7: when it sounds and what the icon says.</summary>
[TestClass]
public class AttentionTests
{
    private readonly TestFolder folder = new();
    private readonly ManualTime clock = new();
    private ScreenState state = OverviewTests.State();
    private int sounds;
    private bool saves = true;
    private Attention attention = null!;

    [TestInitialize]
    public void Start() => attention = new(() => state with { Sound = state.Sound ?? true }, Change, () => sounds++, clock);

    [TestCleanup]
    public void Clean() => folder.Dispose();

    private HashSet<string>? Change(Func<Database, HashSet<string>> change)
    {
        if (!saves)
            return null;
        using var database = folder.Open();
        return change(database);
    }

    private static RecordingItem Failed(int n, StepName step = StepName.Speech, string channel = "primer_studio") =>
        OverviewTests.Numbered(n, RecordingPageTests.Item(step, StepState.Failed, "программа закончилась с кодом 1", 3), channel);

    private static RecordingItem NoCamera(int n, string channel) => OverviewTests.Numbered(n, RecordingPageTests.Item(StepName.Selection, StepState.WaitsForCamera), channel);

    /// <summary>How many sounds the next look brings, a minute after the last one.</summary>
    private int Next(ScreenState now, int seconds = 60)
    {
        clock.Add(TimeSpan.FromSeconds(seconds));
        (state, var before) = (now, sounds);
        attention.Look();
        return sounds - before;
    }

    [TestMethod]
    public void Note1_EveryAffairSoundsOnceAndAgainOnlyIfItCameBack()
    {
        foreach (var (title, _, _, stops, _, _, _, with, without) in OverviewTests.Cases().Where(c => !c.Title.StartsWith("Клипы больше суток", StringComparison.Ordinal))) // these are counted in the base: StandingClipsTests
        {
            Assert.AreEqual(0, Next(without), title);
            Assert.AreEqual(stops ? 1 : 0, Next(with), title);
            Assert.AreEqual(0, Next(with), title);
            Start(); // the program was started again
            Assert.AreEqual(0, Next(with), title);
            Assert.AreEqual(0, Next(without), title);
            Assert.AreEqual(stops ? 1 : 0, Next(with), title);
        }

        // NOTE-3: nothing is asked of the user.
        Assert.AreEqual(0, Next(OverviewTests.State(RecordingPageTests.Item(StepName.Render, StepState.Done))));
        Assert.AreEqual(0, Next(OverviewTests.State(RecordingPageTests.With(RecordingPageTests.Item(StepName.Render, StepState.Done), r => r with { Chat = "none" }))));
    }

    [TestMethod]
    public void Note5_SeveralAtOnceAreOneSound()
    {
        Assert.AreEqual(1, Next(OverviewTests.State(Failed(1), Failed(2), Failed(3, StepName.Render)) with { Key = OverviewTests.NoKey }));
        Assert.AreEqual(1, Next(OverviewTests.State(Failed(1), Failed(2), Failed(3, StepName.Render), Failed(4))), "another recording with the same trouble");
        Assert.AreEqual(0, Next(OverviewTests.State(Failed(1), Failed(4), Failed(5)), seconds: 9), "soon after a sound");
        Assert.AreEqual(0, Next(state), "and it is not remembered for later");
        Assert.AreEqual(1, Next(OverviewTests.State(Failed(1)) with { Key = OverviewTests.NoKey }));
        Assert.AreEqual(0, Next(OverviewTests.State(Failed(1), NoCamera(2, "two")), seconds: 5));
        Assert.AreEqual(new TrayIcon(TrayForm.NeedsYou, "ClipForge: Нужно ваше внимание: 2 дела"), TrayIcon.From(attention.Look()), "but the icon says both");
        Assert.AreEqual(1, Next(OverviewTests.State(Failed(1), Failed(6)), seconds: 10));
    }

    [TestMethod]
    public void Note1_AnotherLookOfTheBlockIsNotANewAffair()
    {
        Assert.AreEqual(1, Next(OverviewTests.State(NoCamera(1, "one"), NoCamera(2, "two"))));
        Assert.AreEqual(0, Next(OverviewTests.State(NoCamera(1, "one"), NoCamera(2, "two"), NoCamera(3, "two"))), "the camera is one for the channel");
        Assert.AreEqual(1, Next(OverviewTests.State(NoCamera(1, "one"), NoCamera(2, "two"), NoCamera(3, "three"))), "now they are one affair");
        Assert.AreEqual(0, Next(OverviewTests.State(NoCamera(1, "one"), NoCamera(2, "two"))), "and now two again");
        Assert.AreEqual(0, Next(OverviewTests.State(NoCamera(1, "one") with { Channel = "renamed" }, NoCamera(2, "two"))), "WATCH-7: another name, the same channel");

        ScreenState Lost(params string[] names) => OverviewTests.State() with { Channels = new([.. names.Select(n => new ChannelItem(n, true, false, true))]) };
        Assert.AreEqual(1, Next(Lost("one", "two", "three")));
        Assert.AreEqual(0, Next(Lost("one", "two")));

        ScreenState Room(int count) => OverviewTests.State([.. Enumerable.Range(1, count).Select(n => OverviewTests.Numbered(n, RecordingPageTests.Item(StepName.Speech, StepState.WaitsForSpace, "свободно 3 ГиБ, нужно 5 ГиБ")))]);
        Assert.AreEqual(1, Next(Room(1)));
        Assert.AreEqual(0, Next(Room(2)), "the place is one for all");
    }

    /// <summary>After a start Twitch is asked again; what it said before is not new.</summary>
    [TestMethod]
    public void Note1_WhatIsNotKnownYetIsNotGone()
    {
        var old = OverviewTests.State() with { Key = OverviewTests.NoKey with { File = KeyFile.Rejected }, Channels = new([new("one", true, false, true)]) };
        Assert.AreEqual(1, Next(old));
        Start();
        foreach (var unknown in new[]
        {
            old with { Key = null, Channels = null },
            old with { Key = OverviewTests.NoKey with { File = KeyFile.NotChecked }, Channels = null },
            old with { Key = OverviewTests.Works with { Check = CheckResult.NoConnection }, Channels = null },
            old with { Key = null, Channels = null, Disk = null }, // the base could not be read
        })
            Assert.AreEqual(0, Next(unknown));
        Assert.AreEqual(0, Next(old));

        Assert.AreEqual(1, Next(OverviewTests.State(Failed(1))));
        Assert.AreEqual(0, Next(new(new([]), Broken: true)));
        Assert.AreEqual(0, Next(OverviewTests.State(Failed(1))));
    }

    /// <summary>After a start these steps go once more to the check at which they stopped; what waits there is not new.</summary>
    [TestMethod]
    [DataRow(StepState.WaitsForSwearWords)]
    [DataRow(StepState.WaitsForSpace)]
    [DataRow(StepState.WaitsForLimit)]
    public async Task Note1_ARealRestartIsSilent(StepState wait)
    {
        using var bench = new Bench();
        await bench.FillAsync();
        var step = wait == StepState.WaitsForSwearWords ? StepName.Selection : StepName.Video;
        TaskCompletionSource going = new(), checks = new();
        bench.Behaviors[step] = async (job, number, cancel) =>
        {
            if (number > 1)
            {
                going.TrySetResult();
                await checks.Task.WaitAsync(cancel);
            }

            if (wait == StepState.WaitsForSwearWords)
                return new StepResult.NoSwearWords("файла нет");
            job.RequireSpaceFor((wait == StepState.WaitsForLimit ? 201 : 100) * Bench.GiB);
            return null;
        };
        if (wait == StepState.WaitsForSpace)
            bench.Free = () => 20 * Bench.GiB;

        await using (var first = Open())
        {
            await Waits();
            Assert.AreEqual(1, Next(Seen(first)));
        }

        Start();
        await using var second = Open();
        await going.Task;
        Assert.AreEqual(0, Next(Seen(second)));
        checks.SetResult();
        await Waits();
        Assert.AreEqual(0, Next(Seen(second)));
        Assert.AreEqual(0, Next(OverviewTests.State()), "it is gone");
        Assert.AreEqual(1, Next(Seen(second)), "and is here again");

        Session Open() => Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        Task Waits() => FakeStep.Until(() => bench.Step(step).State == wait, "waits");
        ScreenState Seen(Session session) => session.Read() with { Key = OverviewTests.Works, Channels = new([new("channel_one", true, false, false)]) };
    }

    /// <summary>The same when the step has to wait for the card before it comes to the check.</summary>
    [TestMethod]
    public async Task Note1_ARestartWithABusyCardIsSilent()
    {
        using var bench = new Bench();
        await bench.FillAsync();
        bench.Behaviors[StepName.Selection] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.NoSwearWords("файла нет"));
        await using (var first = Open())
        {
            await Waits(StepState.WaitsForSwearWords);
            Assert.AreEqual(1, Next(Seen(first)));
        }

        Start();
        bench.Card = () => new(9000, 45);
        await using var second = Open();
        await Waits(StepState.WaitsForGpu);
        Assert.AreEqual(0, Next(Seen(second)));
        bench.Card = () => new(900, 45);
        bench.Folder.Clock.Time += TimeSpan.FromHours(1);
        second.Wake();
        await Waits(StepState.WaitsForSwearWords);
        Assert.AreEqual(0, Next(Seen(second)));

        Session Open() => Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        Task Waits(StepState state) => FakeStep.Until(() => bench.Step(StepName.Selection).State == state, $"{state}");
        ScreenState Seen(Session session) => session.Read() with { Key = OverviewTests.Works, Channels = new([new("channel_one", true, false, false)]) };
    }

    /// <summary>The place is one for all, but a step that has it already does not hide another one that has not.</summary>
    [TestMethod]
    public void Note1_TheGoingStepDoesNotHideAnotherOne()
    {
        static RecordingItem Space(int n) => OverviewTests.Numbered(n, RecordingPageTests.Item(StepName.Speech, StepState.WaitsForSpace, "свободно 3 ГиБ, нужно 5 ГиБ"));
        var going = OverviewTests.Numbered(1, RecordingPageTests.Item(StepName.Speech, StepState.Running));
        Assert.AreEqual(1, Next(OverviewTests.State(Space(1))));
        Assert.AreEqual(0, Next(OverviewTests.State(going)));
        Assert.AreEqual(1, Next(OverviewTests.State(going, Space(2))));
        Assert.AreEqual(0, Next(OverviewTests.State(Space(1), Space(2))));
    }

    [TestMethod]
    public void Set4_WithoutTheSoundNothingIsLeftForLater()
    {
        Assert.AreEqual(0, Next(OverviewTests.State(Failed(1)) with { Sound = false }));
        Assert.AreEqual(0, Next(OverviewTests.State(Failed(1))));
        Assert.AreEqual(1, Next(OverviewTests.State(Failed(1), Failed(2))));
    }

    [TestMethod]
    public void Note1_ABaseThatDoesNotSaveIsNotASoundEveryLook()
    {
        Next(OverviewTests.State());
        saves = false;
        Assert.AreEqual(1, Next(OverviewTests.State(Failed(1))));
        Assert.AreEqual(0, Next(OverviewTests.State(Failed(1))));
    }

    [TestMethod]
    public void Note7_TheIconAndItsHint()
    {
        var going = OverviewTests.State(RecordingPageTests.Item(StepName.Speech, StepState.Running));
        Says(OverviewTests.State(), TrayForm.Waits, "ClipForge: Ждём новых стримов");
        Says(OverviewTests.State() with { Key = OverviewTests.Works with { Check = CheckResult.NoConnection } }, TrayForm.Waits, "ClipForge: Нет связи с Twitch");
        Says(going, TrayForm.Works, "ClipForge: Обрабатывается стрим primer_studio");
        Says(OverviewTests.State() with { Paused = true }, TrayForm.Paused, "ClipForge: Пауза: записи не обрабатываются");
        Says(going with { Paused = true }, TrayForm.Paused, "ClipForge: Останавливаем: идущий шаг ещё не закрылся");
        Says(OverviewTests.State(NoCamera(1, "one")), TrayForm.NeedsYou, "ClipForge: Отметьте камеру: one");
        Says(OverviewTests.State(Failed(1), Failed(2)), TrayForm.NeedsYou, "ClipForge: Речь не распозналась: 2 записи");
        Says(going with { Key = OverviewTests.NoKey, Disk = going.Disk! with { Recordings = going.Disk.Limit }, Paused = true }, TrayForm.NeedsYou, "ClipForge: Нужно ваше внимание: 2 дела. Пауза");

        static void Says(ScreenState state, TrayForm form, string hint) => Assert.AreEqual(new TrayIcon(form, hint), TrayIcon.From(state));
    }
}
