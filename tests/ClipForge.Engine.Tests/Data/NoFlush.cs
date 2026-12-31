using System.Runtime.InteropServices;
using SQLitePCL;

namespace ClipForge.Engine.Tests.Data;

/// <summary>
/// SQLite in the process of the tests does not wait for the disk: hundreds of small bases took half the time of the CI.
/// The settings of the base stay as they are (DB-1), and a killed process loses nothing by it: only a power cut would.
/// </summary>
[TestClass]
public static class NoFlush
{
    private const int SetSystemCallOffset = 144; // sqlite3_vfs.xSetSystemCall of sqlite3.h, 64 bits

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetSystemCall(nint vfs, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint call);

    [AssemblyInitialize]
    public static void Set(TestContext _)
    {
        Batteries_V2.Init();
        var vfs = FindVfs(0);
        var set = Marshal.GetDelegateForFunctionPointer<SetSystemCall>(Marshal.ReadIntPtr(vfs, SetSystemCallOffset));
        // GetFileType also takes one handle, changes nothing and is not 0 for a file: "flushed".
        var nothing = NativeLibrary.GetExport(NativeLibrary.Load("kernel32.dll"), "GetFileType");
        Assert.AreEqual(raw.SQLITE_OK, set(vfs, "FlushFileBuffers", nothing));
    }

    [DllImport("e_sqlite3", EntryPoint = "sqlite3_vfs_find", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint FindVfs(nint name);
}
