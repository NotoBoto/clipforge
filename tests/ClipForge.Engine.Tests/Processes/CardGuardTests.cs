using ClipForge.Engine.Processes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Diagnostics;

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
    public async Task Gpu3_SlowAnswersAreNotSilenceAndALimitStillClosesAtOnce()
    {
        var slow = new SlowMeter(TimeSpan.FromMilliseconds(500), Free, Free, Free, Free, new CardReading(11900, 60));
        var end = await RunningProgram.RunAsync(step.Start("hang") with { Card = new CardGuard(slow) }, log: null);
        Assert.AreEqual(ProgramEnd.CardStopped, end.End);
        Assert.StartsWith("занято 11900 МиБ", end.Reason);
        Assert.AreEqual(5, slow.Asked);
    }

    /// <summary>A stand-in for nvidia-smi gives its own priority class instead of the memory.</summary>
    [TestMethod]
    [DoNotParallelize] // the real limit of an answer, 3 s, counts here
    public async Task Gpu3_CardIsAskedAtTheOrdinaryPriority()
    {
        var file = Path.Combine(step.Folder, "smi.cmd");
        File.WriteAllText(file, """
            @python -c "import ctypes; k = ctypes.windll.kernel32; print(k.GetPriorityClass(ctypes.c_void_p(-1)), 45, sep=', ')"
            """);
        Assert.AreEqual(new CardReading((int)ProcessPriorityClass.Normal, 45), await new NvidiaSmi(file).ReadAsync(CancellationToken.None));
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

    private sealed class SlowMeter(TimeSpan delay, params CardReading?[] readings) : ICardMeter
    {
        private readonly Meter meter = new(readings);

        public int Asked => meter.Asked;

        public async Task<CardReading?> ReadAsync(CancellationToken cancel)
        {
            await Task.Delay(delay, cancel);
            return await meter.ReadAsync(cancel);
        }
    }

    /// <summary>Gives the readings one by one, then repeats the last one.</summary>
    private sealed class Meter(params CardReading?[] readings) : ICardMeter
    {
        public int Asked { get; private set; }

        public Task<CardReading?> ReadAsync(CancellationToken cancel) => Task.FromResult(readings[Math.Min(Asked++, readings.Length - 1)]);
    }
}
