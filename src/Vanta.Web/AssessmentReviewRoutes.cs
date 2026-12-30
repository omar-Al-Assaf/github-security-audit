using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Vanta.Persistence;

namespace Vanta.Web;

public static partial class Program
{
    private static void MapAssessmentReviewRoutes(RouteGroupBuilder tenantRoutes)
    {
        const string assessmentRoute = "/assessments/{job:guid}";
        tenantRoutes.MapGet(assessmentRoute, async (Guid organization, Guid job,
            HttpContext context, Sc02AccessStore access, Sc02AssessmentResultStore results, FindingStore findings,
            IAntiforgery csrf, Sc02AssessmentLeaseStore leases) =>
        {
            if (await Membership(context, access, organization) is not { } member)
                return Results.NotFound();
            var token = context.RequestAborted;
            var detail = await results.ReadAsync(job, token);
            if (detail is null)
                return Results.NotFound();
            string content;
            if (detail.Result is { } result)
            {
                var basis = await findings.ReadBasisAsync(job, token);
                content = RenderResult(result, basis?.OriginalObservation) + RemediationAdvice(result);
                var linkedFindings = await findings.ReadListAsync(job, token);
                content += FindingLinks(organization, linkedFindings)
                    + ReverificationResults(organization, await findings.ReadComparisonsAsync(job, token));
                if (basis is not null)
                {
                    content += $"<p><a href='/organizations/{organization}/assessments/{basis.BaselineJobId}'>التقييم الأصلي</a>"
                        + $" · السياسة الأصلية <bdi>{basis.OriginalPolicyVersionId}</bdi>"
                        + $" · السياسة المستخدمة <bdi>{basis.CurrentPolicyVersionId}</bdi></p>";
                    if (basis.RepairPlanId is { } plan)
                        content += $"<p><a href='{RepairPlanUrl(organization, plan)}'>خطة الإصلاح المرجعية</a></p>";
                }
                if (member.CanRun && linkedFindings.Count > 0)
                    content += ReverificationLink(organization, job, null);
                var root = $"/organizations/{organization}/assessments/{job}";
                content += $"<div class='tools'><a href='{root}/repair'>أهداف وخطط الإصلاح</a>"
                    + $"<a href='{root}/report'>عرض التقرير</a><a href='{root}/compare'>مقارنة بتقييم محفوظ</a></div>";
                content += RenderReadings(result.GetProperty("evidence"));
                if (await Membership(context, access, organization) is not { } current)
                    return Results.NotFound();
                if (!await results.RecordAssessmentAccessAsync(job, current.Requester.AccountId, null, token))
                    return Page("<p>تعذّر تسجيل إعداد عرض الأدلة.</p>", 503);
            }
            else
            {
                content = detail.Status switch
                {
                    "Cancelled" => "<p>أُلغي التقييم.</p>",
                    "Failed" => "<p>تعذر إكمال التقييم.</p>",
                    "RetryWaiting" => "<p>بانتظار إعادة المحاولة.</p>",
                    _ => "<p>حدّث الصفحة لمتابعة حالة التقييم.</p>"
                };
                if (detail.ReasonCode is { } reason)
                    content += $"<p>سبب حالة المهمة <bdi>{Encode(reason)}</bdi></p>";
            }
            content += await JobCancellationFormAsync(organization, job, detail.Status, member, context, csrf, leases);
            content += await JobRetryControlsAsync(organization, job, detail.Status, member, context, csrf, leases);
            return Page($"<div class='row'><h1>نتيجة التقييم</h1><span class='meta'>حالة المهمة · {ScopeJobStatus(detail.Status)} <bdi>({Encode(detail.Status)})</bdi></span></div>{content}<a href='/organizations/{organization}/assessments'>تقييمات المؤسسة</a>");
        });

        tenantRoutes.MapGet(assessmentRoute + "/compare", async Task<IResult> (Guid organization, Guid job, Guid? other, HttpContext context,
            Sc02AccessStore access, Sc02AssessmentResultStore results) =>
        {
            if (await Membership(context, access, organization) is null)
                return Results.NotFound();
            var token = context.RequestAborted;
            var baseline = await results.ReadReportItemsAsync(job, token);
            if (baseline.Count == 0)
                return Results.NotFound();
            var root = $"/organizations/{organization}/assessments/{job}";
            if (other is not Guid compared)
            {
                var recent = (await results.ReadPublishedAsync(null, 25, token)).GroupBy(row => row.JobId)
                    .Select(rows => rows.First()).Where(row => row.JobId != job);
                var choices = string.Concat(recent.Select(item => $"<li><a href='{root}/compare?other={item.JobId}'>"
                    + $"<bdi>{Encode(item.Repository)}</bdi> · {ScopeCheckLabel(item.Check)} · {FormatObservedAt(item.PublishedAt)}</a>"
                    + $"<small dir='ltr'>{item.JobId}</small></li>"));
                var list = choices.Length == 0 ? "<p>لا يوجد تقييم آخر ضمن أحدث النتائج. يمكنك إدخال مرجع تقييم محفوظ.</p>"
                    : $"<h2>اختر التقييم الثاني</h2><ul>{choices}</ul>";
                return Page($"<h1>مقارنة تقييمين</h1><p>التقييم الأول <bdi>{job}</bdi></p>{list}"
                    + $"<form method='get' action='{root}/compare'><label>مرجع تقييم آخر <input name='other' required></label>"
                    + $"<button>مقارنة</button></form><a href='{root}'>التقييم الأول</a>");
            }
            if (compared == job)
                return Results.BadRequest("اختر تقييمين مختلفين.");
            var candidate = await results.ReadReportItemsAsync(compared, token);
            if (candidate.Count == 0)
                return Results.NotFound();
            if (await Membership(context, access, organization) is not { } current)
                return Results.NotFound();
            if (!await results.RecordAssessmentAccessAsync(job, current.Requester.AccountId, compared, token))
                return Page("<p>تعذّر تسجيل إعداد المقارنة.</p>", 503);
            return Page($"<h1>مقارنة تقييمين</h1>{RenderAssessmentComparison(organization, baseline, candidate)}"
                + $"<p><a href='{root}/report?other={compared}'>عرض التقرير مع المقارنة</a></p>");
        });

        tenantRoutes.MapGet(assessmentRoute + "/report", async Task<IResult> (Guid organization, Guid job, Guid? other, Guid? plan, HttpContext context,
            Sc02AccessStore access, Sc02AssessmentResultStore results, RepairPlanStore plans, FindingStore findings) =>
        {
            if (await Membership(context, access, organization) is not { } member)
                return Results.NotFound();
            var token = context.RequestAborted;
            var items = await results.ReadReportItemsAsync(job, token);
            if (items.Count == 0)
                return Results.NotFound();
            IReadOnlyList<ReportItem>? candidate = null;
            if (other is Guid comparison)
            {
                if (comparison == job)
                    return Results.BadRequest("اختر تقييمين مختلفين.");
                candidate = await results.ReadReportItemsAsync(comparison, token);
                if (candidate.Count == 0)
                    return Results.NotFound();
            }
            var chosenPlan = plan is { } planId ? await plans.ReadAsync(planId, token) : null;
            if (plan.HasValue && chosenPlan?.BaselineJobId != job)
                return Results.NotFound();

            var links = await plans.ReadListAsync(job, token);
            var root = $"/organizations/{organization}/assessments/{job}";
            var activePlanQuery = plan.HasValue ? $"?plan={plan}" : "";
            var compareQuery = other.HasValue ? $"&amp;other={other}" : "";
            var body = $"<h1>تقرير التقييم</h1><p class='meta'>المؤسسة <bdi>{organization}</bdi> · مرجع التقييم <bdi>{job}</bdi>"
                + $" · أُعدّ التقرير {FormatObservedAt(DateTime.UtcNow)}</p>"
                + RenderReportItems(organization, items) + RenderConfigurationProposals(organization, items);
            if (items.Count > 1)
                body += FindingLinks(organization, await findings.ReadForJobsAsync(items.Select(item => item.JobId).ToArray(), token));
            else
            {
                var detail = await results.ReadAsync(job, token);
                if (detail?.Result is { } result)
                {
                    body += RenderResult(result, null) + FindingLinks(organization, await findings.ReadListAsync(job, token))
                        + ReverificationResults(organization, await findings.ReadComparisonsAsync(job, token))
                        + RenderReadings(result.GetProperty("evidence"));
                    if (await findings.ReadBasisAsync(job, token) is { RepairPlanId: { } usedPlan })
                        body += $"<p><a href='{RepairPlanUrl(organization, usedPlan)}'>الخطة التي أُعيد التحقق منها</a></p>";
                }
                else
                    body += $"<p>الحالة المحفوظة <bdi>{Encode(detail?.Status ?? items[0].Status)}</bdi>. لم تُنشر نتيجة لهذا المرجع بعد.</p>";
            }
            if (chosenPlan?.Result is { } proposal)
            {
                var status = proposal.GetProperty("status").GetString()!;
                body += $"<h2>خطة الإصلاح المختارة</h2><p>{RepairStatusLabel(status)} · نسخة الأهداف <bdi>{chosenPlan.ObjectiveVersionId}</bdi>"
                    + $" · <a href='{RepairPlanUrl(organization, plan!.Value)}'>المدخلات والأدلة</a></p>";
                if (proposal.TryGetProperty("policyPlan", out var mode) && mode.ValueKind == JsonValueKind.True)
                    body += RenderPolicyPlan(organization, proposal, member.CanRun, await plans.ReadPolicyVerificationAsync(plan!.Value, token));
                else if (status == "Repaired")
                    body += RenderRepairEdits(proposal) + "<h3>الأثر المتوقع</h3>"
                        + RenderRepairGoals(proposal.GetProperty("after"), await plans.ReadPlanObjectivesAsync(plan!.Value, token));
            }
            else if (chosenPlan is not null)
                body += $"<p>حالة الخطة المختارة <bdi>{Encode(chosenPlan.Status)}</bdi></p>";
            if (links.Count > 0)
                body += "<h2>الخطط المرتبطة</h2><ul>" + string.Concat(links.Select(item =>
                    $"<li><a href='{root}/report?plan={item.Id}{compareQuery}'>أهداف النسخة {item.ObjectiveRevision}</a>"
                    + $" · <bdi>{Encode(item.Status)}</bdi></li>")) + "</ul>";
            if (candidate is not null)
                body += "<h2>مقارنة التقرير</h2>" + RenderAssessmentComparison(organization, items, candidate);
            else
                body += $"<p><a href='{root}/compare'>اختيار تقييم للمقارنة</a></p>";
            if (other.HasValue)
                body += $"<p><a href='{root}/report{activePlanQuery}'>عرض التقرير دون المقارنة</a></p>";
            if (await Membership(context, access, organization) is not { } current
                || current.Requester.AccountId != member.Requester.AccountId)
                return Results.NotFound();
            if (!await results.RecordReportViewAsync(job, current.Requester.AccountId, other, plan, token))
                return Page("<p>تعذّر تسجيل إعداد التقرير.</p>", 503);
            return Page(body + $"<p><a href='{root}'>التقييم</a></p>");
        });

        tenantRoutes.MapGet("/audit", async Task<IResult> (Guid organization, string? before, HttpContext context,
            Sc02AccessStore access, Sc02AssessmentResultStore results, OrganizationStore organizations) =>
        {
            if (await Membership(context, access, organization) is not { Role: "Admin" or "Reviewer" })
                return Results.NotFound();
            var position = before is null ? null : ReadAuditPosition(before);
            if (before is not null && position is null)
                return Results.BadRequest("مرجع صفحة التدقيق غير صالح.");

            const int pageSize = 100;
            var token = context.RequestAborted;
            var administrative = await organizations.ReadAuditAsync(organization, position, pageSize + 1, token);
            var tenant = await results.ReadAssessmentAuditAsync(position, pageSize + 1, token);
            var entries = administrative.Concat(tenant).OrderByDescending(entry => entry.Position.OccurredAt)
                .ThenByDescending(entry => entry.Position.Source).ThenByDescending(entry => entry.Position.Id)
                .Take(pageSize + 1).ToArray();
            var rows = string.Concat(entries.Take(pageSize).Select(item =>
                $"<tr><td data-label='الوقت'>{FormatObservedAt(item.Position.OccurredAt)}</td><td data-label='الحساب'><bdi>{item.Actor}</bdi></td>"
                + $"<td data-label='الإجراء'><bdi>{Encode(item.Action)}</bdi></td><td data-label='الهدف'><bdi>{Encode(item.TargetKind)} · {Encode(item.TargetKey)}</bdi></td></tr>"));
            var path = $"/organizations/{organization}/audit";
            var navigation = position.HasValue ? $"<p><a href='{path}'>أحدث الإجراءات</a></p>" : "";
            if (entries.Length > pageSize)
            {
                var last = entries[pageSize - 1].Position;
                var cursor = FormattableString.Invariant($"{last.OccurredAt.Ticks}.{last.Source}.{last.Id:N}");
                navigation += $"<p><a href='{path}?before={cursor}'>إجراءات أقدم</a></p>";
            }
            var entriesView = entries.Length == 0 ? "<p>لا توجد إجراءات في هذه الصفحة.</p>"
                : $"<table class='audit'><thead><tr><th>الوقت</th><th>الحساب</th><th>الإجراء</th><th>الهدف</th></tr></thead><tbody>{rows}</tbody></table>";
            return Page("<h1>سجل التدقيق</h1>" + entriesView + navigation + $"<a href='/organizations/{organization}'>المؤسسة</a>");
        });
    }

