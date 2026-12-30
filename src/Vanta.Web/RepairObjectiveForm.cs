using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Vanta.GitHub;
using Vanta.Persistence;

namespace Vanta.Web;

public static partial class Program
{
    private static readonly (string Code, string Label)[] RepairOperations =
    [
        ("FastForward","الدفع العادي"), ("ForcePush","الدفع القسري"), ("DeleteBranch","حذف مرجع الفرع"),
        ("PullRequestUnapproved","دمج طلب بلا موافقة"), ("PullRequestApproved","دمج طلب بموافقة واحدة"),
        .. RepairObjectives.MergeOperations.Skip(2).Select((code, i) => (code, $"دمج طلب بعد {i + 2} موافقات مؤهلة"))
    ];

    private static string[] PolicyDenials(JsonElement result)
    {
        if (result.GetProperty("verdict").GetString() != "Violated") return [];
        var required = result.GetProperty("required");
        return result.GetProperty("check").GetString() switch
        {
            "SC-01" when required.ValueKind == JsonValueKind.True => ["FastForward", "ForcePush"],
            "SC-02" when required.ValueKind == JsonValueKind.Number && required.GetInt32() is >= 1 and <= 10 => [RepairObjectives.MergeOperations[required.GetInt32() - 1]],
            "SC-04" when required.ValueKind == JsonValueKind.Object && required.TryGetProperty("blockBranchDeletion", out var block)
                && block.ValueKind == JsonValueKind.True => ["DeleteBranch"],
            "SC-03" when required.ValueKind == JsonValueKind.True => ["ForcePush"],
            _ => []
        };
    }

    private static string ObjectiveEditor(string target, AntiforgeryTokenSet token, RepairObjectiveVersion? latest,
        int previousRevision, JsonElement result)
    {
        var saved = latest?.Specification;
        var html = new StringBuilder($"<form method='post' action='{target}/objectives'>{Token(token)}"
            + PolicyHidden("previousRevision", previousRevision.ToString())
            + "<fieldset><legend>العمليات التي يجب الحفاظ عليها أو منعها</legend><p>أدخل أسماء حسابات GitHub، اسمًا لكل سطر. يشمل تحليل الأثر الأطراف التي تحددها هنا.</p>");
        var denials = PolicyDenials(result);
        if (denials.Length > 0)
        {
            var operations = string.Join("، ", denials.Select(OperationLabel));
            html.Append($"<label>تطبيق هدف السياسة · منع {operations} للحسابات التالية<textarea dir='ltr' name='policyActors' rows='1'></textarea></label>"
                + "<p>اختياري. اترك الحقل فارغًا أو حدد الحسابات صراحةً. تُعتمد صلاحيات التعديل بصورة مستقلة.</p>");
        }
        foreach (var (operation, label) in RepairOperations)
        {
            if (operation == RepairObjectives.MergeOperations[2])
                html.Append("<details><summary>عمليات الدمج بموافقات متعددة</summary>");
            foreach (var allow in new[] { true, false })
            {
                var names = saved?.Goals.Where(g => g.Operation == operation && g.Allow == allow).Select(g => g.Login) ?? [];
                html.Append($"<label>{(allow ? "السماح" : "المنع")} · {label}<textarea dir='ltr' name='{operation}-{allow}' rows='1'>{Encode(string.Join("\n", names))}</textarea></label>");
            }
        }
        html.Append("</details></fieldset><fieldset><legend>التعديلات التي تفوّض اقتراحها</legend>");
        void Flag(string key, string label, bool on) => html.Append($"<label><input type='checkbox' name='{key}'{(on ? " checked" : "")}> {label}</label>");
        Flag("newGroup", "إنشاء مجموعة مخصصة للفرع", saved?.AllowNewRuleset == true);
        Flag("requirePr", "إضافة أو تشديد شرط طلب الدمج", saved?.AllowRequirePullRequest == true);
        Flag("zero", "السماح بحد صفر للموافقات", saved?.AllowedPullRequestApprovals?.Contains(0) == true);
        Flag("legacyOne", "اشتراط موافقة واحدة عند إضافة قاعدة طلب دمج فقط", saved is { AllowRequirePullRequest: true, AllowedPullRequestApprovals: null });
        Flag("one", "اشتراط موافقة واحدة عند الإضافة أو تشديد قاعدة قائمة", saved?.AllowedPullRequestApprovals?.Contains(1) == true);
        html.Append("<details><summary>حدود الموافقات الإضافية المفوّضة للتشديد</summary>");
        for (var count = 2; count <= 10; count++)
            Flag($"reviews-{count}", $"اشتراط {count} موافقات مؤهلة", saved?.AllowedPullRequestApprovals?.Contains(count) == true);
        html.Append("</details>");
        Flag("lower", "خفض حد موافقة واحدة إلى صفر", saved?.AllowLowerPullRequestApprovals == true);
        Flag("lowerSelected", "السماح أيضًا بخفض حد قائم إلى إحدى القيم المحددة صراحة أعلاه", saved?.AllowLowerToSelectedThresholds == true);
        Flag("removePr", "حذف شرط طلب الدمج", saved?.AllowRemovePullRequest == true);
        Flag("blockDeletion", "إضافة قيد يمنع حذف الفرع. حدد أعلاه الحسابات التي يجب أن تظل قادرة على الحذف.", saved?.AllowBlockDeletion == true);
        Flag("block", "إضافة منع الدفع القسري", saved?.AllowBlockForcePush == true);
        Flag("unblock", "إزالة منع الدفع القسري", saved?.AllowRemoveForcePushBlock == true);
        html.Append("<p>حدد مجموعات القواعد المسموح تعديلها، والفرق المسموح بإزالة استثنائها الدائم.</p>");
        var groups = new SortedSet<long>(saved?.EditableRulesetIds ?? []);
        var teams = new SortedSet<long>(saved?.RemovableBypassTeamIds ?? []);
        void Choices(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
                foreach (var entry in node.EnumerateArray()) Choices(entry);
            if (node.ValueKind != JsonValueKind.Object) return;
            if (node.TryGetProperty("rulesetId", out var group) && group.ValueKind == JsonValueKind.Number && group.TryGetInt64(out var id)) groups.Add(id);
            if (node.TryGetProperty("actorType", out var kind) && kind.ToString() == "Team"
                && node.TryGetProperty("actorId", out var team) && team.ValueKind == JsonValueKind.Number && team.TryGetInt64(out var teamId)) teams.Add(teamId);
            foreach (var field in node.EnumerateObject()) Choices(field.Value);
        }
        Choices(result.GetProperty("evidence"));
        foreach (var id in groups) Flag($"group-{id}", $"مجموعة القواعد {id}", saved?.EditableRulesetIds.Contains(id) == true);
        foreach (var id in teams) Flag($"team-{id}", $"استثناء الفريق {id}", saved?.RemovableBypassTeamIds?.Contains(id) == true);
        html.Append("</fieldset><details><summary>خيارات متقدمة وحدود البحث</summary>"
            + "<label>مجموعات أخرى مفوّضة (معرّفات مفصولة بمسافات)<input name='extraGroups' dir='ltr'></label>"
            + "<label>فرق أخرى مفوّضة لإزالة الاستثناء<input name='extraTeams' dir='ltr'></label>"
            + $"<label>أقصى عدد عمليات حفظ<input type='number' min='0' required name='writes' value='{saved?.MaxWrites ?? 2}'></label>"
            + $"<label>أقصى عدد مرشحين<input type='number' min='1' required name='candidates' value='{saved?.MaxCandidates ?? 100}'></label>"
            + $"<label>مدة البحث بالثواني<input type='number' min='1' required name='seconds' value='{saved?.MaxSeconds ?? 5}'></label></details>");
        return html.Append("<button>اعتماد نسخة الأهداف والتفويضات</button></form>").ToString();
    }

