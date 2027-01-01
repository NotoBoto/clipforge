using System.Collections.Concurrent;
using System.Diagnostics;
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
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task Probe(int row)
    {
        using var step = new FakeStep();
        int times = 0, outside = 0, outsideAlive = 0, alive = 0, listed = 0;
        var again = new ConcurrentDictionary<int, int>();
        List<double> starts = [];
        var cmd = Path.Combine(step.Folder, "python.cmd");
        for (var all = Stopwatch.StartNew(); all.Elapsed < TimeSpan.FromSeconds(240); times++)
        {
            var pid = Path.Combine(step.Folder, $"pid{times}");
            File.WriteAllText(cmd, $"""@python -c "import os, time; open(r'{pid}', 'w').write(str(os.getpid())); time.sleep(600)" """);
            var clock = Stopwatch.StartNew();
            var program = RunningProgram.Start(new ProgramStart(cmd, []) { HalfOfCores = true, BeforeJob = clock.Restart }, null);
            starts.Add(clock.Elapsed.TotalMilliseconds);
            var child = (await FakeStep.OpenAsync(pid)).Single();
            var id = child.Id;
            var job = (SafeFileHandle)typeof(RunningProgram).GetField("job", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(program)!;
            IsProcessInJob(child.SafeHandle, job, out var inside);
            await program.DisposeAsync();
            var gone = child.WaitForExit(0);
            listed += Process.GetProcesses().Any(p => p.Id == id) ? 1 : 0;
            alive += gone ? 0 : 1;
            outside += inside ? 0 : 1;
            outsideAlive += !inside && !gone ? 1 : 0;
            child.WaitForExit(20_000);
            child.Dispose();
            foreach (var wait in new[] { 20, 80, 200, 300 })
            {
                await Task.Delay(wait);
                if (Process.GetProcesses().Any(p => p.Id == id))
                {
                    again.AddOrUpdate(wait, 1, (_, n) => n + 1);
                }
            }
        }

        Assert.Fail($"PROBE row={row} n={times}: outside={outside} outsideAlive={outsideAlive} alive={alive} listed={listed} numberOfAStranger={string.Join(",", again.Select(a => $"+{a.Key}ms:{a.Value}"))} jobMax={starts.Max():F1}ms jobOver5ms={starts.Count(s => s > 5)}");
    }
}