    private static AuditPosition? ReadAuditPosition(string cursor)
    {
        var fields = cursor.Split('.');
        return fields.Length == 3 && long.TryParse(fields[0], out var ticks) && ticks > 0 && ticks < DateTime.MaxValue.Ticks
            && int.TryParse(fields[1], out var source) && source is >= 0 and <= 3 && Guid.TryParseExact(fields[2], "N", out var id)
            ? new(new DateTime(ticks, DateTimeKind.Utc), source, id) : null;
    }

    private static string RenderReportItems(Guid organization, IReadOnlyList<ReportItem> items)
    {
        var coverage = string.Join(" · ", items.GroupBy(item => item.Status).Select(group => $"{ScopeJobStatus(group.Key)} ({group.Count()})"));
        var verdicts = string.Join(" ", items.Where(item => item.Verdict is not null).GroupBy(item => item.Verdict)
            .Select(group => $"<span>{VerdictBadge(group.Key)} × {group.Count()}</span>"));
        var rows = string.Concat(items.Select(item => $"<li><div class='row'><strong>{ReportItemLink(organization, item)}</strong><span>{ReportOutcome(item)}</span></div>"
            + $"المستودع <bdi>{item.RepositoryId}</bdi>{ReportScope(item)}"
            + $" · <span class='meta'>نسخة السياسة <bdi>{item.PolicyVersionId}</bdi></span>"
            + (items.Count > 1 ? ReportRowDetails(item) : "") + "</li>"));
        return $"<h2>النطاق والتغطية</h2><p>حالات التنفيذ · {coverage}</p><div class='verdicts'>{verdicts}</div><ul>{rows}</ul>";
    }

