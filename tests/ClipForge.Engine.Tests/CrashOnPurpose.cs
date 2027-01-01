using System.Runtime.InteropServices;

namespace ClipForge.Engine.Tests;

/// <summary>Probe, not for merging: managed code is called when the runtime has already let the thread go.</summary>
[TestClass]
public class CrashOnPurpose
{
    private delegate void Callback(nint data);

    private static readonly Callback Late = _ => GC.KeepAlive(new object());

    [DllImport("kernel32.dll")]
    private static extern uint FlsAlloc(nint callback);

    [DllImport("kernel32.dll")]
    private static extern bool FlsSetValue(uint index, nint data);

    [TestMethod]
    public void TheThreadEndsTheProcess()
    {
        Thread.Sleep(3000);
        var index = FlsAlloc(Marshal.GetFunctionPointerForDelegate(Late));
        var thread = new Thread(() => FlsSetValue(index, 1));
        thread.Start();
        thread.Join();
        Thread.Sleep(10000);
    }

    [TestMethod]
    public void AnotherOneIsAtWork() => Thread.Sleep(20000);
}
