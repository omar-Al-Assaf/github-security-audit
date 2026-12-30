using System.Text.Json;
using Vanta.Persistence;
using Vanta.GitHub;

namespace Vanta.Web;

// A conditional configuration proposal from one authorized scope report. Execution and approval remain external.
public static class ConfigurationRemediation
{
    public sealed record Step(string Action, string Impact, ReportItem Basis, string? Context = null, ReportItem? Related = null);
    public sealed record Proposal(long Repository, string? Branch, Guid Policy, string Surface, IReadOnlyList<Step> Steps);

    public static IReadOnlyList<Proposal> Build(IReadOnlyList<ReportItem> sameRun)
    {
        var steps = new List<(string Surface, Step Step)>();
        var publishersByScope = sameRun.Where(row => row.Check == "SC-06").ToLookup(row => (row.RepositoryId, row.Scope, row.PolicyVersionId));
        foreach (var set in sameRun.GroupBy(r => (r.RepositoryId, r.Scope, r.PolicyVersionId, r.Check)))
        {
            if (set.Count() != 1) continue;
            var row = set.First();
            if (row is not { Status: "Completed", Verdict: "Violated", Expected: { } policy, Observed: { } observed,
                EvidenceId: not null, CollectedAt: not null } || (row.Check == "SC-10" ? policy.ValueKind != JsonValueKind.Array : !CatalogCheckSettings.IsValid(row.Check, policy))
                || (CatalogCheckSettings.IsBranchCheck(row.Check) || row.Check is "SC-10" or "SC-24") && (string.IsNullOrWhiteSpace(row.Scope) || row.Scope == CatalogCheckSettings.RepositoryReference)) continue;
            void Add(string surface, string action, string impact, string? context = null) => steps.Add((surface, new(action, impact, row, context)));
            bool Is(string field, JsonValueKind kind) => policy.TryGetProperty(field, out var value) && value.ValueKind == kind;
            bool Text(JsonElement obj, string field, string value) => obj.ValueKind == JsonValueKind.Object
                && obj.TryGetProperty(field, out var part) && part.ValueKind == JsonValueKind.String && part.GetString() == value;
            switch (row.Check)
            {
                case "SC-04" when observed.ValueKind == JsonValueKind.False:
                    Add("حماية الفرع", "اشترط منع حذف الفرع في طبقة مفوّضة تستهدف هذا الفرع.", "راجع حسابات تنظيف الفروع والاستثناءات القائمة."); break;
                case "SC-05" or "SC-06" when observed.ValueKind == JsonValueKind.Array:
                    foreach (var (context, action) in MissingChecks(row.Check, policy, observed))
                        Add("فحوص الحالة", action, "أثبت أن الناشر يرسل النتيجة لهذا الفرع قبل اشتراطها كي يستمر الدمج.", context); break;
                case "SC-07" when observed.ValueKind == JsonValueKind.False:
                    Add("مراجعة طلب الدمج", "فعّل إسقاط الموافقات القديمة عند إضافة تغييرات.", "قد يلزم المراجع إعادة اعتماد طلب مفتوح."); break;
                case "SC-08" when observed.ValueKind == JsonValueKind.False:
                    Add("مراجعة طلب الدمج", "اشترط موافقة شخص آخر على آخر دفع قابل للمراجعة.", "تحقق من توافر مراجع مؤهل غير صاحب آخر دفع."); break;
                case "SC-09" when observed.ValueKind == JsonValueKind.False:
                    Add("حماية الفرع", "اشترط الالتزامات الموقعة للفرع المحدد.", "اختبر توقيع البوتات والتغييرات الصادرة عن أدوات الدمج قبل التفعيل."); break;
                case "SC-10" when observed.ValueKind == JsonValueKind.Array:
                    foreach (var group in observed.EnumerateArray())
                    {
                        if (!Text(group, "listState", "Visible") || !group.TryGetProperty("rulesetId", out var id)
                            || id.ValueKind != JsonValueKind.Number || !group.TryGetProperty("bypassActors", out var actors)
                            || actors.ValueKind != JsonValueKind.Array) continue;
                        foreach (var actor in actors.EnumerateArray().Where(actor => Text(actor, "outcome", "Violated")))
                        {
                            var identity = actor.TryGetProperty("actorId", out var actorId) ? actorId.ToString() : "";
                            var type = actor.TryGetProperty("actorType", out var kind) ? kind.ToString() : "";
                            Add("قرار مالك قاعدة الاستثناء", $"راجع استثناء {type} {identity} في المجموعة {id} مع مالك الطبقة.",
                                Text(actor, "reason", "UnapprovedBypassMode") ? "الطرف معتمد بوضع آخر. طابق الوضع مع نسخة الاعتماد واختبر العمليات المحمية."
                                : "لم يعتمد سجل السياسة هذا الطرف. حدد استخداماته قبل طلب إزالة الاستثناء من مالك القاعدة.");
                        }
                    }
                    break;
                case "SC-11" when Text(policy, "permissions", "read") && Text(observed, "permissions", "write"):
                    Add("صلاحيات Workflow", "اضبط الصلاحية الافتراضية لرمز المستودع على القراءة.", "تتأثر مسارات العمل التي تعتمد الكتابة ضمنيًا. افحص أذونات كل workflow قبل الاعتماد."); break;
                case "SC-12" when Is("allowApproval", JsonValueKind.False) && observed.ValueKind == JsonValueKind.True:
                    Add("صلاحيات Workflow", "عطّل السماح لـ Actions بإنشاء طلبات الدمج واعتمادها من إعداد المستودع.", "راجع البوتات التي تفتح طلبات الدمج أو تعتمدها."); break;
                case "SC-13" when Text(policy, "allowedActions", "local_only") && Text(observed, "allowedActions", "all"):
                    Add("مصادر Actions", "بعد جرد المراجع الخارجية، اقصر Actions على المصادر المحلية المسموحة بالسياسة.", "اختبر إعادة استخدام workflows وActions التابعة لأطراف أخرى؛ قد يتوقف تشغيلها."); break;
                case "SC-14" when observed.ValueKind == JsonValueKind.False:
                    Add("مصادر Actions", "بعد تجهيز المراجع المتوافقة، فعّل اشتراط تثبيت Actions في المستودع.", "قد يفشل تشغيل يعتمد مرجعًا متغيرًا. اختبر مسارات العمل الفعلية وفق نطاق تحقق GitHub."); break;
                case "SC-15" when Is("allowSecrets", JsonValueKind.False) && observed.ValueKind == JsonValueKind.True:
                    Add("مساهمات Fork الخاصة", "أوقف إرسال الأسرار والمتغيرات إلى تشغيل Fork الخاص.", "راجع الوظائف التي تحتاج اعتمادات للنشر أو الاختبار."); break;
                case "SC-16" when Is("allowWriteToken", JsonValueKind.False) && observed.ValueKind == JsonValueKind.True:
                    Add("مساهمات Fork الخاصة", "أوقف إرسال رمز الكتابة إلى تشغيل Fork الخاص.", "قد تتوقف كتابة التعليقات أو تحديث الموارد."); break;
                case "SC-17" when Is("privateApproval", JsonValueKind.True) && observed.ValueKind == JsonValueKind.False:
                    Add("مساهمات Fork الخاصة", "اشترط اعتماد التشغيل للمساهمات الخاصة.", "حدد من يستطيع مراجعة التشغيل المعلّق."); break;
                case "SC-17" when policy.TryGetProperty("publicApproval", out var required)
                    && observed.ValueKind == JsonValueKind.Object && observed.TryGetProperty("approvalPolicy", out var current)
                    && current.ValueKind == JsonValueKind.String && GitHubRepositoryReader.ForkApprovalRank(current.GetString()) is >= 0 and var rank
                    && GitHubRepositoryReader.ForkApprovalRank(required.GetString()) > rank:
                    Add("مساهمات Fork العامة", required.GetString() == "all_external_contributors"
                        ? "اشترط الاعتماد لجميع المساهمين الخارجيين." : "اشترط الاعتماد لجميع المساهمين لأول مرة.",
                        "تأكد من توافر مراجع للتشغيلات التي ستحتاج اعتمادًا."); break;
                case "SC-18" or "SC-20" or "SC-23" when observed.ValueKind == JsonValueKind.Object
                    && observed.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Object
                    && summary.TryGetProperty("violatingIds", out var ids) && ids.ValueKind == JsonValueKind.Array:
                    foreach (var item in ids.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out var id) || id <= 0) continue;
                        if (row.Check == "SC-18")
                            Add("قرار مسؤول النشر", $"حدّد جهة استخدام مفتاح النشر {id} واختبر اعتمادًا بديلًا قبل إلغائه.", "تغيير اعتماد مستخدم قد يوقف النشر. أعد فحص مفاتيح الكتابة بعد التحويل.");
                        else if (row.Check == "SC-20")
                            Add("إصلاح تسليم الأحداث", $"راجع وجهة الخطاف {id} وشهادة HTTPS واختبر تسليم الحدث قبل تعديل الإعداد.", "يتطلب نجاح التسليم فحصًا عند نظام الاستقبال إلى جانب إثبات سلامة الإعداد.");
                        else
                            Add("معالجة اعتمادية", $"افتح تنبيه Dependabot رقم {id} وراجع الحزمة والإصدار المتأثر مع مالك التطبيق.", "اختبر الإصدار المصحح وراجع حالة التنبيه مع نفس السياسة. إغلاق التنبيه يدويًا يحتاج قرارًا مستقلاً.");
                    }
                    break;
                case "SC-19" when observed.ValueKind == JsonValueKind.String:
                    Add("قرار مالك البيانات", $"راجع تحويل ظهور المستودع من {observed.GetString()} إلى {policy.GetProperty("visibility").GetString()} مع مالكه.",
                        "افحص وصول المتعاونين والـForks واحتمال نشر الشيفرة. يحتاج تغيير الظهور إلى تفويض مستقل."); break;
                case "SC-24" when observed.ValueKind == JsonValueKind.Object:
                    string investigation;
                    if (observed.TryGetProperty("matchingAnalyses", out var matches) && matches.ValueKind == JsonValueKind.Number && matches.TryGetInt32(out var total) && total == 0)
                        investigation = "تحقق من إعداد الأداة ورفع نتيجة للفرع والفئة المحددين.";
                    else if (observed.TryGetProperty("failed", out var failed) && failed.ValueKind == JsonValueKind.True)
                        investigation = "افتح سجل آخر تحليل فاشل وأصلح سبب الفشل ثم أعد التشغيل.";
                    else if (failed.ValueKind == JsonValueKind.False && observed.TryGetProperty("ageDays", out var age)
                        && age.ValueKind == JsonValueKind.Number && age.TryGetDouble(out var days) && days > policy.GetProperty("maxAgeDays").GetInt32())
                        investigation = "جدول تحليلًا جديدًا مطابِقًا للأداة والفرع والفئة وتحقق من وصول نتيجته.";
                    else break;
                    Add("تشخيص تحليل الشيفرة", investigation, $"تحقق بدليل جديد من نجاح أحدث تحليل ضمن {policy.GetProperty("maxAgeDays")} يومًا."); break;
                case "SC-21" when observed.ValueKind == JsonValueKind.String && observed.GetString() == "disabled":
                    Add("حماية الأسرار", "تحقق من أهلية المستودع والترخيص ثم فعّل Secret Protection وافحص حالة Secret Scanning.", "حدّد المسؤولين المخوّلين بمراجعة التنبيهات وتكلفة الترخيص."); break;
                case "SC-22" when observed.ValueKind == JsonValueKind.String && observed.GetString() == "disabled":
                    Add("حماية الأسرار", "بعد إثبات تفعيل Secret Protection، فعّل Push Protection في المستودع.", "اختبر أثر الحظر على المساهمين وإجراء معالجة التنبيهات دون إنشاء استثناءات."); break;
            }
        }
        return steps.GroupBy(s => (s.Step.Basis.RepositoryId, s.Step.Basis.Scope, s.Step.Basis.PolicyVersionId, s.Surface))
            .Select(g => new Proposal(g.Key.RepositoryId, g.Key.Scope, g.Key.PolicyVersionId, g.Key.Surface,
                Combine(g.Select(s => s.Step).OrderBy(s => s.Basis.Check, StringComparer.Ordinal).ToArray(),
                    publishersByScope[(g.Key.RepositoryId, g.Key.Scope, g.Key.PolicyVersionId)])))
            .Where(proposal => proposal.Steps.Count > 0).ToArray();
    }

    private static IReadOnlyList<Step> Combine(Step[] steps, IEnumerable<ReportItem> publisherRows)
    {
        var checks = steps.Where(step => step.Basis.Check == "SC-05").ToArray();
        var publishers = steps.Where(step => step.Basis.Check == "SC-06").ToArray();
        if (checks.Length == 0 || !publisherRows.Any()) return steps;
        var checkedRow = publisherRows.Take(2).ToArray();
        if (checkedRow.Length != 1 || checkedRow[0] is not { Status: "Completed", EvidenceId: not null, Observed: { } inventory,
            Verdict: "Violated" or "Satisfied", Expected: { } policy } || !CatalogCheckSettings.IsValid("SC-06", policy))
            return publishers;
        // An independently collected source restriction may invalidate a generic "add check" action.
        // A different ordering of the same context/publisher pairs does not change their meaning.
        if (!StatusCheckEvidence.Agree(checks[0].Basis.Observed!.Value, inventory)) return [];
        return checks.Where(check => publishers.All(publisher => publisher.Context != check.Context))
            .Concat(publishers.Select(step => step with { Related = checks.FirstOrDefault(check => check.Context == step.Context)?.Basis }))
            .ToArray();
    }

    private static IEnumerable<(string Context, string Action)> MissingChecks(string check, JsonElement policy, JsonElement observed)
    {
        var sources = StatusCheckEvidence.Read(observed);
        if (sources is null) yield break;
        if (check == "SC-05")
        {
            foreach (var name in policy.GetProperty("contexts").EnumerateArray())
                if (!sources.ContainsKey(name.GetString()!)) yield return (name.GetString()!, $"أضف فحص الحالة المطلوب «{name.GetString()}» مع إبقاء الفحوص الأخرى.");
            yield break;
        }
        foreach (var expected in policy.GetProperty("checks").EnumerateArray())
        {
            var name = expected.GetProperty("context").GetString()!;
            var id = expected.GetProperty("appId").GetInt64();
            if (!sources.TryGetValue(name, out var actual) || actual.SetEquals([-1]))
                yield return (name, $"اشترط الفحص «{name}» وقيّده بالتطبيق المعتمد {id}.");
            // Replacing another pinned publisher across layers requires a separate human decision.
        }
    }
}
