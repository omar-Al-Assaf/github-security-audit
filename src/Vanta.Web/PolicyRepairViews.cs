using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Vanta.Persistence;

namespace Vanta.Web;

public static partial class Program
{
    private static string PolicyEditor(string target, AntiforgeryTokenSet csrf, int revision, ReportItem[] sources)
    {
        var rows = sources.Where(r => r.Verdict == "Violated").ToArray();
        if (rows.Length == 0) return "<p>لا توجد مخالفة منشورة لهذا المستودع في جولة التقييم المختارة.</p>";
        var html = new StringBuilder($"<h2>خطة مشتركة لهذا المستودع</h2><form method='post' action='{target}/objectives'>{Token(csrf)}"
            + PolicyHidden("previousRevision", revision.ToString()) + PolicyHidden("planMode", "policy")
            + "<p>اختر المخالفات والتعديلات التي تفوّض دراستها. تُبنى الخطة على هذه الجولة ونسخة سياستها، ويتولى المسؤول تطبيقها بعد استيفاء شروطها.</p>");
        foreach (var r in rows)
        {
            if (PolicyRepairPlanner.Strategy(r.Check) is not { } s) continue;
            var id = r.JobId;
            html.Append($"<fieldset><legend>{ScopeCheckLabel(r.Check)} · <bdi>{Encode(r.Scope ?? "")}</bdi></legend>"
                + $"<p>المطلوب · {DescribeValue(r.Expected)}</p><p><a href='../{id}#evidence'>مشاهدات التقييم</a></p>"
                + $"<label><input type='checkbox' name='policyGoal' value='{id}'> ضم هذه المخالفة إلى أهداف الخطة</label>"
                + PolicyCheckbox("primary-" + id, s.Primary, false));
            if (s.Alternative is not null) html.Append(PolicyCheckbox("alternative-" + id, s.Alternative, false));
            html.Append(PolicyCheckbox("keep-" + id, "شرط ملزم · " + s.Operation, false) + "</fieldset>");
        }
        html.Append("<details><summary>العمليات التي يجب الحفاظ عليها</summary><p>اكتب اسم الخدمة أو الفريق المعني أمام كل عملية يحتاجها، اسمًا في كل سطر. تُعامل هذه الاحتياجات كشروط للخطة.</p>");
        foreach (var r in sources.Where(r => r.Complete && r.EvidenceId.HasValue && r.Verdict is "Satisfied" or "Violated"))
            foreach (var option in PolicyRepairPlanner.UseOptions(r))
                html.Append($"<label>{ScopeCheckLabel(r.Check)} · {Encode(r.Scope ?? "")} · {Encode(option.Label)}"
                    + $"<textarea name='{UseField(r.JobId, option)}' rows='1'></textarea></label>");
        return html.Append("</details><button>اعتماد الأهداف وحدود التعديل</button></form>").ToString();
    }

    private static string UseField(Guid source, PolicyUseOption option) =>
        $"use-{source:N}-{option.Operation}-{Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(option.Resource))}";

