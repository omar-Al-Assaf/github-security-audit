using System.Text.Json;

namespace Vanta.Persistence;

public static partial class PolicyRepairPlanner
{
    // One origin is one frozen question in one scope run. A goal with no authorized writer can
    // still be covered by an explicitly authorized sibling action (e.g. pinning a required check).
    public static PolicyPlanResult Plan(PolicyRepairScope input, CancellationToken token = default)
    {
        var issues = new List<PolicyIssue>();
        var goals = new List<PolicyGoal>();
        var eligible = new List<PolicyAction>();
        var actions = new List<PolicyAction>();
        var candidates = 0;
        var anchor = input.Sources.FirstOrDefault(r => r.JobId == input.Baseline);
        var selectedJobs = input.Choices.Select(choice => choice.JobId).ToHashSet();
        bool invalid = anchor is null || input.Choices.Length == 0
            || input.Sources.Any(r => r.RepositoryId != anchor.RepositoryId || r.PolicyVersionId != anchor.PolicyVersionId)
            || input.Sources.GroupBy(r => r.JobId).Any(g => g.Count() != 1)
            || selectedJobs.Count != input.Choices.Length;
        if (invalid)
            return new("Incomplete", "InvalidEvidenceScope", true, [], [], [new(input.Baseline, "Scope", "نطاق الأدلة غير متطابق.")], 0);
        var sources = input.Sources.ToDictionary(r => r.JobId);
        var uses = input.Uses ?? [];
        if (!ValidUses(uses, sources))
            return new("Incomplete", "InvalidUse", true, [], [], [new(input.Baseline, "Scope", "تعذّر ربط العملية المحمية بالدليل المعتمد.")], 0);
        var denied = new HashSet<PolicyFact>();
        foreach (var choice in input.Choices)
        {
            token.ThrowIfCancellationRequested();
            if (!sources.TryGetValue(choice.JobId, out var r) || Strategy(r.Check) is not { } strategy)
            {
                issues.Add(new(choice.JobId, "Scope", "التقييم خارج النطاق المعتمد."));
                continue;
            }
            if (input.Sources.Count(s => s.Check == r.Check && s.Scope == r.Scope) != 1)
            {
                issues.Add(new(r.JobId, "Evidence", "تعددت المشاهدات المرجعية للسؤال نفسه."));
                continue;
            }
            var domain = Ground(r, strategy);
            goals.Add(new(r.JobId, r.Check, r.Scope ?? "", r.EvidenceId, r.CollectedAt,
                r.RepositoryId, r.PolicyVersionId, r.Question, r.Evaluator, domain.Goals));
            if (domain.Block is { } block)
            {
                issues.Add(new(r.JobId, domain.BlockKind, block));
                continue;
            }
            if (choice.KeepCurrentOperation)
            {
                issues.Add(new(r.JobId, "Conflict", $"تحقيق السياسة يتعارض مع اشتراط «{strategy.Operation}»."));
                continue;
            }
            foreach (var action in domain.Actions)
            {
                if (action.Strategy == "primary" ? !choice.Primary : !choice.Alternative) continue;
                var incompatible = uses.Where(u => EffectOn(action, u, sources[u.Basis]) == Impact.Denied).ToArray();
                if (incompatible.Length > 0)
                {
                    denied.UnionWith(action.Effects);
                    foreach (var u in incompatible)
                        issues.Add(new(r.JobId, "Rejected", $"استُبعد «{action.Instruction}» لأنه يعطّل «{UseName(u)}» للطرف {u.Actor}."));
                    continue;
                }
                eligible.Add(action);
            }
        }

        // Check shared inputs at the context where one edit could affect two independently collected judgments.
        foreach (var r in input.Sources.Where(r => r.Check == "SC-05" && (selectedJobs.Contains(r.JobId)
                     || goals.Any(g => g.Scope == r.Scope && g.Check == "SC-06"))))
        {
            var publisher = input.Sources.Where(s => s.Scope == r.Scope && s.Check == "SC-06").ToArray();
            if (publisher.Length == 0) continue;
            if (publisher.Length != 1 || !r.Complete || !publisher[0].Complete || r.Observed is not { ValueKind: JsonValueKind.Array } presence
                || publisher[0].Observed is not { ValueKind: JsonValueKind.Array } pinned
                || r.Verdict is not ("Satisfied" or "Violated") || publisher[0].Verdict is not ("Satisfied" or "Violated")
                || !StatusCheckEvidence.Agree(presence, pinned))
                issues.Add(new(r.JobId, "Evidence", "اختلف دليل فحوص الحالة وناشريها أو تعذّر التأكد من تطابق القراءتين."));
        }
        var wanted = goals.SelectMany(g => g.Required).ToHashSet();
        // Producers overlap only on positive facts. Select the most specific authorized producer
        // first (a pinned check also establishes presence). Independent choices need no Cartesian search.
        foreach (var action in eligible.OrderByDescending(a => a.Effects.Count(wanted.Contains))
            .ThenBy(a => a.Strategy == "alternative").ThenBy(a => a.Check, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            candidates++;
            if (!action.Effects.Any(wanted.Contains)) continue;
            actions.Add(action);
            wanted.ExceptWith(action.Effects);
        }
        foreach (var g in goals.Where(g => g.Required.Any(wanted.Contains)))
            issues.Add(new(g.Origin, g.Required.Any(f => wanted.Contains(f) && denied.Contains(f)) ? "Conflict" : "Authority",
                "لا يوجد تعديل مفوّض يحقق الهدف ويحفظ العملية المحمية ضمن الخيارات المدروسة."));
        foreach (var other in eligible.Except(actions))
            if (actions.Any(a => a.Origin == other.Origin && a.Strategy != other.Strategy && a.Effects.Intersect(other.Effects).Any()))
                issues.Add(new(other.Origin, "Alternative", $"بديل مفوّض يحقق نفس الأثر المشروط · {other.Instruction}"));

        var visibility = actions.FirstOrDefault(a => a.Check == "SC-19");
        bool widensAudience = false;
        if (visibility is not null)
        {
            var next = visibility.Effects[0].Value;
            var before = Text(sources[visibility.Origin].Observed!.Value);
            widensAudience = next == "public" || before == "private" && next == "internal";
            foreach (var g in goals.Where(g => g.Check is "SC-15" or "SC-16" or "SC-17"))
            {
                if (before != next)
                    issues.Add(new(g.Origin, "Applicability", $"تغيير الرؤية إلى {next} يغيّر سؤال الفروع المنسوخة. أعد تقييم السياسة في النطاق الجديد قبل اعتماد تعديلها."));
            }
        }
        var scanning = input.Sources.Where(s => s.Check == "SC-21").ToArray();
        foreach (var push in actions.Where(a => a.Check == "SC-22"))
            if (scanning.Any(s => s.Verdict == "Violated") && actions.All(a => a.Check != "SC-21"))
                issues.Add(new(push.Origin, "Dependency", "فحص الأسرار معطّل. يلزم اختيار تفويض تفعيله مع حماية الدفع."));

        bool blocks = issues.Any(i => i.Kind is not ("Rejected" or "Alternative"));
        if (blocks)
        {
            string status = issues.Any(i => i.Kind == "Conflict") ? "Contradictory"
                : issues.Any(i => i.Kind is "Evidence" or "Scope" or "Applicability") ? "Incomplete" : "Unsupported";
            return new(status, "PolicyPlanBlocked", true, [.. goals], [], [.. issues], candidates);
        }
        var steps = new List<PolicyStep>();
        var todo = new List<PolicyAction>();
        foreach (var action in actions)
        {
            if (action.RequiresPreparation)
            {
                var (preparation, finish) = Prepare(action);
                todo.Add(preparation);
                todo.Add(finish);
            }
            else todo.Add(action);
        }
        while (todo.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var next = todo.FirstOrDefault(a => !todo.Any(b => Precedes(b, a, widensAudience)));
            if (next is null)
                return new("Contradictory", "DependencyCycle", true, [.. goals], [],
                    [.. issues, new(input.Baseline, "Conflict", "تتطلب التعديلات ترتيبًا دائريًا في هذا النطاق.")], candidates);
            var prior = steps.Select((s, i) => (s, i)).Where(x => Precedes(x.s.Action, next, widensAudience)).ToArray();
            var guards = new List<string>(next.Preconditions);
            var checks = new List<string>();
            bool preparing = next.Strategy == "prepare";
            foreach (var use in uses.Where(u => EffectOn(next, u, sources[u.Basis]) == Impact.NeedsProof))
                (preparing ? checks : guards).Add($"أثبت استمرار «{UseName(use)}» للطرف {use.Actor} قبل المتابعة.");
            if (preparing)
                checks.Add("أثبت نجاح اختبار الإعداد البديل وسجّل الدليل لدى منفّذ التغيير قبل الانتقال إلى التعديل المعتمد.");
            if (next.Check == "SC-18" && !preparing)
                guards.Add(next.RequiresPreparation ? "شغّل المستهلكين بالاعتماد البديل وتحقق من نجاحهم قبل إلغاء المفتاح."
                    : "أثبت أن المفتاح غير مستخدم قبل إلغائه.");
            if (next.Check == "SC-22") guards.Add("اقرأ حالة فحص الأسرار وتأكد من تفعيله قبل تمكين حماية الدفع.");
            if (next.Check == "SC-19" && widensAudience)
                guards.Add("قبل توسيع الجمهور، احصل على اعتماد الإفصاح للمحتوى والسجل وافحص الأدلة الجديدة لجميع وسائل الحماية المختارة. توقف إذا تعذر استيفاؤها بالرؤية الحالية.");
            else if (next.Check == "SC-19")
                guards.Add("راجع وصول مفاتيح النشر ومستقبلي الأحداث إلى المحتوى بعد تقييد رؤيته، وتحقق من أهلية الميزات المطلوبة قبل النقل.");
            if (next.Check is "SC-05" or "SC-06") guards.Add("تحقق من وصول نتيجة فحص حقيقية من الناشر المقصود قبل فرضه على الدمج.");
            var affected = input.Sources.Where(s => MayAffect(next, s))
                .Select(s => new AffectedAssessment(s.JobId, s.Check, s.Scope, s.Verdict, s.EvidenceId)).ToArray();
            if (affected.Length > 0)
                guards.Add("تحقّق من استمرار الضوابط المستوفاة وتوافق التعديل مع معالجة المخالفات المتأثرة.");
            foreach (var earlier in prior)
                guards.Add($"بعد الخطوة {earlier.i + 1} أعد فحص شروط {next.Check} ونطاقها قبل المتابعة.");
            var addresses = goals.Where(g => g.Required.Intersect(next.Effects).Any()).Select(g => g.Origin).ToArray();
            if (!preparing) checks.Add(next.Check switch
            {
                "SC-23" => "أعد قراءة قائمة التنبيهات وحالاتها وأعمارها ضمن السياسة بعد وصول تحديث GitHub.",
                "SC-24" => "اقرأ أحدث تحليل مطابق ونجاحه وعمره. تشغيل المسار وحده لا يثبت النجاح.",
                _ => "اجمع دليلًا جديدًا لنفس المورد والشرط ونسخة السياسة."
            });
            steps.Add(new(next, addresses, prior.Select(x => x.i + 1).ToArray(), [.. guards.Distinct()], [.. checks.Distinct()], affected));
            todo.Remove(next);
        }
        return new("Repaired", "ConditionalPolicyPlan", true, [.. goals], [.. steps], [.. issues], candidates);

        string UseName(ProtectedPolicyUse u) => UseOptions(sources[u.Basis]).First(o => o.Operation == u.Operation && o.Resource == u.Resource).Label;
    }

    private static bool MayAffect(PolicyAction edit, ReportItem row)
    {
        if (edit.Origin == row.JobId) return false;
        if (edit.Check == "SC-19")
            return row.Check != "SC-19";
        if (edit.Check == "SC-10")
            return row.Scope == edit.Scope && (row.Check is "SC-01" or "SC-02" or "SC-03" || CatalogCheckSettings.IsBranchCheck(row.Check));
        if (edit.Check == "SC-11" && row.Check is "SC-12" or "SC-16") return true;
        if (CatalogCheckSettings.IsActionsCheck(edit.Check) || edit.Check is "SC-18" or "SC-20")
            return row.Check is "SC-05" or "SC-06" or "SC-23" or "SC-24";
        if (edit.Check is "SC-05" or "SC-06") return edit.Scope == row.Scope && row.Check is "SC-05" or "SC-06";
        return edit.Check == "SC-21" && row.Check == "SC-22" || edit.Check == "SC-22" && row.Check is "SC-23" or "SC-24";
    }

    private static bool Precedes(PolicyAction edit, PolicyAction next, bool widensAudience)
    {
        if (edit == next) return false;
        if (next.Requires?.Intersect(edit.Effects).Any() == true) return true;
        if (edit.Check == "SC-19") return !widensAudience && next.Check is not ("SC-19" or "SC-18" or "SC-20");
        if (next.Check == "SC-19") return widensAudience || edit.Check is "SC-18" or "SC-20";
        if (edit.Check == "SC-21") return next.Check == "SC-22";
        if (CatalogCheckSettings.IsActionsCheck(edit.Check) || edit.Check is "SC-18" or "SC-20" or "SC-22")
            return next.Check is "SC-05" or "SC-06" or "SC-23" or "SC-24";
        return false;
    }
}
