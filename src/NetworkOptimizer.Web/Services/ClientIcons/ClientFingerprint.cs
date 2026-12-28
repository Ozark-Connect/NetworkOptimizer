using System.Net;
using NetworkOptimizer.Core;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.ClientIcons;

/// <summary>What UniFi Network identifies a client as. <see cref="Confidence"/> is null for a device the user picked.</summary>
public sealed record ClientFingerprint(string? Device, string? Type, string? Vendor, string? Os, int? Confidence)
{
    /// <summary>The client's identification, or null when the read says nothing (an offline client's row has none).</summary>
    [VendorSpecific("UniFi", "ai_icon names a custom icon's model and manufacturer; dev_id_override and dev_id key fingerprint dev_ids; dev_cat, dev_vendor, and os_name key its other tables")]
    public static ClientFingerprint? Of(UniFiClientResponse row, UniFiFingerprintDatabase? db)
    {
        // Never the fingerprint beside a custom icon: UniFi leaves it as it was when the user sets one. With no names it is
        // still an answer, so it replaces the identification kept from before the icon was set.
        if (ClientIconSource.Resolve(row)?.SiteOwned == true || ClientIconSource.HasUnreadableAiIcon(row))
            return new ClientFingerprint(Known(row.AiIcon?.Model), null, Known(row.AiIcon?.Manufacturer), null, null);
        // A UniFi product seen as a client names itself, and its icon comes from that, not from the fingerprint.
        if (row.IsUniFiDevice && Known(row.ProductModel) is { } product)
            return new ClientFingerprint(product, null, null, null, null);
        if (db == null) return null;
        var picked = row.DevIdOverride is > 0 && row.DevIdOverride != row.DevId;
        var entry = (row.DevIdOverride is > 0 ? row.DevIdOverride : row.DevId) is { } id ? db.DevIds.GetValueOrDefault(id.ToString()) : null;
        // Never the detected fields beside a picked device: they describe the guess the user replaced (an iPhone as a
        // desktop). Its entry's own OS is left out too: most entries carry a placeholder.
        var result = picked
            ? new ClientFingerprint(Known(entry?.Name), Known(Name(db.DevTypeIds, entry?.DevTypeId)), Known(Name(db.VendorIds, entry?.VendorId)), null, null)
            : new ClientFingerprint(Known(entry?.Name),
                Known(db.GetDeviceTypeName(row.DevCat) ?? Name(db.DevTypeIds, entry?.DevTypeId)),
                Known(db.GetVendorName(row.DevVendor) ?? Name(db.VendorIds, entry?.VendorId)),
                Known(Name(db.OsNameIds, row.OsName?.ToString())), row.Confidence is > 0 ? row.Confidence : null);
        return result.Device == null && result.Type == null && result.Vendor == null && result.Os == null ? null : result;
    }

    private static string? Name(Dictionary<string, string> names, string? id) => id == null ? null : names.GetValueOrDefault(id);

    /// <summary>The database's own "Others" says nothing.</summary>
    private static string? Known(string? name) =>
        string.IsNullOrWhiteSpace(name) || name.Trim().Equals("Others", StringComparison.OrdinalIgnoreCase) ? null : name.Trim();

    /// <summary>The icon's tooltip, as HTML with every value encoded. <paramref name="changeable"/> adds where to change it.</summary>
    public static string? TooltipHtml(ClientFingerprint? f, bool changeable)
    {
        var html = f == null ? "" : string.Concat(
            f.Device == null ? null : $"<div class='wifi-tooltip-header'>{WebUtility.HtmlEncode(f.Device)}</div>",
            Row("Type", f.Type), Row("Vendor", f.Vendor), Row("OS", f.Os), Row("Confidence", f.Confidence is { } c ? $"{c}%" : null));
        if (changeable) html += "<div class='wifi-tooltip-hint'>Change in UniFi Network</div>";
        return html.Length == 0 ? null : html;

        static string? Row(string label, string? value) => value == null ? null : $"<div>{label}: {WebUtility.HtmlEncode(value)}</div>";
    }
}
