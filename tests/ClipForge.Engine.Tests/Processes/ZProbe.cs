using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using ClipForge.Engine.Processes;
using Microsoft.Win32.SafeHandles;

namespace ClipForge.Engine.Tests.Processes;

[TestClass]
public sealed class ZProbe
{
    [DllImport("kernel32.dll")]
    private static extern bool IsProcessInJob(SafeProcessHandle p, SafeFileHandle job, out bool result);

    [TestMethod]
    [DataRow(0, 0, 80)]
    [DataRow(0, 1, 80)]
    [DataRow(0, 2, 80)]
    public async Task Probe(int delay, int megabytes, int times)
    {
        using var step = new FakeStep();
        int again = 0; double gap = 0, widest = 0;
        int outside = 0, alive = 0, listed = 0, reused = 0, aliveOutside = 0; long longest = 0;
        var cmd = Path.Combine(step.Folder, "python.cmd");
        for (var i = 0; i < times; i++)
        {
            var pid = Path.Combine(step.Folder, $"pid{i}");
            File.WriteAllText(cmd, $"""@python -c "import os, time; held = b'x' * ({megabytes} << 20); open(r'{pid}', 'w').write(str(os.getpid())); time.sleep(600)" """);
            var program = RunningProgram.Start(new ProgramStart(cmd, []), null);
            await FakeStep.Until(() => File.Exists(pid) && new FileInfo(pid).Length > 0, "no start");
            var id = int.Parse(File.ReadAllText(pid));
            using var child = Process.GetProcessById(id);
            _ = child.SafeHandle;
            var job = (SafeFileHandle)typeof(RunningProgram).GetField("job", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(program)!;
            IsProcessInJob(child.SafeHandle, job, out var inside);
            outside += inside ? 0 : 1;
            gap += program.ProbeGap; widest = Math.Max(widest, program.ProbeGap);
            await program.DisposeAsync();
            var clock = Stopwatch.StartNew();
            var gone = child.WaitForExit(0);
            var seen = Process.GetProcesses().Any(p => p.Id == id);
            alive += gone ? 0 : 1;
            aliveOutside += !gone && !inside ? 1 : 0;
            listed += seen ? 1 : 0;
            reused += gone && seen ? 1 : 0;
            child.WaitForExit(20_000);
            longest = Math.Max(longest, gone ? 0 : clock.ElapsedMilliseconds);
            child.Dispose();
            await Task.Delay(100);
            again += Process.GetProcesses().Any(p => p.Id == id) ? 1 : 0;
        }

        Assert.Fail($"PROBE delay={delay} mb={megabytes} n={times}: outside={outside} alive={alive} aliveOutside={aliveOutside} listed={listed} goneButListed={reused} longest={longest}ms numberTakenAgainIn100ms={again} gapMean={gap / times:F1}ms gapMax={widest:F1}ms");
    }
}
