namespace NetworkOptimizer.Web.Services;

/// <summary>
/// What was typed to find a client, for every list of clients: a name (its words in any order), an address, a MAC
/// in whole or in part with any separators, or the MAC's vendor.
/// </summary>
public sealed class ClientSearch
{
    private readonly string _text;
    private readonly string[] _words;
    private readonly string _hex;
    private readonly string _vendor;

    public ClientSearch(string text)
    {
        _text = text.Trim();
        _words = _text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        _hex = MacQuery(_text);
        _vendor = VendorKey(_text);
    }

    /// <summary>True when the text names this client. <paramref name="others"/> are matched as typed (address, detail).</summary>
    public bool Matches(string name, string? mac, string? vendor, params string?[] others) =>
        _text.Length == 0
        || Contains(name, _text)
        || (_words.Length > 1 && _words.All(w => Contains(name, w)))
        || Contains(mac, _text)
        || others.Any(o => Contains(o, _text))
        || (_hex.Length > 0 && MacContains(HexDigits(mac ?? "")))
        || (_vendor.Length > 1 && VendorKey(vendor ?? "").Contains(_vendor, StringComparison.Ordinal));

    /// <summary>
    /// The typed hex, with any separator typed in it on a boundary between the MAC's pairs: "15:a" is not in
    /// 92:71:5a, though its digits are.
    /// </summary>
    private bool MacContains(string mac)
    {
        for (var at = mac.IndexOf(_hex, StringComparison.Ordinal); at >= 0; at = mac.IndexOf(_hex, at + 1, StringComparison.Ordinal))
        {
            var onBoundaries = true;
            var digits = 0;
            foreach (var c in _text)
            {
                if (Uri.IsHexDigit(c)) digits++;
                else onBoundaries &= (at + digits) % 2 == 0;
            }
            if (onBoundaries) return true;
        }
        return false;
    }

    private static bool Contains(string? value, string text) =>
        value != null && value.Contains(text, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The hex of a MAC with nothing else, so both sides of a comparison are separator-blind: a
    /// device is found by colons, dashes, dots, or none at all, in whole or in part, and an OUI on
    /// its own is simply a short prefix.
    /// </summary>
    private static string HexDigits(string value) =>
        new(value.Where(Uri.IsHexDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>
    /// A search read as a MAC, or empty when it is not one. Every character has to belong in a MAC:
    /// a name is full of hex letters, and stripping the rest of "Nora" leaves "a", which is in
    /// almost every address. Three digits in, so a single stray character cannot match the fleet; two once a
    /// separator is typed ("1c:", "1c-"), since only a MAC prefix is written that way.
    /// </summary>
    private static string MacQuery(string search)
    {
        foreach (var c in search)
            if (!Uri.IsHexDigit(c) && c is not (':' or '-' or '.' or ' '))
                return "";

        var hex = HexDigits(search);
        var separated = search.Trim().Any(c => c is ':' or '-' or '.');
        return hex.Length >= 3 || (separated && hex.Length >= 2) ? hex : "";
    }

    /// <summary>
    /// Letters and digits only, lowercased, for comparing a typed vendor against a registry name.
    /// Applied to the search side and to a copy of the name, never to the OUI data itself: "cisco"
    /// has to reach "Cisco Systems, Inc", and every Cisco prefix at once, without the punctuation
    /// and casing the registry ships deciding whether it does.
    /// </summary>
    private static string VendorKey(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
