using ClipForge.Engine.Data;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Tests.Processes;

/// <summary>
/// RUN-2: the main process to be killed. The tests start this very program; by hand, with real programs:
/// <c>ClipForge.Engine.Tests.exe &lt;program&gt; &lt;arguments&gt;</c> starts it as the application does,
/// prints its process id and its output, and waits.
/// </summary>
internal static class JobHost
{
    private static async Task<int> Main(string[] args)
    {
        if (args is ["show"])
            return Screens.Demo.Run();
        if (args is ["show", "sound"])
            return Screens.Demo.RunSound();
        if (args is ["show", "add"])
            return Screens.Demo.RunAdd();
        if (args is ["show", "channels"])
            return Screens.Demo.RunChannels();
        if (args is ["app" or "app-there", ..])
            return Screens.WindowTests.RunApp(args);
        if (args is ["show", "camera", var shown, .. var video])
            return Screens.Demo.RunCamera(shown, video.FirstOrDefault());
        if (args is ["loop", var folder, var step, var where, var marker])
            return await Pipeline.LoopTests.RunToBeKilledAsync(folder, Enum.Parse<StepName>(step), where, marker);
        if (args is ["restore", var data, var copy, var point, var reached])
            return await Pipeline.RestoreCommandTests.RunToBeKilledAsync(data, copy, point, reached);
        if (args is ["delete", var root, var kind, var id, var place, var arrived])
            return await Pipeline.DeletionTests.RunToBeKilledAsync(root, kind, id, place, arrived);
        if (args is ["info" or "videodownload" or "chatdownload", ..])
            return Sources.FakeTwitchDownloader.Run(args);
        if (args is ["-v", ..]) // in the place of ffprobe: hangs
            Thread.Sleep(TimeSpan.FromMinutes(10));
        await using var program = RunningProgram.Start(
            new ProgramStart(args[0], args[1..]) { OnOutput = Console.WriteLine, OnError = Console.WriteLine }, log: null);
        Console.WriteLine($"process {program.Id}");
        return (await program.Completion).ExitCode ?? 1;
    }
}
