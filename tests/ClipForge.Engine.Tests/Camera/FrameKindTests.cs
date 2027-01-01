using System.Diagnostics;
using System.Text.Json;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Montage;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Cameras;

/// <summary>CHN-4: the real command on drawn frames; only mediapipe is the imitation of worker/tests/stubs (a face is what is red).</summary>
[TestClass]
public sealed class FrameKindTests : IDisposable
{
    // On the PC of the developer the libraries are only in the environment of the worker (CI-6).
    private const string WorkerPython = @"C:\dev\clipforge-data\tools\worker-venv\Scripts\python.exe";
    private const string Window = "drawbox=1000:500:200:150:gray:fill"; // the second place on a frame 1280x720
    private static readonly Camera Two = new(CameraKind.Places, [new(0, 0, 446, 312), new(1500, 750, 300, 225)]);

    private readonly TestFolder folder = new();
    private readonly DrawnVideo drawn = new();

    public TestContext TestContext { get; set; } = null!;
    private string Frame => drawn.PathOf("frame.png");
    private string Pid => Path.Combine(folder.Data.Root, "pid");

    public void Dispose()
    {
        folder.Dispose();
        drawn.Dispose();
    }

    /// <param name="python">Lines of a command file that stands for Python.</param>
    private async Task<string?> AskAsync(string python, Camera camera, string picture = "null", int seconds = 60, CancellationToken cancel = default)
    {
        var program = Path.Combine(folder.Data.Root, "python.cmd");
        await File.WriteAllTextAsync(program, python, TestContext.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(folder.Data.Root, "settings.json"), JsonSerializer.Serialize(new { python = program }), TestContext.CancellationToken);
        await DrawnVideo.Run("ffmpeg", ["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", $"color=c=0x101010:s=1280x720,format=rgb24,{picture}",
            "-frames:v", "1", Frame], TestContext.CancellationToken);
        try
        {
            return await new FrameKind(folder.Data, null) { Hang = new(TimeSpan.FromSeconds(seconds), ProgressOnly: true) }.AskAsync(Frame, 1280, 720, camera, cancel);
        }
        finally
        {
            Assert.AreEqual(Frame, Directory.GetFiles(Path.GetDirectoryName(Frame)!).Single()); // nothing is left next to it
        }
    }

    private static string Real => $"""
        @set PYTHONPATH={Path.Combine(FakeStep.Worker, "tests", "stubs")}
        @"{(File.Exists(WorkerPython) ? WorkerPython : FakeStep.Python)}" %*
        """;

    /// <summary>A program that writes its number and then does nothing.</summary>
    private string Hanging => $"""@python -c "import os, time; open(r'{Pid}', 'w').write(str(os.getpid())); time.sleep(600)" """;

    [TestMethod]
    [Timeout(120_000)]
    public async Task CHN_4_LAY_2_TheKindOfAFrame()
    {
        const string face = "drawbox=500:200:200:200:red:fill";
        Assert.AreEqual("face", await AskAsync(Real, Two, face));
        Assert.AreEqual("screen", await AskAsync(Real, Two));
        Assert.AreEqual("screen_cam1", await AskAsync(Real, Two, Window)); // CH-3: the places are for 1920x1080
        Assert.AreEqual("face", await AskAsync(Real, new(CameraKind.NoWindow, []), face));
        Assert.AreEqual("screen", await AskAsync("@exit 1", new(CameraKind.None, []), face)); // LAY-7: nothing is started
    }

    /// <summary>CAM-14: the pictures of the screen, the real command.</summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task CAM_14_OnWhichFramesTheWindowIsKnown()
    {
        var (window, file) = (new Rect(600, 400, 500, 300), Path.Combine(folder.Data.Root, "frames"));
        await File.WriteAllBytesAsync(file, [.. PlacesTests.Draw((window, 90)).Bytes, .. new byte[Picture.Stride * Picture.Height]], TestContext.CancellationToken);
        CollectionAssert.AreEqual(new[] { true, false }, await SeenAsync(Real, window));
        CollectionAssert.AreEqual(new[] { false, false }, await SeenAsync(Real, new(600, 438, 481, 262)));
        Assert.IsNull(await SeenAsync("@exit 1", window));
        Assert.IsNull(await SeenAsync("@echo 1>\"%~dpn4.kind\"\r\n@exit 0", window)); // not an answer for two frames
        Assert.IsFalse(File.Exists(file + ".kind") || File.Exists(file + ".json"));

        async Task<List<bool>?> SeenAsync(string python, Rect mark)
        {
            var program = Path.Combine(folder.Data.Root, "python.cmd");
            await File.WriteAllTextAsync(program, python, TestContext.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(folder.Data.Root, "settings.json"), JsonSerializer.Serialize(new { python = program }), TestContext.CancellationToken);
            return (await new FrameKind(folder.Data, null).SeenAsync(file, 2, mark, TestContext.CancellationToken))?.ToList();
        }
    }

    [TestMethod]
    [DataRow("@echo screen>\"%~dpn4.kind\"\r\n@exit 3")] // it fell after the answer
    [DataRow("@exit 0")] // no answer
    public async Task CHN_4_AFailureIsNotKnown(string python) => Assert.IsNull(await AskAsync(python, Two));

    [TestMethod]
    public async Task CHN_4_NoPythonIsNotKnown()
    {
        await File.WriteAllTextAsync(Path.Combine(folder.Data.Root, "settings.json"), """{"python": "C:\\no\\such.exe"}""", TestContext.CancellationToken);
        Assert.IsNull(await new FrameKind(folder.Data, null).AskAsync(Frame, 1280, 720, Two, TestContext.CancellationToken));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CHN_4_AHungProgramIsClosedAndNotKnown()
    {
        Assert.AreEqual(new HangLimit(TimeSpan.FromSeconds(30), ProgressOnly: true), new FrameKind(folder.Data, null).Hang);
        var asked = AskAsync(Hanging, Two, seconds: 5);
        using var program = await OpenAsync();
        Assert.IsNull(await asked);
        Assert.IsTrue(program.WaitForExit(0)); // no waiting: gone by now
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CAM_13_ACancelledProgramIsClosed()
    {
        using var cancel = new CancellationTokenSource();
        var asked = AskAsync(Hanging, Two, cancel: cancel.Token);
        using var program = await OpenAsync();
        await cancel.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => asked);
        Assert.IsTrue(program.WaitForExit(0));
    }

    private async Task<Process> OpenAsync()
    {
        var program = (await FakeStep.OpenAsync(Pid)).Single();
        Assert.IsFalse(program.SafeHandle.IsInvalid); // opened now: a closing process cannot be opened
        return program;
    }
}
