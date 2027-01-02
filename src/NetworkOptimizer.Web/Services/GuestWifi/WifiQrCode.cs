namespace NetworkOptimizer.Web.Services.GuestWifi;

/// <summary>The text of a QR code that joins a Wi-Fi network, as phone cameras read it.</summary>
public static class WifiQrCode
{
    /// <summary>A network with no password, Enhanced Open included: a phone picks OWE on its own.</summary>
    public static string Open(string ssid, bool hidden) => $"WIFI:T:nopass;S:{Escape(ssid)};{Hidden(hidden)};";

    /// <summary>A WPA2 or WPA3 password network. WPA covers both: a phone picks the version the network offers.</summary>
    public static string WithPassword(string ssid, string password, bool hidden) =>
        $"WIFI:T:WPA;S:{Escape(ssid)};P:{Escape(password)};{Hidden(hidden)};";

    private static string Hidden(bool hidden) => hidden ? "H:true;" : "";

    private static string Escape(string value)
    {
        var text = new System.Text.StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\\' or ';' or ',' or ':' or '"') text.Append('\\');
            text.Append(c);
        }
        return text.ToString();
    }
}
