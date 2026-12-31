using System.Diagnostics;
using ClipForge.Engine.Processes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClipForge.Engine.Tests.Processes;

/// <summary>Temporary: measures on CI what is left after the end; removed before the review.</summary>
[TestClass]
public sealed class DiagTests
{
    [TestMethod]
    public async Task Diag()
    {
        List<string> lines = [];
        foreach (var (old, hang) in new[] { (true, false), (false, false), (true, true), (false, true) })
        {
            int listed = 0, signalled = 0, unopened = 0, stayed = 0, normal = 0;
            double longest = 0;
            for (var i = 0; i < 25; i++)
            {
                using var step = new FakeStep();
                var cmd = Path.Combine(step.Folder, "python.cmd");
                File.WriteAllText(cmd, $"""@python -c "import os, time; open(r'{step.Out}', 'w').write(str(os.getpid())); time.sleep(600)" """);
                using var cancel = new CancellationTokenSource();
                var running = RunningProgram.RunAsync(new ProgramStart(cmd, [])
                {
                    Hang = new(TimeSpan.FromSeconds(hang ? 3 : 60)),
                    Environment = old ? new Dictionary<string, string> { ["OLDWAY"] = "1" } : new Dictionary<string, string>(),
                }, null, cancel.Token);
                await FakeStep.Until(() => File.Exists(step.Out) && new FileInfo(step.Out).Length > 0, "not started");
                if (!hang) await cancel.CancelAsync();
                await running;
                var clock = Stopwatch.StartNew();
                var id = int.Parse(File.ReadAllText(step.Out));
                if (!Listed(id)) { normal++; continue; }
                listed++;
                try { using var p = Process.GetProcessById(id); if (p.WaitForExit(0)) signalled++; }
                catch (Exception) { unopened++; }
                while (Listed(id) && clock.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(5);
                if (Listed(id)) stayed++;
                longest = Math.Max(longest, clock.Elapsed.TotalMilliseconds);
            }
            lines.Add($"old={old} hang={hang}: gone {normal}, listed {listed} (of them signalled {signalled}, unopened {unopened}), stayed 15 s {stayed}, longest {longest:F0} ms");
        }
        Assert.Fail("DIAG " + string.Join(" | ", lines));
    }

    private static bool Listed(int id) => Process.GetProcesses().Any(p => p.Id == id);
}
