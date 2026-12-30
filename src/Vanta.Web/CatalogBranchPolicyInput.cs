using System.Globalization;
using System.Text.Json;
using Vanta.Persistence;

namespace Vanta.Web;

internal sealed record CatalogBranchPolicyInput(bool BlockDeletion, string Contexts, string Apps,
    bool DismissStaleApprovals, bool RequireLastPushApproval, bool RequireSignedCommits)
{
    public static CatalogBranchPolicyInput Empty { get; } = new(false, "", "", false, false, false);

    public static CatalogBranchPolicyInput? Read(IFormCollection form)
    {
        string[] fields = ["blockBranchDeletion", "statusContexts", "statusCheckApps", "dismissStaleApprovals",
            "requireLastPushApproval", "requireSignedCommits"];
        if (fields.Any(field => form[field].Count > 1)
            || fields.Where(field => field is not ("statusContexts" or "statusCheckApps"))
                .Any(field => form[field].Count == 1 && form[field][0] != "true"))
            return null;
        var apps = form["statusCheckApps"].ToString();
        var names = form["checkContext"];
        var ids = form["checkAppId"];
        if (names.Count != ids.Count || names.Count > 0 && form.ContainsKey("statusCheckApps")) return null;
        if (names.Count > 0)
        {
            var pairs = new List<string>();
            for (var i = 0; i < names.Count; i++)
            {
                var name = names[i]?.Trim() ?? "";
                var id = ids[i]?.Trim() ?? "";
                if (name.Any(char.IsControl) || id.Any(c => !char.IsAsciiDigit(c))) return null;
                if (name.Length > 0 || id.Length > 0) pairs.Add(name + "=" + id);
            }
            apps = string.Join("\n", pairs);
        }
        return new(form["blockBranchDeletion"].Count == 1, form["statusContexts"].ToString(), apps,
            form["dismissStaleApprovals"].Count == 1, form["requireLastPushApproval"].Count == 1, form["requireSignedCommits"].Count == 1);
    }

    public static CatalogBranchPolicyInput FromVersion(JsonElement version)
    {
        JsonElement Get(string check) => version.ValueKind == JsonValueKind.Object
            && version.TryGetProperty(check, out var value) && CatalogCheckSettings.IsValid(check, value) ? value : default;
        var contexts = Get("SC-05");
        var apps = Get("SC-06");
        return new(Get("SC-04").ValueKind != JsonValueKind.Undefined,
            contexts.ValueKind == JsonValueKind.Undefined ? "" : string.Join("\n", contexts.GetProperty("contexts").EnumerateArray().Select(value => value.GetString())),
            apps.ValueKind == JsonValueKind.Undefined ? "" : string.Join("\n", apps.GetProperty("checks").EnumerateArray().Select(check =>
                $"{check.GetProperty("context").GetString()}={check.GetProperty("appId").GetInt64().ToString(CultureInfo.InvariantCulture)}")),
            Get("SC-07").ValueKind != JsonValueKind.Undefined, Get("SC-08").ValueKind != JsonValueKind.Undefined,
            Get("SC-09").ValueKind != JsonValueKind.Undefined);
    }

    public CatalogBranchPolicyInput ForChecks(IReadOnlyCollection<string> checks) => new(
        BlockDeletion && checks.Contains("SC-04"), checks.Contains("SC-05") ? Contexts : "", checks.Contains("SC-06") ? Apps : "",
        DismissStaleApprovals && checks.Contains("SC-07"), RequireLastPushApproval && checks.Contains("SC-08"),
        RequireSignedCommits && checks.Contains("SC-09"));

    public string? AddRequirements(Dictionary<string, object> requirements)
    {
        if (BlockDeletion)
            requirements.Add("SC-04", new { BlockBranchDeletion = true });
        var contexts = Lines(Contexts);
        if (contexts.Length > 0)
        {
            var value = new { Contexts = contexts.Order(StringComparer.Ordinal).ToArray() };
            if (!CatalogCheckSettings.IsValid("SC-05", JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web)))
                return "أدخل أسماء فحوص حالة صالحة وغير مكررة في SC-05.";
            requirements.Add("SC-05", value);
        }
        var apps = Lines(Apps);
        if (apps.Length > 0)
        {
            var checks = new List<StatusApp>();
            foreach (var line in apps)
            {
                var separator = line.LastIndexOf('=');
                if (separator <= 0 || !long.TryParse(line.AsSpan(separator + 1).Trim(), NumberStyles.None,
                        CultureInfo.InvariantCulture, out var id) || id <= 0)
                    return "أدخل اسم كل فحص ومعرّف تطبيق GitHub الموجب المرتبط به في SC-06.";
                checks.Add(new(line[..separator].Trim(), id));
            }
            var value = new { Checks = checks.OrderBy(check => check.Context, StringComparer.Ordinal).ToArray() };
            if (!CatalogCheckSettings.IsValid("SC-06", JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web)))
                return "أدخل اسمًا واحدًا غير مكرر لكل مصدر في SC-06.";
            requirements.Add("SC-06", value);
        }
        if (DismissStaleApprovals)
            requirements.Add("SC-07", new { DismissStaleApprovals = true });
        if (RequireLastPushApproval)
            requirements.Add("SC-08", new { RequireLastPushApproval = true });
        if (RequireSignedCommits)
            requirements.Add("SC-09", new { RequireSignedCommits = true });
        return null;
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    private sealed record StatusApp(string Context, long AppId);
}
