using System.ComponentModel;
using System.Runtime.InteropServices;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;

// CMD-1: PowerShell does not wait for ClipForge.App (WinExe) and does not get its exit code, so commands live here.
try
{
    KillOnCloseJob.Enter(); // RUN-2
}
catch (Win32Exception)
{
    Console.WriteLine("Windows не дала связать помощников с программой; работа не начата");
    return Commands.Error;
}

using var stop = new CancellationTokenSource();
var ended = new ManualResetEventSlim();
// CMD-5. SIGHUP is the closed terminal: Windows ends the process as soon as the handler returns, or in 5 seconds.
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
using var close = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop);
try
{
    return await Commands.RunAsync(args, DataPointer.Find(Environment.GetEnvironmentVariable("CLIPFORGE_DATA"), AppContext.BaseDirectory), Console.Out, stop.Token);
}
catch (RefusedException e) // CMD-7
{
    Console.WriteLine(e.Message);
    return Commands.Error;
}
finally
{
    ended.Set();
}

void Stop(PosixSignalContext signal)
{
    signal.Cancel = true;
    stop.Cancel();
    if (signal.Signal == PosixSignal.SIGHUP)
        ended.Wait();
}
