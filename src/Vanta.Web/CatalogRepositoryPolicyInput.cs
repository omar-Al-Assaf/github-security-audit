using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net;
using Vanta.Persistence;

namespace Vanta.Web;

internal sealed record CatalogRepositoryPolicyInput(Dictionary<string, string> Fields)
{
    private static readonly Dictionary<string, string[]> FieldsByCheck = new()
    {
        ["SC-11"] = ["permissions"],
        ["SC-12"] = ["allowApproval"],
        ["SC-13"] = ["allowedActions", "githubOwnedAllowed", "verifiedAllowed", "patternsAllowed"],
        ["SC-14"] = ["requireShaPinning"],
        ["SC-15"] = ["allowSecrets"],
        ["SC-16"] = ["allowWriteToken"],
        ["SC-17"] = ["publicApproval", "privateApproval"],
        ["SC-18"] = ["approvedWriteKeyIds"],
        ["SC-19"] = ["visibility"],
        ["SC-20"] = ["requireSecureTransport"],
        ["SC-21"] = ["enabled"],
        ["SC-22"] = ["enabled"],
        ["SC-23"] = ["low", "medium", "high", "critical", "states"],
        ["SC-24"] = ["toolName", "toolGuid", "category", "maxAgeDays"]
    };

    public static IEnumerable<string> Checks => FieldsByCheck.Keys;
    internal static string Label(string key) => key switch
    {
        "permissions" => "الصلاحية الافتراضية",
        "allowApproval" => "السماح باعتماد طلبات الدمج",
        "allowedActions" => "مصادر Actions",
        "githubOwnedAllowed" => "السماح بإجراءات GitHub",
        "verifiedAllowed" => "السماح بالناشرين الموثقين",
        "patternsAllowed" => "أنماط المصادر المسموحة، نمط لكل سطر",
        "requireShaPinning" => "اشتراط التثبيت إلى SHA",
        "allowSecrets" => "السماح بإرسال الأسرار",
        "allowWriteToken" => "السماح بإرسال رمز كتابة",
        "publicApproval" => "الاعتماد في المستودعات العامة",
        "privateApproval" => "اشتراط الاعتماد في المستودعات الخاصة",
        "approvedWriteKeyIds" => "مفاتيح النشر المعتمدة للكتابة، معرّف لكل سطر",
        "visibility" => "ظهور المستودع",
        "requireSecureTransport" => "اشتراط HTTPS والتحقق من TLS",
        "enabled" => "اشتراط تفعيل الخدمة",
        "allowDisabled" => "السماح بتعطيل Actions",
        "low" => "منخفضة",
        "medium" => "متوسطة",
        "high" => "عالية",
        "critical" => "حرجة",
        "maxAgeDays" => "الحد الأقصى للعمر بالأيام",
        "maxAgeDaysBySeverity" => "مهلة كل شدة بالأيام",
        "states" => "حالات التنبيهات",
        "category" => "فئة التحليل",
        "toolName" => "اسم أداة التحليل",
        "toolGuid" => "معرّف الأداة البديل عن الاسم",
        _ => key
    };

    private static string[] Options(string field) => field switch
    {
        "allowedActions" => ["all", "local_only", "selected"],
        "permissions" => ["read", "write"],
        "visibility" => ["public", "private", "internal"],
        "publicApproval" => ["all_external_contributors", "first_time_contributors", "first_time_contributors_new_to_github"],
        "states" => ["open", "fixed", "dismissed", "auto_dismissed"],
        "allowDisabled" or "allowApproval" or "githubOwnedAllowed" or "verifiedAllowed" or "allowSecrets"
            or "allowWriteToken" or "privateApproval" => ["true", "false"],
        "enabled" or "requireSecureTransport" or "requireShaPinning" => ["true"],
        _ => []
    };

    internal static string Choice(string value) => value switch
    {
        "true" => "نعم",
        "false" => "لا",
        "all" => "جميع المصادر",
        "local_only" => "المصادر المحلية",
        "selected" => "مصادر محددة",
        "read" => "قراءة",
        "write" => "كتابة",
        "private" => "خاص",
        "internal" => "داخلي",
        "public" => "عام",
        "open" => "مفتوح",
        "fixed" => "عولج",
        "dismissed" => "مستبعد",
        "auto_dismissed" => "مستبعد تلقائيًا",
        "first_time_contributors" => "المساهمون لأول مرة",
        "all_external_contributors" => "كل المساهمين الخارجيين",
        "first_time_contributors_new_to_github" => "المساهمون لأول مرة الجدد على GitHub",
        _ => value
    };
    private static IEnumerable<string> Keys(string check) => string.CompareOrdinal(check, "SC-17") <= 0
        ? FieldsByCheck[check].Append("allowDisabled") : FieldsByCheck[check];

