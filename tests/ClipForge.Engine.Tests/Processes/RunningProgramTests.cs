using System.ComponentModel;
using System.Diagnostics;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Processes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Processes;

/// <summary>RUN-1…RUN-5 with real processes; the programs are imitations.</summary>
[TestClass]
public sealed class RunningProgramTests : IDisposable
{
    private readonly FakeStep step = new();

    public void Dispose() => step.Dispose();

    [TestMethod]
    public async Task Run1_FloodOfErrorsDoesNotBlock()
    {
        long read = 0;
        var end = await RunningProgram.RunAsync(step.Start("flood") with { OnError = line => read += line.Length }, log: null);
        Assert.IsTrue(end.Succeeded, end.Reason);
        Assert.AreEqual(9_990_000, read);
    }

    [TestMethod]
    public async Task Run1_InputIsClosed()
    {
        var end = await RunningProgram.RunAsync(step.Start("input"), log: null);
        Assert.IsTrue(end.Succeeded, end.Reason);
        Assert.AreEqual("''", File.ReadAllText(step.Out));
    }

    [TestMethod]
    public async Task Run1_CancelClosesTheWholeTreeBelowNormal()
    {
        using var cancel = new CancellationTokenSource();
        var running = RunningProgram.RunAsync(step.Start("tree"), log: null, cancel.Token);
        var tree = await step.TreeAsync();
        foreach (var process in tree)
        {
            Assert.AreEqual(ProcessPriorityClass.BelowNormal, process.PriorityClass);
        }

        await cancel.CancelAsync();
        Assert.AreEqual(ProgramEnd.Cancelled, (await running).End);
        await AssertGone(tree);
    }

    /// <summary>No waiting here: whoever got the result may rely on it that no process is left.</summary>
    [TestMethod]
    public async Task Run1_TheEndIsReportedWhenTheSlowestChildIsGone()
    {
        using var cancel = new CancellationTokenSource();
        var running = RunningProgram.RunAsync(step.Start("heavy"), log: null, cancel.Token);
        var tree = await step.TreeAsync();
        Assert.IsTrue(tree.All(process => !process.SafeHandle.IsInvalid)); // opened now: a closing process cannot be opened
        await cancel.CancelAsync();
        await running;
        Assert.IsTrue(tree.All(process => process.WaitForExit(0))); // HasExited is true already while Windows takes it down
    }

    [TestMethod]
    public async Task Run1_ServerIsClosedByDispose()
    {
        Process[] tree;
        await using (RunningProgram.Start(step.Start("tree") with { Hang = null }, log: null))
        {
            tree = await step.TreeAsync();
        }

        await AssertGone(tree);
    }

    [TestMethod]
    public async Task Run1_ChildLeftBehindDoesNotHoldTheStep()
    {
        var clock = Stopwatch.StartNew();
        var end = await RunningProgram.RunAsync(step.Start("orphan"), log: null);
        Assert.IsTrue(end.Succeeded, end.Reason);
        Assert.IsLessThan(TimeSpan.FromSeconds(6), clock.Elapsed);
    }

    [TestMethod]
    public async Task Run1_GrandchildWithoutItsParentIsClosedToo()
    {
        var end = await RunningProgram.RunAsync(step.Start("grandchild"), log: null);
        Assert.IsTrue(end.Succeeded, end.Reason);
        var id = int.Parse(File.ReadAllText(step.Out));
        await FakeStep.Until(() => Process.GetProcesses().All(process => process.Id != id), "the grandchild is still running");
    }