    private static string ReportRowDetails(ReportItem item)
    {
        var reason = item.Reason is { } code ? $"<p>سبب الحالة <bdi>{Encode(code)}</bdi></p>" : "";
        if (item.Verdict is null)
            return reason;
        var window = item.CollectionStartedAt is { } start && item.CollectedAt is { } end
            ? $"<p>نافذة الجمع {FormatObservedAt(start)} إلى {FormatObservedAt(end)}</p>" : "";
        var source = item.EvidenceSource is { } read ? $"<p>مصدر الدليل <bdi>{Encode(read)}</bdi></p>" : "";
        return "<details><summary>القراءة والدليل</summary>" + ReportReading(item) + reason + source + window + "</details>";
    }

    private static string RenderAssessmentComparison(Guid organization, IReadOnlyList<ReportItem> baseline, IReadOnlyList<ReportItem> candidate)
    {
        var before = baseline.ToDictionary(item => (item.RepositoryId, item.Check));
        var after = candidate.ToDictionary(item => (item.RepositoryId, item.Check));
        var keys = before.Keys.Union(after.Keys).OrderBy(key => key.RepositoryId).ThenBy(key => key.Check, StringComparer.Ordinal);
        var rows = string.Concat(keys.Select(key =>
        {
            before.TryGetValue(key, out var first);
            after.TryGetValue(key, out var second);
            var decision = first is null ? "أضيف إلى النطاق" : second is null ? "غير موجود في النطاق الثاني"
                : DescribeComparison(first, second);
            return $"<tr><td data-label='السؤال'><bdi>{key.RepositoryId}</bdi> · {ScopeCheckLabel(key.Check)}</td>"
                + $"<td data-label='التقييم الأول'>{ComparisonItem(organization, first)}</td>"
                + $"<td data-label='التقييم الثاني'>{ComparisonItem(organization, second)}</td>"
                + $"<td data-label='المقارنة'>{decision}</td></tr>";
        }));
        return "<table aria-label='مقارنة التقييمين'><thead><tr><th>السؤال</th><th>التقييم الأول</th><th>التقييم الثاني</th><th>المقارنة</th></tr></thead>"
            + $"<tbody>{rows}</tbody></table>";
    }

