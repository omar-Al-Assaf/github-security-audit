using System.Text.Json;

namespace Vanta.Persistence;

public static class CatalogCheckSettings
{
    public const string RepositoryReference = "repository";

    public static bool IsBranchCheck(string check) => check is "SC-04" or "SC-05" or "SC-06" or "SC-07" or "SC-08" or "SC-09";
    internal static bool IsActionsCheck(string check) => check is
        "SC-11" or "SC-12" or "SC-13" or "SC-14" or "SC-15" or "SC-16" or "SC-17";

    public static bool IsRepositoryCheck(string check) => IsActionsCheck(check)
        || check is "SC-18" or "SC-19" or "SC-20" or "SC-21" or "SC-22" or "SC-23";

    public static bool IsValid(string check, JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object)
            return false;
        if (!IsBranchCheck(check))
            return ValidRepositoryRequirement(check, settings);
        var properties = settings.EnumerateObject().ToArray();
        if (properties.Length != 1)
            return false;
        var property = properties[0];
        return check switch
        {
            "SC-04" => property is { Name: "blockBranchDeletion", Value.ValueKind: JsonValueKind.True },
            "SC-05" => property.Name == "contexts" && Names(property.Value, sources: false),
            "SC-06" => property.Name == "checks" && Names(property.Value, sources: true),
            "SC-07" => property is { Name: "dismissStaleApprovals", Value.ValueKind: JsonValueKind.True },
            "SC-08" => property is { Name: "requireLastPushApproval", Value.ValueKind: JsonValueKind.True },
            "SC-09" => property is { Name: "requireSignedCommits", Value.ValueKind: JsonValueKind.True },
            _ => false
        };
    }

    private static bool ValidRepositoryRequirement(string check, JsonElement settings)
    {
        var properties = settings.EnumerateObject().Select(property => property.Name).ToArray();
        if (properties.Distinct(StringComparer.Ordinal).Count() != properties.Length)
            return false;
        var action = IsActionsCheck(check);
        if (action && settings.TryGetProperty("allowDisabled", out var disabled) && !Boolean(disabled))
            return false;
        var fields = properties.Where(name => !action || name != "allowDisabled").ToArray();
        var actions = Text(Get(settings, "allowedActions"));
        return check switch
        {
            "SC-11" => Only("permissions") && Text(Get(settings, "permissions")) is "read" or "write",
            "SC-12" => Only("allowApproval") && Boolean(Get(settings, "allowApproval")),
            "SC-13" when actions is "all" or "local_only" => Only("allowedActions"),
            "SC-13" when actions == "selected" => Only("allowedActions", "githubOwnedAllowed", "verifiedAllowed", "patternsAllowed")
                && Boolean(Get(settings, "githubOwnedAllowed")) && Boolean(Get(settings, "verifiedAllowed"))
                && Strings(Get(settings, "patternsAllowed"), allowEmpty: true),
            "SC-14" => Only("requireShaPinning") && Get(settings, "requireShaPinning").ValueKind == JsonValueKind.True,
            "SC-15" => Only("allowSecrets") && Boolean(Get(settings, "allowSecrets")),
            "SC-16" => Only("allowWriteToken") && Boolean(Get(settings, "allowWriteToken")),
            "SC-17" => fields.Length > 0 && fields.All(field => field switch
            {
                "publicApproval" => Text(Get(settings, field)) is "first_time_contributors_new_to_github" or "first_time_contributors" or "all_external_contributors",
                "privateApproval" => Boolean(Get(settings, field)),
                _ => false
            }),
            "SC-18" => Only("approvedWriteKeyIds") && PositiveIds(Get(settings, "approvedWriteKeyIds")),
            "SC-19" => Only("visibility") && Text(Get(settings, "visibility")) is "public" or "private" or "internal",
            "SC-20" => Only("requireSecureTransport") && Get(settings, "requireSecureTransport").ValueKind == JsonValueKind.True,
            "SC-21" or "SC-22" => Only("enabled") && Get(settings, "enabled").ValueKind == JsonValueKind.True,
            "SC-23" => Only("maxAgeDays", "states") && DaysBySeverity(Get(settings, "maxAgeDays"))
                && Strings(Get(settings, "states")) && Get(settings, "states").EnumerateArray().All(
                    state => Text(state) is "open" or "fixed" or "dismissed" or "auto_dismissed"),
            "SC-24" => (Only("toolName", "category", "maxAgeDays") && ValidText(Get(settings, "toolName"))
                || Only("toolGuid", "category", "maxAgeDays") && Guid.TryParseExact(Text(Get(settings, "toolGuid")), "D", out _))
                && ValidText(Get(settings, "category")) && WholeDays(Get(settings, "maxAgeDays")),
            _ => false
        };

        bool Only(params string[] names) => fields.Length == names.Length && fields.All(names.Contains);
    }

    private static JsonElement Get(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ValidText(JsonElement value) => Text(value) is { } text
        && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl);

    private static bool Boolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private static bool WholeDays(JsonElement value) => value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var days) && days > 0;

    private static bool DaysBySeverity(JsonElement value) => value.ValueKind == JsonValueKind.Object
        && value.EnumerateObject().Any()
        && value.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() == value.EnumerateObject().Count()
        && value.EnumerateObject().All(property => property.Name is "low" or "medium" or "high" or "critical" && WholeDays(property.Value));

    private static bool Strings(JsonElement value, bool allowEmpty = false) => value.ValueKind == JsonValueKind.Array
        && (allowEmpty || value.GetArrayLength() > 0) && value.EnumerateArray().All(ValidText)
        && value.EnumerateArray().Select(Text).Distinct(StringComparer.Ordinal).Count() == value.GetArrayLength();

    private static bool PositiveIds(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
            return false;
        var ids = new HashSet<long>();
        return value.EnumerateArray().All(entry => entry.ValueKind == JsonValueKind.Number
            && entry.TryGetInt64(out var id) && id > 0 && ids.Add(id));
    }

    private static bool Names(JsonElement value, bool sources)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            var name = item;
            if (sources && (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 2
                || !item.TryGetProperty("context", out name)
                || !item.TryGetProperty("appId", out var app) || app.ValueKind != JsonValueKind.Number
                || !app.TryGetInt64(out var appId) || appId <= 0))
                return false;
            if (name.ValueKind != JsonValueKind.String || name.GetString() is not { } context
                || string.IsNullOrWhiteSpace(context) || context.Any(char.IsControl) || !seen.Add(context))
                return false;
        }
        return true;
    }
}