    public static string Editor(string check, string title, string? saved)
    {
        JsonObject? data;
        try { data = saved is null ? null : JsonNode.Parse(saved) as JsonObject; }
        catch (JsonException) { data = new JsonObject(); }
        var html = new System.Text.StringBuilder($"<details{(data is null ? "" : " open")}><summary>{title}</summary><label><input type='checkbox' name='use-{check}'{(data is null ? "" : " checked")}> تضمين الضابط في هذه السياسة</label>");
        foreach (var field in Keys(check))
        {
            var days = check == "SC-23" && field != "states";
            var node = days ? (data?["maxAgeDays"] as JsonObject)?[field] : data?[field];
            var values = node is JsonArray arr ? arr.Select(x => x?.ToString() ?? "").ToArray() : new[] { node?.ToString() ?? "" };
            var name = $"{check}-{field}";
            var options = Options(field);
            html.Append($"<label>{Label(field)}{(days ? " (أيام)" : "")} ");
            if (options.Length > 0)
            {
                html.Append($"<select name='{name}'{(field == "states" ? " multiple" : "")}>");
                if (field != "states") html.Append("<option value=''>غير محدد</option>");
                foreach (var opt in options)
                    html.Append($"<option value='{opt}'{(values.Contains(opt, StringComparer.OrdinalIgnoreCase) ? " selected" : "")}>{Choice(opt)}</option>");
                html.Append("</select>");
            }
            else if (field is "patternsAllowed" or "approvedWriteKeyIds")
                html.Append($"<textarea name='{name}' dir='ltr'>{WebUtility.HtmlEncode(string.Join("\n", values))}</textarea>");
            else
                html.Append($"<input name='{name}' {(days || field == "maxAgeDays" ? "type='number' min='1'" : "dir='ltr'")} value='{WebUtility.HtmlEncode(values[0])}'>");
            html.Append("</label>");
        }
        return html.Append("</details>").ToString();
    }

    public static CatalogRepositoryPolicyInput? Read(IFormCollection form)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var check in Checks)
        {
            var value = form["policy-" + check];
            if (form.ContainsKey("use-" + check))
            {
                if (value.Count > 0) return null;
                var data = new JsonObject();
                var days = new JsonObject();
                foreach (var field in Keys(check))
                {
                    var posted = form[$"{check}-{field}"];
                    if (field != "states" && posted.Count > 1) return null;
                    var input = posted.ToString().Trim();
                    if (field == "states") data[field] = JsonSerializer.SerializeToNode(posted.ToArray());
                    else if (check == "SC-23" && input.Length > 0)
                        days[field] = Number(input);
                    else if (field == "approvedWriteKeyIds" || field == "patternsAllowed" && data["allowedActions"]?.ToString() == "selected")
                    {
                        var list = new JsonArray();
                        foreach (var item in input.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            list.Add(field == "approvedWriteKeyIds" ? Number(item) : JsonValue.Create(item));
                        data[field] = list;
                    }
                    else if (input.Length > 0)
                    {
                        if (field is "githubOwnedAllowed" or "verifiedAllowed" or "patternsAllowed" && data["allowedActions"]?.ToString() != "selected") continue;
                        data[field] = field == "maxAgeDays" ? Number(input)
                            : Options(field).Contains("true") && bool.TryParse(input, out var flag) ? JsonValue.Create(flag) : JsonValue.Create(input);
                    }
                }
                if (check == "SC-23") data["maxAgeDays"] = days;
                fields.Add(check, data.ToJsonString());
                continue;
            }
            if (value.Count > 1)
                return null;
            if (value.Count == 1 && !string.IsNullOrWhiteSpace(value[0]))
                fields.Add(check, value.ToString());
        }
        return new(fields);
    }

    private static JsonNode? Number(string text) => long.TryParse(text, out var n) ? JsonValue.Create(n) : JsonValue.Create(text);

    public static CatalogRepositoryPolicyInput FromVersion(JsonElement version) => new(Checks
        .Where(check => version.ValueKind == JsonValueKind.Object && version.TryGetProperty(check, out var settings)
            && CatalogCheckSettings.IsValid(check, settings))
        .ToDictionary(check => check, check => version.GetProperty(check).GetRawText(), StringComparer.Ordinal));

    public CatalogRepositoryPolicyInput ForChecks(IReadOnlyCollection<string> checks) =>
        new(Fields.Where(pair => checks.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));

    public string? AddRequirements(Dictionary<string, object> requirements)
    {
        foreach (var (check, value) in Fields)
        {
            try
            {
                using var settings = JsonDocument.Parse(value);
                if (!FieldsByCheck.ContainsKey(check) || !CatalogCheckSettings.IsValid(check, settings.RootElement))
                    return $"تحقق من الحقول المطلوبة في {check}.";
                requirements.Add(check, settings.RootElement.Clone());
            }
            catch (JsonException)
            {
                return $"أدخل إعدادات {check} بصيغة JSON صحيحة.";
            }
        }
        return null;
    }
}