    private static string DescribeComparison(ReportItem first, ReportItem second)
    {
        if (first.Verdict is null || second.Verdict is null)
            return "لم تُنشر نتيجة نهائية لأحد التقييمين";
        if (first.Scope != second.Scope)
            return "اختلف نطاق الفحص";
        if (first.Question is null || second.Question is null)
            return "تعذّر إثبات سؤال الفحص لأحد التقييمين";
        if (first.Question != second.Question || first.Evaluator != second.Evaluator)
            return "اختلفت دلالة سؤال الفحص";
        if (first.Expected is null || second.Expected is null)
            return "شرط المقارنة غير مثبت";
        if (!SameReportValue(first.Expected, second.Expected))
            return "اختلف شرط السياسة";
        if (first.Status == "Partial" || second.Status == "Partial"
            || first.Observed is null || second.Observed is null
            || first.Verdict is "Inconclusive" or "NotApplicable" || second.Verdict is "Inconclusive" or "NotApplicable")
            return "حدود الأدلة أو تغير الانطباق تمنع حسم الفرق";
        if (first.Verdict == second.Verdict)
        {
            // A field absent from a legacy summary cannot establish a change.
            bool Missing(string field) => first.Check == "SC-24"
                && first.Observed.Value.ValueKind == JsonValueKind.Object && second.Observed.Value.ValueKind == JsonValueKind.Object
                && first.Observed.Value.TryGetProperty("id", out _) && second.Observed.Value.TryGetProperty("id", out _)
                && (!first.Observed.Value.TryGetProperty(field, out _) || !second.Observed.Value.TryGetProperty(field, out _));

            var success = Missing("latestSuccess") ? "latestSuccess" : null;
            var warning = Missing("warningPresent") ? "warningPresent" : null;
            var limitation = (success is null ? "" : " تعذرت مقارنة سجل آخر نجاح.")
                + (warning is null ? "" : " تعذرت مقارنة تحذير التحليل.");
            if (SameReportValue(first.Observed, second.Observed, success, warning))
                return limitation.Length > 0 ? "تطابقت القراءة المشتركة والحكم." + limitation
                    : "تطابقت القراءة والحكم ضمن الشرط نفسه";
            if (first.Check == "SC-24" && SameReportValue(first.Observed, second.Observed, "ageDays", success, warning))
                return limitation.Length > 0 ? "تغيّر العمر المنقضي في الحقول المشتركة." + limitation
                    : "تطابق التحليل والحكم ضمن الشرط نفسه. تغيّر العمر المنقضي فقط";
        }
        return "اختلفت القراءة أو الحكم ضمن الشرط نفسه";
    }