    private static async Task<RepairObjectives?> ReadObjectiveForm(IFormCollection form, GitHubDirectory github,
        RepairObjectiveVersion? latest, JsonElement result, CancellationToken token)
    {
        var policyActors = Words(form["policyActors"].ToString());
        var denials = PolicyDenials(result);
        if (policyActors.Length > 0 && denials.Length == 0) return null;
        var goals = new List<RepairGoal>();
        var accounts = new Dictionary<string, GitHubAccount>(StringComparer.OrdinalIgnoreCase);
        foreach (var (operation, _) in RepairOperations)
            foreach (var allow in new[] { true, false })
                foreach (var login in Words(form[$"{operation}-{allow}"].ToString())
                    .Concat(!allow && denials.Contains(operation) ? policyActors : []).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!accounts.TryGetValue(login, out var account))
                    {
                        account = await github.FindAccountAsync(login, token);
                        if (account is null || !account.Login.Equals(login, StringComparison.OrdinalIgnoreCase) || latest?.Specification.Goals.Any(g =>
                            g.Login.Equals(login, StringComparison.OrdinalIgnoreCase) && g.UserId != account.Id) == true) return null;
                        accounts.Add(login, account);
                    }
                    goals.Add(new(account.Id, account.Login, operation, allow));
                }
        long[]? Ids(string prefix, string extra)
        {
            var ids = new HashSet<long>();
            foreach (var text in form.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => k[prefix.Length..])
                .Concat(Words(form[extra].ToString())))
            {
                if (!long.TryParse(text, out var id) || id <= 0) return null;
                ids.Add(id);
            }
            return ids.ToArray();
        }
        bool On(string key) => form[key].ToString() == "on";
        if (Ids("group-", "extraGroups") is not { } groups || Ids("team-", "extraTeams") is not { } teams
            || !int.TryParse(form["writes"], out var writes) || !int.TryParse(form["candidates"], out var candidates)
            || !int.TryParse(form["seconds"], out var seconds)) return null;
        int[]? counts = Enumerable.Range(0, 11).Where(n => On(n switch { 0 => "zero", 1 => "one", _ => $"reviews-{n}" })).ToArray();
        if (On("legacyOne"))
        {
            if (!On("requirePr") || counts.Length > 0) return null;
            counts = null;
        }
        var objective = new RepairObjectives(goals.ToArray(), On("newGroup"), groups, On("requirePr"), On("block"),
            writes, candidates, seconds, counts,
            On("lower"), On("removePr"), On("unblock"), teams, On("lowerSelected"), On("blockDeletion"));
        return RepairObjectives.Parse(JsonSerializer.Serialize(objective, JsonSerializerOptions.Web));
    }

    private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
