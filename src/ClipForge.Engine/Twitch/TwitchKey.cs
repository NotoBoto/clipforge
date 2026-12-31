using System.Security.Cryptography;
using System.Text.Json;
using ClipForge.Engine.Data;

namespace ClipForge.Engine.Twitch;

/// <summary>SET-6: the key of the application. Rule 10: it is only in memory and in the folder of the secrets.</summary>
public sealed record TwitchKey(string ClientId, string ClientSecret)
{
    /// <summary>A record prints its fields; this one must not.</summary>
    public override string ToString() => nameof(TwitchKey);

    /// <returns>Null: not JSON or without the two fields.</returns>
    internal static TwitchKey? Parse(byte[] json)
    {
        try
        {
            using var parsed = JsonDocument.Parse(new MemoryStream(json)); // a stream: the mark of UTF-8 from Notepad is skipped
            return Field("client_id") is { } id && Field("client_secret") is { } secret ? new(id, secret) : null;

            string? Field(string name) => parsed.RootElement.TryGetProperty(name, out var field) && field.GetString()?.Trim() is { Length: > 0 } value ? value : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>SET-6: the open file twitch.json and the copy next to it that only this user of Windows can open (DPAPI).</summary>
internal sealed class KeyFiles(string folder)
{
    public string Open { get; } = Path.Combine(folder, "twitch.json");
    public string Copy { get; } = Path.Combine(folder, "twitch.key");

    /// <summary>The tests break the copy here.</summary>
    public Func<byte[], byte[]> Protect { get; init; } = open => ProtectedData.Protect(open, null, DataProtectionScope.CurrentUser);

    /// <returns>Null: no file. Empty: it does not open, which is the same as unreadable.</returns>
    public byte[]? ReadOpen()
    {
        try
        {
            return File.ReadAllBytes(Open);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>A copy that does not open (another PC, another user, damaged) is the same as none.</summary>
    /// <param name="last">What was read before: a file held by another program for a moment is not a lost key.</param>
    public TwitchKey? ReadCopy(TwitchKey? last)
    {
        try
        {
            return Decrypt(Copy);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
        catch (IOException)
        {
            return last;
        }
    }

    /// <summary>Written next to it, read back, put in place of the former one; at any failure the former one is whole.</summary>
    public void Save(TwitchKey key)
    {
        var part = ReadyFile.Part(Copy);
        try
        {
            File.WriteAllBytes(part, Protect(JsonSerializer.SerializeToUtf8Bytes(new { client_id = key.ClientId, client_secret = key.ClientSecret })));
            ReadyFile.Commit(Copy, path => Decrypt(path) == key ? null : "не читается обратно");
        }
        catch
        {
            try
            {
                File.Delete(part);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // It is encrypted too; the next copy is written over it.
            }

            throw;
        }
    }

    private static TwitchKey? Decrypt(string path)
    {
        var closed = File.ReadAllBytes(path);
        try
        {
            return TwitchKey.Parse(ProtectedData.Unprotect(closed, null, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
