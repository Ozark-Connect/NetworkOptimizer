using System.Text.Json.Nodes;

namespace NetworkOptimizer.Web.Services;

/// <summary>Moves stored floor plan shapes (walls, stairs) on the map.</summary>
public static class FloorPlanShift
{
    /// <summary>
    /// Adds the delta to every <c>points[].lat</c> and <c>points[].lng</c> of a JSON array of shapes. Edits the JSON in
    /// place, so every other field (materials, spans, colors, a stair's width) survives untouched. Property names match
    /// case-insensitively: the editor writes camelCase, and an import may have written PascalCase.
    /// Returns the input unchanged when it is empty or not a JSON array.
    /// </summary>
    public static string? ShiftPoints(string? json, double dLat, double dLng)
    {
        if (string.IsNullOrWhiteSpace(json)) return json;
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (System.Text.Json.JsonException) { return json; }
        if (root is not JsonArray shapes) return json;

        foreach (var shape in shapes.OfType<JsonObject>())
        {
            if (Get(shape, "points") is not JsonArray points) continue;
            foreach (var p in points.OfType<JsonObject>())
            {
                Shift(p, "lat", dLat);
                Shift(p, "lng", dLng);
            }
        }
        return root.ToJsonString();
    }

    private static JsonNode? Get(JsonObject o, string name)
    {
        foreach (var (key, value) in o)
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return value;
        return null;
    }

    private static void Shift(JsonObject o, string name, double delta)
    {
        foreach (var key in o.Select(kv => kv.Key).ToList())
        {
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (o[key] is JsonValue v && v.TryGetValue<double>(out var d)) o[key] = d + delta;
            return;
        }
    }
}
