using System.Text.RegularExpressions;

namespace ClipForge.Engine.Logs;

/// <summary>
/// LOG-2: takes out addresses and what is signed in them. It knows only addresses: speech and chat
/// look like any other words, so our own code must not write them at all.
/// </summary>
public static partial class AddressFilter
{
    public static string Clean(string line) => Secret().Replace(Address().Replace(line, "<address>"), "$1$2<hidden>");

    [GeneratedRegex(@"[a-z][a-z0-9+.-]{1,20}(?:://|%3A%2F%2F)[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Address();

    // token=…, sig=…, "signature": "…", nauthsig%3D…; for "Authorization: Bearer …" and
    // "token": {…} the rest of the line.
    [GeneratedRegex(
        @"(authorization\\?[""']?\s*[:=]\s*).+|((?:token|sig|signature|nauth|oauth)\\?[""']?\s*(?:=|:|%3D)\s*)(?:[{\[].*|""(?:\\.|[^""\\])*""?|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Secret();
}
