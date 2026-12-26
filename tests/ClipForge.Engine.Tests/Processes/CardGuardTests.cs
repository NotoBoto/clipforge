using ClipForge.Engine.Processes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Processes;

/// <summary>GPU-1…GPU-3 on made-up readings.</summary>
[TestClass]
public sealed class CardGuardTests : IDisposable
{
    private static readonly CardReading Free = new(900, 45);
    private readonly FakeStep step = new();

    public void Dispose() => step.Dispose();

    [TestMethod]
    [DataRow(4000, 78, true)]
    [DataRow(4001, 45, false)]
    [DataRow(900, 79, false)]
    public async Task Gpu1_StartsOnlyOnAFreeAndCoolCard(int mib, int c, bool may)
    {
        var check = await new CardGuard(new Meter(new CardReading(mib, c))).CheckStartAsync();
        Assert.AreEqual(new CardCheck(may, new CardReading(mib, c), 4000), check);
    }

    [TestMethod]
    public async Task Gpu1_LimitBelongsToTheStep() =>
        Assert.IsFalse((await new CardGuard(new Meter(Free)).CheckStartAsync(startMiB: 800)).MayStart);

    [TestMethod]
    public async Task Gpu3_NoAnswerBeforeTheStepMeansWait() =>
        Assert.AreEqual(new CardCheck(false, null, 4000), await new CardGuard(new Meter([null])).CheckStartAsync());

    [TestMethod]
    [DataRow(11900, 60)]
    [DataRow(5000, 83)]
    public async Task Gpu2_StepIsClosedWhenTheCardIsFullOrHot(int mib, int c)
    {
        var end = await RunAsync("hang", Free, new CardReading(11899, 82), new CardReading(mib, c));
        Assert.AreEqual(ProgramEnd.CardStopped, end.End);
        Assert.AreEqual($"занято {mib} МиБ, нужно меньше 11900; {c} °C, нужно меньше 83", end.Reason);
    }

    [TestMethod]
    public async Task Gpu3_ThreeSilencesInARowCloseTheStep()
    {
        var meter = new Meter(Free, null, null, Free, null, null, null);
        var end = await RunningProgram.RunAsync(step.Start("hang") with { Card = new CardGuard(meter) }, log: null);
        Assert.AreEqual(ProgramEnd.CardStopped, end.End);
        Assert.AreEqual(7, meter.Asked);
    }

    [TestMethod]
    public async Task Gpu3_MeterThatNeverReturnsIsNoAnswer()
    {
        var guard = new CardGuard(new StuckMeter()) { AnswerLimit = TimeSpan.FromMilliseconds(200) };
        Assert.AreEqual(new CardCheck(false, null, 4000), await guard.CheckStartAsync());
        var end = await RunningProgram.RunAsync(step.Start("hang") with { Card = guard }, log: null);
        Assert.AreEqual(ProgramEnd.CardStopped, end.End);
    }

    [TestMethod]
    public async Task Gpu2_StepOnAFreeCardEndsByItself() => Assert.IsTrue((await RunAsync("work", Free)).Succeeded);

    [TestMethod]
    public async Task Gpu3_MissingNvidiaSmiIsNoAnswer() =>
        Assert.IsNull(await new NvidiaSmi("no-such-program").ReadAsync(CancellationToken.None));

    [TestMethod]
    public void Gpu2_ReadingOfNvidiaSmi()
    {
        Assert.AreEqual(new CardReading(417, 38), NvidiaSmi.Parse("417, 38"));
        Assert.IsNull(NvidiaSmi.Parse("[N/A], 38"));
        Assert.IsNull(NvidiaSmi.Parse("NVIDIA-SMI has failed"));
        Assert.IsNull(NvidiaSmi.Parse(null));
    }

    private Task<ProgramResult> RunAsync(string what, params CardReading?[] readings) =>
        RunningProgram.RunAsync(step.Start(what) with { Card = new CardGuard(new Meter(readings)) }, log: null);

    private sealed class StuckMeter : ICardMeter
    {
        public Task<CardReading?> ReadAsync(CancellationToken cancel) => new TaskCompletionSource<CardReading?>().Task;
    }

    /// <summary>Gives the readings one by one, then repeats the last one.</summary>
    private sealed class Meter(params CardReading?[] readings) : ICardMeter
    {
        public int Asked { get; private set; }

        public Task<CardReading?> ReadAsync(CancellationToken cancel) => Task.FromResult(readings[Math.Min(Asked++, readings.Length - 1)]);
    }
}
