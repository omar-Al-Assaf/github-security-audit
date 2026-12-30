using System.Text.Json;

namespace Vanta.Persistence;

public static class StatusCheckEvidence
{
    public static Dictionary<string, HashSet<long?>>? Read(JsonElement observed)
    {
        if (observed.ValueKind != JsonValueKind.Array) return null;
        var sources = new Dictionary<string, HashSet<long?>>(StringComparer.Ordinal);
        foreach (var entry in observed.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("context", out var name)
                || name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString())
                || !entry.TryGetProperty("appId", out var app)) return null;

            long? id = null;
            if (app.ValueKind != JsonValueKind.Null)
            {
                if (app.ValueKind != JsonValueKind.Number || !app.TryGetInt64(out var number) || number is 0 or < -1)
                    return null;
                id = number;
            }
            var context = name.GetString()!;
            if (!sources.TryGetValue(context, out var ids)) sources.Add(context, ids = []);
            ids.Add(id);
        }
        return sources;
    }

    public static bool Agree(JsonElement first, JsonElement second)
    {
        var left = Read(first);
        var right = Read(second);
        return left is not null && right is not null && left.Count == right.Count
            && left.All(pair => right.TryGetValue(pair.Key, out var ids) && ids.SetEquals(pair.Value));
    }
}