    private static RepairObjectives? ReadPolicyForm(IFormCollection form, Guid baseline, IReadOnlyList<ReportItem> sources)
    {
        var choices = new List<PolicyRepairChoice>();
        foreach (var raw in form["policyGoal"])
        {
            if (!Guid.TryParse(raw, out var id) || id == Guid.Empty || choices.Any(c => c.JobId == id)) return null;
            choices.Add(new(id, form["primary-" + id] == "true", form["alternative-" + id] == "true",
                form["keep-" + id] == "true"));
        }
        var uses = new HashSet<ProtectedPolicyUse>();
        var submitted = form.Keys.Where(k => k.StartsWith("use-", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(form[k])).ToHashSet();
        foreach (var r in sources.Where(r => r.Complete && r.EvidenceId.HasValue && r.Verdict is "Satisfied" or "Violated"))
            foreach (var option in PolicyRepairPlanner.UseOptions(r))
            {
                var name = UseField(r.JobId, option);
                if (!submitted.Remove(name)) continue;
                if (form[name].Count != 1) return null;
                foreach (var actor in form[name].ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    uses.Add(new(r.JobId, actor, option.Operation, option.Resource));
            }
        return choices.Count == 0 || submitted.Count != 0 ? null : new([], false, [], false, false, 0, 0, 0,
            PolicyPlan: new(baseline, [.. choices], [], [.. uses]));
    }

    private static string RenderPolicyPlan(Guid organization, JsonElement result, bool canRun,
        IReadOnlyList<PolicyVerification> verified)
    {
        var plan = result.Deserialize<PolicyPlanResult>(JsonSerializerOptions.Web)!;
        var html = new StringBuilder($"<h2>{RepairStatusLabel(plan.Status)}</h2>");
        if (plan.Steps.Length > 0) html.Append("<p>هذه توقعات مبنية على الأدلة المحفوظة. قبل التعديل تحقّق من حداثة الإعدادات وتفويض منفّذ الخطوة. توقف عند فشل أي شرط.</p><ol>");
        foreach (var step in plan.Steps)
        {
            var a = step.Action;
            var labels = plan.Goals.Where(g => step.Addresses.Contains(g.Origin)).Select(g => g.Check).Distinct().DefaultIfEmpty(a.Check);
            html.Append($"<li><strong>{Encode(a.Instruction)}</strong><p>{Encode(string.Join("، ", labels))} · {Encode(a.Scope)}</p>");
            if (step.After.Length > 0) html.Append($"<p>يتطلب اكتمال الخطوات {string.Join("، ", step.After)}.</p>");
            html.Append(List("قبل التطبيق", step.VerifyBefore) + List("الأثر المحتمل", a.Impacts) + List("دليل ما بعد التطبيق", step.VerifyAfter));
            if (step.Affected.Length > 0)
            {
                html.Append("<p>أعد تقييم الضوابط التي قد تتأثر بهذه الخطوة</p><ul>");
                foreach (var row in step.Affected)
                    html.Append($"<li><a href='/organizations/{organization}/assessments/{row.Origin}#evidence-{row.Evidence}'>{ScopeCheckLabel(row.Check)}</a>"
                        + $" · {Encode(row.Scope ?? "")} · {VerdictLabel(row.Verdict ?? "Inconclusive")}</li>");
                html.Append("</ul>");
            }
            html.Append("</li>");
        }
        if (plan.Steps.Length > 0) html.Append("</ol>");
        foreach (var issue in plan.Issues)
        {
            var goal = plan.Goals.FirstOrDefault(g => g.Origin == issue.Origin);
            html.Append($"<p><bdi>{Encode(goal?.Check ?? "")}</bdi> · {Encode(issue.Detail)}</p>");
        }
        html.Append("<h2>الأدلة وإعادة التحقق</h2>");
        foreach (var g in plan.Goals)
        {
            var endpoint = $"/organizations/{organization}/assessments/{g.Origin}";
            html.Append($"<p>{ScopeCheckLabel(g.Check)} · <bdi>{Encode(g.Scope)}</bdi> · <a href='{endpoint}#evidence-{g.Evidence}'>الدليل المرجعي</a></p>");
            if (verified.FirstOrDefault(v => v.Baseline == g.Origin) is { } current)
            {
                var state = current.Outcome switch
                {
                    "ChangedBasis" => "تغيّرت السياسة أو أساس المقارنة",
                    "Satisfied" or "Violated" or "Inconclusive" or "NotApplicable" => VerdictLabel(current.Outcome),
                    _ => Encode(current.Outcome)
                };
                var effect = current.Effect switch
                {
                    "Observed" => "شوهدت الحالة التي توقعتها الخطة.",
                    "Different" when current.Outcome == "Satisfied" => "استُوفيت السياسة بطريقة تختلف عن الأثر المتوقع.",
                    "Different" => "تختلف حالة المورد المحدد عن الأثر المتوقع.",
                    "Inconsistent" => "تعارضت خصائص معرّف المفتاح الثابت بين القراءتين. يلزم جمع دليل جديد.",
                    "ExternalProof" => "يتطلب إثبات تعديل الاعتمادية دليلًا من الشيفرة.",
                    _ => "الأثر المتوقع بانتظار دليل كافٍ."
                };
                html.Append($"<p>حكم السياسة في آخر إعادة تحقق · <a href='/organizations/{organization}/assessments/{current.Job}#evidence-{current.Evidence}'>{state}</a> · {effect}</p>");
            }
            else if (plan.Steps.Length > 0) html.Append("<p>بانتظار دليل جديد بعد الخطة.</p>");
            if (canRun && plan.Steps.Length > 0) html.Append(ReverificationLink(organization, g.Origin, null));
        }
        if (plan.Steps.Length > 0) html.Append("<p>يتولى منفّذ التغيير توثيق استمرار النشر والتسليم والأعمال الخارجية باختباراتها الفعلية.</p>");
        return html.ToString();

        static string List(string title, string[] items) =>
            $"<p>{title}</p><ul>{string.Concat(items.Select(v => $"<li>{Encode(v)}</li>"))}</ul>";
    }
}