    private static bool SameReportValue(JsonElement? first, JsonElement? second, params string?[] ignoredProperties)
    {
        if (first is not { } a || second is not { } b)
            return first is null && second is null;
        if (a.ValueKind != b.ValueKind)
            return false;
        if (a.ValueKind == JsonValueKind.Object)
        {
            var properties = a.EnumerateObject().Where(entry => !ignoredProperties.Contains(entry.Name));
            return properties.Count() == b.EnumerateObject().Count(entry => !ignoredProperties.Contains(entry.Name))
                && properties.All(entry => b.TryGetProperty(entry.Name, out var value) && SameReportValue(entry.Value, value));
        }
        if (a.ValueKind != JsonValueKind.Array)
            return JsonElement.DeepEquals(a, b);
        var available = b.EnumerateArray().ToList();
        foreach (var value in a.EnumerateArray())
        {
            var match = available.FindIndex(item => SameReportValue(value, item));
            if (match < 0)
                return false;
            available.RemoveAt(match);
        }
        return available.Count == 0;
    }

    private static string ComparisonItem(Guid organization, ReportItem? item) => item is null ? "—"
        : ReportItemLink(organization, item) + ReportScope(item) + $" · {ReportOutcome(item)} · سياسة <bdi>{item.PolicyVersionId}</bdi>"
        + ReportReading(item)
        + (item.CollectedAt is { } time ? FormatObservedAt(time) : "");