    [TestMethod]
    public async Task Run1_ThrowingHandlerClosesTheProgram()
    {
        var program = RunningProgram.Start(
            step.Start("slow", seconds: 600) with { OnProgress = _ => throw new InvalidOperationException() }, log: null);
        using var process = Process.GetProcessById(program.Id);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => program.Completion);
        await AssertGone(process);
        await program.DisposeAsync();
    }

    [TestMethod]
    public void Run1_MissingProgramIsAnError() =>
        Assert.ThrowsExactly<Win32Exception>(() => RunningProgram.Start(new ProgramStart("no-such-program", []), log: null));

    [TestMethod]
    public async Task Run2_KilledApplicationTakesItsProgramsAlong()
    {
        var start = step.Start("tree");
        var host = new ProcessStartInfo(Path.ChangeExtension(typeof(JobHost).Assembly.Location, ".exe"), [start.File, .. start.Arguments])
        {
            WorkingDirectory = start.WorkingFolder,
            CreateNoWindow = true,
        };
        using var application = Process.Start(host)!;
        var tree = await step.TreeAsync();
        application.Kill(entireProcessTree: false);
        await AssertGone(tree);
    }

    [TestMethod]
    public async Task Run3_SilentStepIsClosed()
    {
        var end = await RunningProgram.RunAsync(step.Start("hang") with { Hang = Short }, log: null);
        Assert.AreEqual(ProgramEnd.Hung, end.End);
        Assert.IsFalse(end.Succeeded);
    }

    [TestMethod]
    public async Task Run3_OutputWithoutProgressIsSilenceForPython()
    {
        var end = await RunningProgram.RunAsync(step.Start("talk", seconds: 60) with { Hang = Short with { ProgressOnly = true } }, log: null);
        Assert.AreEqual(ProgramEnd.Hung, end.End);
    }

    /// <summary>
    /// Each program works longer than it may be silent, so a sign of life that is not seen closes it. The limit is by the
    /// clock on the wall: it is long, and no other test runs meanwhile; the three run together to save time.
    /// </summary>
    [TestMethod]
    [DoNotParallelize]
    public async Task Run3_LiveStepIsNotClosed()
    {
        await Task.WhenAll(
            LivesAsync("slow", progressOnly: true, watchFolder: false), // Python: progress lines
            LivesAsync("talk", progressOnly: false, watchFolder: false), // ffmpeg, TwitchDownloader: any line
            LivesAsync("grow", progressOnly: false, watchFolder: true)); // … or a growing file

        static async Task LivesAsync(string what, bool progressOnly, bool watchFolder)
        {
            using var live = new FakeStep();
            var end = await RunningProgram.RunAsync(
                live.Start(what, seconds: 15) with
                {
                    Hang = new HangLimit(TimeSpan.FromSeconds(10), ProgressOnly: progressOnly),
                    Growing = watchFolder ? [live.Folder, Path.Combine(live.Folder, "not-yet.part")] : [],
                },
                log: null);
            Assert.IsTrue(end.Succeeded, $"{what}: {end.Reason}");
        }
    }

    [TestMethod]
    public async Task Run4_ProgressIsReportedAndOtherLinesGoToTheLog()
    {
        List<StepProgress> progress = [];
        using (var log = TechLog.ForStep(step.Folder, "fake"))
        {
            var end = await RunningProgram.RunAsync(step.Start("work") with { OnProgress = progress.Add }, log);
            Assert.IsTrue(end.Succeeded, end.Reason);
        }

        CollectionAssert.AreEqual(new StepProgress[] { new(1, 3), new(2, 3), new(3, 3) }, progress);
        Assert.AreEqual("готово", File.ReadAllText(step.Out));
        var text = File.ReadAllText(Directory.GetFiles(step.Folder, "*.log").Single());
        Assert.Contains("not a progress line", text);
        Assert.DoesNotContain("done", text);
    }

    [TestMethod]
    [DataRow("fail", 1)]
    [DataRow("half", 3)]
    public async Task Run4_ExitCodeIsKept(string what, int code)
    {
        var end = await RunningProgram.RunAsync(step.Start(what), log: null);
        Assert.AreEqual(ProgramEnd.Exited, end.End);
        Assert.AreEqual(code, end.ExitCode);
        Assert.IsFalse(end.Succeeded);
    }

    [TestMethod]
    [DataRow("""{"done": 12, "total": 340}""", 12L, 340L)]
    [DataRow("""{"done": 12}""", 12L, null)]
    [DataRow("""{"done": 12, "total": null}""", 12L, null)]
    public void Run4_ProgressLine(string line, long done, long? total) =>
        Assert.AreEqual(new StepProgress(done, total), StepProgress.Parse(line));

    [TestMethod]
    [DataRow("")]
    [DataRow("12")]
    [DataRow("[1]")]
    [DataRow("{}")]
    [DataRow("""{"done": "12"}""")]
    [DataRow("""{"done": 1.5}""")]
    [DataRow("""{"done": 12""")]
    public void Run4_NotAProgressLine(string line) => Assert.IsNull(StepProgress.Parse(line));

    [TestMethod]
    public async Task Run5_ProcessorStepTakesTheSecondHalfOfTheCores()
    {
        using var cancel = new CancellationTokenSource();
        var running = RunningProgram.RunAsync(step.Start("tree") with { HalfOfCores = true }, log: null, cancel.Token);
        var tree = await step.TreeAsync();
        var half = RunningProgram.UpperHalf((nint)((1UL << Environment.ProcessorCount) - 1));
        foreach (var process in tree)
        {
            Assert.AreEqual(half, process.ProcessorAffinity);
        }

        await cancel.CancelAsync();
        await running;
    }

    [TestMethod]
    [DataRow(0b1111L, 0b1100L)]
    [DataRow(0b1011_0010L, 0b1010_0000L)]
    [DataRow(0b111L, 0b100L)]
    [DataRow(0b1L, 0b1L)]
    public void Run5_UpperHalf(long all, long half) => Assert.AreEqual((nint)half, RunningProgram.UpperHalf((nint)all));

    private static HangLimit Short => new(TimeSpan.FromSeconds(3));

    private static async Task AssertGone(params Process[] processes)
    {
        foreach (var process in processes)
        {
            await FakeStep.Until(() => process.HasExited, "a process is still running");
        }
    }
}
