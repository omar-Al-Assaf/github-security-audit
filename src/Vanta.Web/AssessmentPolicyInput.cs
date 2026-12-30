using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Primitives;
using Vanta.Persistence;

namespace Vanta.Web;

internal sealed record BypassApprovalFields(
    string RulesetId, string SourceType, string Source, string ActorType, string ActorId, string BypassMode)
{
    public static BypassApprovalFields Empty { get; } = new("", "", "", "", "", "");

    public bool IsEmpty => string.IsNullOrWhiteSpace(RulesetId) && string.IsNullOrWhiteSpace(SourceType)
        && string.IsNullOrWhiteSpace(Source) && string.IsNullOrWhiteSpace(ActorType)
        && string.IsNullOrWhiteSpace(ActorId) && string.IsNullOrWhiteSpace(BypassMode);
}

internal sealed record AssessmentPolicyInput(string Name, bool RequirePullRequest, string RequiredApprovals,
    bool BlockForcePush, bool CheckBypass, IReadOnlyList<BypassApprovalFields> BypassApprovals,
    CatalogBranchPolicyInput? BranchChecks = null, CatalogRepositoryPolicyInput? AdditionalChecks = null)
{
    public static AssessmentPolicyInput Empty { get; } = new("", false, "", false, false, []);

    public static AssessmentPolicyInput? Read(IFormCollection form)
    {
        var name = form["name"];
        var approvals = form["requiredApprovals"];
        if (name.Count > 1 || approvals.Count > 1
            || !ReadCheckbox(form["requirePullRequest"], out var requirePullRequest)
            || !ReadCheckbox(form["blockForcePush"], out var blockForcePush)
            || !ReadCheckbox(form["checkBypass"], out var checkBypass)
            || CatalogBranchPolicyInput.Read(form) is not { } branchChecks
            || CatalogRepositoryPolicyInput.Read(form) is not { } additionalChecks)
            return null;

        var rulesetIds = form["rulesetId"];
        var sourceTypes = form["sourceType"];
        var sources = form["source"];
        var actorTypes = form["actorType"];
        var actorIds = form["actorId"];
        var modes = form["bypassMode"];
        var count = rulesetIds.Count;
        if (sourceTypes.Count != count || sources.Count != count || actorTypes.Count != count
            || actorIds.Count != count || modes.Count != count)
            return null;

        var rows = new BypassApprovalFields[count];
        for (var index = 0; index < count; index++)
            rows[index] = new(rulesetIds[index] ?? "", sourceTypes[index] ?? "", sources[index] ?? "",
                actorTypes[index] ?? "", actorIds[index] ?? "", modes[index] ?? "");

        return new(name.ToString(), requirePullRequest, approvals.ToString(), blockForcePush, checkBypass, rows, branchChecks, additionalChecks);
    }

    public static AssessmentPolicyInput FromVersion(PolicyVersion version)
    {
        var requirements = version.Requirements;
        var approvals = ReadApprovalCount(Property(requirements, "SC-02"));
        var bypass = Property(Property(requirements, "SC-10"), "approvedBypassActors");
        var bypassSelected = TryReadBypassFields(bypass, out var rows);

        return new(version.Name ?? "",
            Property(Property(requirements, "SC-01"), "requirePullRequest").ValueKind == JsonValueKind.True,
            approvals,
            Property(Property(requirements, "SC-03"), "blockForcePush").ValueKind == JsonValueKind.True,
            bypassSelected, rows, CatalogBranchPolicyInput.FromVersion(requirements), CatalogRepositoryPolicyInput.FromVersion(requirements));
    }

    public string? Validate(out JsonElement requirements)
    {
        requirements = default;
        var name = Name.Trim();
        if (name.Length == 0 || name.Contains('\0'))
            return "أدخل اسمًا صالحًا للسياسة.";

        var checks = new Dictionary<string, object>();
        if (RequirePullRequest)
            checks.Add("SC-01", new { RequirePullRequest = true });
        if (!string.IsNullOrWhiteSpace(RequiredApprovals))
        {
            if (!int.TryParse(RequiredApprovals.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var approvals))
                return "أدخل الحد الأدنى للموافقات (SC-02) عددًا صحيحًا من 0 إلى 2147483647.";
            checks.Add("SC-02", new { RequiredApprovals = approvals });
        }
        if (BlockForcePush)
            checks.Add("SC-03", new { BlockForcePush = true });

        if (ValidateBypassApprovals(out var bypassApprovals) is { } bypassError)
            return bypassError;
        if (CheckBypass)
            checks.Add("SC-10", new { ApprovedBypassActors = bypassApprovals });
        if (BranchChecks?.AddRequirements(checks) is { } branchError)
            return branchError;
        if (AdditionalChecks?.AddRequirements(checks) is { } checkError)
            return checkError;

        if (checks.Count == 0)
            return "اختر فحصًا واحدًا على الأقل.";
        requirements = JsonSerializer.SerializeToElement(checks, JsonSerializerOptions.Web);
        return null;
    }

    private string? ValidateBypassApprovals(out IReadOnlyList<BypassApproval> approvals)
    {
        var parsed = new List<BypassApproval>();
        approvals = parsed;
        var rows = BypassApprovals.Count(row => !row.IsEmpty);
        if (rows > 0 && !CheckBypass)
            return "فعّل فحص اعتماد الاستثناءات (SC-10) أو أزل بيانات الاستثناءات المدخلة.";

        for (var index = 0; index < BypassApprovals.Count; index++)
        {
            var row = BypassApprovals[index];
            if (row.IsEmpty)
                continue;
            var source = row.Source.Trim();
            var mode = row.BypassMode.Trim();
            var position = $"الاستثناء {index + 1}";
            if (!TryPositiveId(row.RulesetId, out var rulesetId))
                return $"أدخل معرّف مجموعة قواعد موجبًا في {position}.";
            if (row.SourceType is not ("Repository" or "Organization" or "Enterprise")
                || source.Length == 0 || source.Contains('\0'))
                return $"حدّد نوع المصدر واسمه في {position}.";
            if (!ReadActorId(row.ActorType, row.ActorId, out var actorId))
                return $"تحقّق من نوع الطرف ومعرّفه في {position}.";
            if (mode is not ("" or "always" or "pull_request" or "exempt"))
                return $"اختر وضع تجاوز صالحًا في {position}.";

            var approval = new BypassApproval(rulesetId, row.SourceType, source, row.ActorType,
                actorId, mode.Length == 0 ? null : mode);
            if (parsed.Any(existing => existing.Overlaps(approval)))
                return $"يتكرر اعتماد الطرف ووضع تجاوزه في {position}.";
            parsed.Add(approval);
        }

        return null;
    }

    private static bool ReadCheckbox(StringValues field, out bool selected)
    {
        selected = field.Count == 1 && field[0] == "true";
        return selected || field.Count == 0;
    }

    private static bool TryPositiveId(string value, out long id) =>
        long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

    private static bool ReadActorId(string type, string value, out long? actorId)
    {
        actorId = null;
        if (type is "OrganizationAdmin" or "DeployKey" or "EnterpriseOwner")
            return string.IsNullOrWhiteSpace(value);
        if (type is not ("Integration" or "RepositoryRole" or "Team" or "User" or "EnterpriseRole")
            || !TryPositiveId(value, out var id))
            return false;
        actorId = id;
        return true;
    }

    private static string ReadApprovalCount(JsonElement check)
    {
        if (check.ValueKind != JsonValueKind.Object)
            return "";
        var value = check.EnumerateObject().LastOrDefault(property =>
            string.Equals(property.Name, "requiredApprovals", StringComparison.OrdinalIgnoreCase)).Value;
        return NumberText(value);
    }

    private static bool TryReadBypassFields(JsonElement bypass, out IReadOnlyList<BypassApprovalFields> fields)
    {
        fields = [];
        if (bypass.ValueKind != JsonValueKind.Array)
            return false;

        var rows = new List<BypassApprovalFields>();
        foreach (var row in bypass.EnumerateArray())
        {
            var rulesetId = Property(row, "rulesetId");
            var sourceType = StringText(Property(row, "sourceType"));
            var source = StringText(Property(row, "source"));
            var actorType = StringText(Property(row, "actorType"));
            var actorIdValue = Property(row, "actorId");
            var actorId = actorType is "OrganizationAdmin" or "EnterpriseOwner" ? "" : NumberText(actorIdValue);
            var modeValue = Property(row, "bypassMode");
            var mode = StringText(modeValue);

            if (rulesetId.ValueKind != JsonValueKind.Number || !TryPositiveId(NumberText(rulesetId), out _)
                || sourceType is not ("Repository" or "Organization" or "Enterprise") || string.IsNullOrWhiteSpace(source)
                || (actorType == "DeployKey" && actorIdValue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                || !ReadActorId(actorType, actorId, out _)
                || (actorId.Length > 0 && actorIdValue.ValueKind != JsonValueKind.Number)
                || (modeValue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                    && mode is not ("always" or "pull_request" or "exempt")))
                return false;

            rows.Add(new(NumberText(rulesetId), sourceType, source, actorType, actorId, mode));
        }

        fields = rows;
        return true;
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string StringText(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static string NumberText(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number ? value.GetRawText() : StringText(value);

    private sealed record BypassApproval(long RulesetId, string SourceType, string Source, string ActorType,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ActorId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BypassMode)
    {
        public bool Overlaps(BypassApproval other) => RulesetId == other.RulesetId && SourceType == other.SourceType
            && string.Equals(Source, other.Source, StringComparison.OrdinalIgnoreCase) && ActorType == other.ActorType
            && ActorId == other.ActorId && (BypassMode is null || other.BypassMode is null || BypassMode == other.BypassMode);
    }
}