    private static string RenderConfigurationProposals(Guid organization, IReadOnlyList<ReportItem> items)
    {
        var proposals = ConfigurationRemediation.Build(items);
        if (proposals.Count == 0) return "";
        var sections = proposals.Select(plan =>
        {
            var ordered = string.Concat(plan.Steps.Select(step =>
                $"<li>{Encode(step.Action)} <small>({ReportItemLink(organization, step.Basis)}{(step.Related is null ? "" : " · " + ReportItemLink(organization, step.Related))})</small><p>{Encode(step.Impact)}</p></li>"));
            var orderNote = plan.Steps.Any(step => step.Basis.Check == "SC-21") && plan.Steps.Any(step => step.Basis.Check == "SC-22")
                ? "<p>تحقّق من تفعيل فحص الأسرار أولًا ثم أعد قراءة حالة منع الدفع؛ قد تتغير نتيجة SC-22 بعد الخطوة الأولى.</p>" : "";
            var branch = plan.Branch is null || plan.Branch == CatalogCheckSettings.RepositoryReference ? ""
                : $" · الفرع <bdi>{Encode(plan.Branch)}</bdi>";
            return $"<article><h3>{Encode(plan.Surface)}</h3><p>المستودع <bdi>{plan.Repository}</bdi>{branch}</p>{orderNote}<ol>{ordered}</ol></article>";
        });
        return "<h2 id='remediation'>إجراءات المعالجة المستمدة من الدليل</h2><p>قبل التطبيق، يتحقق المسؤول المخوّل من بقاء الإعداد كما في الدليل، ويختبر العمليات المشروعة ويعتمد أثر التغيير. اقتصر على المستودع أو الفرع المحدد وأبقِ الطبقات الموروثة والاستثناءات وبقية الإعدادات كما هي. إذا تعذر ذلك، توقف وراجع مالك السياسة.</p>"
            + string.Concat(sections) + "<p>بعد التطبيق اليدوي، أعد تقييم كل ضابط مرتبط بنفس السياسة وافحص الدليل الجديد قبل إغلاق المخالفة.</p>";
    }

    private static string ReportReading(ReportItem item) =>
        $"<div>المطلوب <bdi>{DescribeValue(item.Expected)}</bdi>"
        + $" · المقروء <bdi>{DescribeValue(item.Observed, item.Check == "SC-19" ? "visibility" : null)}</bdi></div>";

    private static string ReportScope(ReportItem item) => CatalogCheckSettings.IsRepositoryCheck(item.Check) || item.Scope is null
        ? "" : $" · <bdi>{Encode(item.Scope)}</bdi>";

    private static string ReportOutcome(ReportItem item) => item.Verdict is { } verdict
        ? VerdictBadge(verdict) + (item.Status == "Partial" ? " · تغطية جزئية" : "") : Encode(item.Status);

    private static string ReportItemLink(Guid organization, ReportItem item)
    {
        var root = $"/organizations/{organization}/assessments/{item.JobId}";
        var evidence = item.EvidenceId is { } proof ? $" · <a href='{root}#evidence-{proof}'>الدليل</a>" : "";
        return $"<a href='{root}'>{ScopeCheckLabel(item.Check)}</a>{evidence}";
    }
}
