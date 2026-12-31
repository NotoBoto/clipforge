using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Pipeline;

namespace ClipForge.Engine.Tests.Screens;

[TestClass]
public class OverviewTests
{
    private readonly Bench bench = new();

    [TestCleanup]
    public void Cleanup() => bench.Dispose();

    private Overview Now(bool broken = false) => Overview.From(new(bench.Look(RecordingsState.Read), Broken: broken));

    [TestMethod]
    public async Task Overview_FollowsTheRecordings()
    {
        await bench.SetProfileAsync(Bench.Profile);
        Assert.AreEqual("Работы нет", Now().Heading);
        Assert.IsEmpty(Now().Rows);

        await bench.FillAsync(Bench.Profile.Replace("[0, 0, 400, 300]", "[0, 0, 401, 300]"), Bench.First, Bench.Second);
        Assert.AreEqual("Обработка скоро продолжится", Now().Heading);
        CollectionAssert.AreEqual(new[] { $"запись {Bench.Second}", $"запись {Bench.First}" }, Now().Rows.Select(r => r.Below).ToList());
        Assert.AreEqual(new OverviewRow(Bench.First, "channel_one", $"запись {Bench.First}", "В очереди: видео", Mark.Waits), Now().Rows[1]);

        Overview? going = null;
        bench.Behaviors[StepName.Render] = (job, start, _) =>
        {
            if (job.Recording == Bench.First && start == 2)
                going = Now();
            return Task.FromResult<StepResult?>(job.Recording == Bench.Second && start == 2 ? new StepResult.Error("IOException " + Imitation.Bait) : null);
        };
        await bench.DoAsync("run");
        Assert.AreEqual("Обрабатывается стрим channel_one", going!.Heading);
        Assert.AreEqual(("Идёт: монтаж клипа 2", Mark.Works), (going.Rows[1].State, going.Rows[1].Mark));
        Assert.AreEqual("Работа ждёт вас", Now().Heading);
        Assert.AreEqual(("Ошибка: монтаж клипа 2", Mark.Error), (Now().Rows[0].State, Now().Rows[0].Mark)); // UI-10: no reason
        Assert.AreEqual(("Закончена, клипов: 2", Mark.Done), (Now().Rows[1].State, Now().Rows[1].Mark));
        Assert.AreEqual("Обработка остановилась: ошибка программы", Now(broken: true).Heading);
        Assert.AreEqual(Now(), Now()); // nothing new: nothing is redrawn
        Assert.AreNotEqual(Now(), going);
    }

    [TestMethod]
    public async Task Overview_ADeletedClipIsNotTheOneThatWaits()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Layout] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Error("нет"));
        await bench.DoAsync("run");
        var first = bench.Look(RecordingsState.Read).Items[0].Row.Steps.First(s => s.Clip is not null).Clip;
        Assert.AreEqual(0, (await bench.DoAsync($"delete clip {first} --yes")).Code);
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual("В очереди: раскладка клипа 2", Now().Rows[0].State);
    }

    [TestMethod]
    [DataRow(StepState.WaitsForCamera, "Ждёт вас: отбор, ждёт отметки камеры", Mark.NeedsYou)]
    [DataRow(StepState.WaitsForGpu, "В очереди: отбор, ждёт видеопамяти", Mark.Waits)]
    [DataRow(StepState.Unavailable, "Недоступна: отбор", Mark.Error)]
    [DataRow(StepState.Cancelled, "Отменена", Mark.Nothing)]
    public async Task Overview_EveryStateHasWords(StepState state, string words, Mark mark)
    {
        await bench.FillAsync();
        using (var database = bench.Folder.Open())
            database.Write(_ =>
            {
                database.Connection.Execute("UPDATE steps SET state = 'Done'");
                database.Connection.Execute("UPDATE steps SET state = $s WHERE name = 'Selection'", ("$s", state.ToString()));
                database.Connection.Execute("UPDATE recordings SET chat = 'none'");
            });
        Assert.AreEqual((words + "; без чата", mark), (Now().Rows[0].State, Now().Rows[0].Mark));
    }
}
