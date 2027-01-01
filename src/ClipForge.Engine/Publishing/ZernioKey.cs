using System.Security.Cryptography;
using System.Text;
using ClipForge.Engine.Data;

namespace ClipForge.Engine.Publishing;

/// <summary>KEY-1, rules 9 and 10: as the key of Twitch, a file only this user of Windows can open (DPAPI), in the folder of the secrets.</summary>
internal static class ZernioKey
{
    /// <returns>Null: none, or it does not open (another PC, another user, damaged).</returns>
    public static string? Read(string folder)
    {
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(At(folder)), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>At any failure the former one is whole.</summary>
    public static void Save(string folder, string key)
    {
        File.WriteAllBytes(ReadyFile.Part(At(folder)), ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));
        ReadyFile.Commit(At(folder), _ => null);
    }

    public static void Delete(string folder) => File.Delete(At(folder));

    private static string At(string folder) => Path.Combine(folder, "zernio.key");
}
