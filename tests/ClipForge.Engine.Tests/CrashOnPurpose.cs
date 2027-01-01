using System.Runtime.InteropServices;

namespace ClipForge.Engine.Tests;

/// <summary>Probe, not for merging: the crash of a thread that ends, and a page of a library that createdump cannot read.</summary>
[TestClass]
public class CrashOnPurpose
{
    private delegate void Callback(nint data);

    private static readonly Callback Late = _ => GC.KeepAlive(new object());

    [DllImport("kernel32.dll")]
    private static extern uint FlsAlloc(nint callback);

    [DllImport("kernel32.dll")]
    private static extern bool FlsSetValue(uint index, nint data);

    [DllImport("kernel32.dll")]
    private static extern bool VirtualProtect(nint at, nint size, uint protection, out uint former);

    [TestMethod]
    public void TheThreadEndsTheProcess()
    {
        Thread.Sleep(3000);
        HideData(NativeLibrary.Load("winmm.dll"));
        var index = FlsAlloc(Marshal.GetFunctionPointerForDelegate(Late));
        var thread = new Thread(() => FlsSetValue(index, 1));
        thread.Start();
        thread.Join();
    }

    [TestMethod]
    public void AnotherOneIsAtWork() => Thread.Sleep(60000);

    private static void HideData(nint module)
    {
        var header = module + Marshal.ReadInt32(module, 0x3C);
        var sections = header + 24 + Marshal.ReadInt16(header, 20);
        for (var i = 0; i < Marshal.ReadInt16(header, 6); i++)
        {
            var section = sections + i * 40;
            if (Marshal.PtrToStringAnsi(section, 5) == ".data")
                Assert.IsTrue(VirtualProtect(module + Marshal.ReadInt32(section, 12), Marshal.ReadInt32(section, 8), 1, out _));
        }
    }
}
