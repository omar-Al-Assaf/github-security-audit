using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Vanta.Persistence;

namespace Vanta.Web;

public static partial class Program
{
    private static void MapFindingRoutes(RouteGroupBuilder tenantRoutes)
    {
        const string path = "/findings";
        const string reverify = "/assessments/{baseline:guid}/reverify";
        tenantRoutes.MapGet(path, async (Guid organization, HttpContext context, Sc02AccessStore access, FindingStore store) =>
        {
            if (await Membership(context, access, organization) is null)
                return Results.NotFound();
            var token = context.RequestAborted;
            var findings = await store.ReadListAsync(null, token);
            return Page($"<h1>المخالفات</h1>{(findings.Count == 0 ? "<p>لا توجد مخالفات مثبتة.</p>" : FindingLinks(organization, findings))}<a href='/organizations/{organization}'>المؤسسة</a>");
        });

        tenantRoutes.MapGet(path + "/{id:guid}", async (Guid organization, Guid id, HttpContext context,
            IAntiforgery antiforgery, Sc02AccessStore access, FindingStore store) =>
        {
            if (await Membership(context, access, organization) is not { } member)
                return Results.NotFound();
            var token = context.RequestAborted;
            var detail = await store.ReadAsync(id, token);
            if (detail is null)
                return Results.NotFound();
            var finding = detail.Finding;
            var baseUrl = $"/organizations/{organization}";
            var evidence = string.Concat(detail.Occurrences.Select(occurrence =>
                $"<li><a href='{baseUrl}/assessments/{occurrence.JobId}#evidence-{occurrence.EvidenceId}'>{FormatObservedAt(occurrence.ObservedAt)}</a></li>"));
            var events = string.Concat(detail.Events.Select(item =>
                $"<li>{FormatObservedAt(item.At)} · {FindingEventLabel(item.Kind)} {FindingStatusLabel(item.Status)}"
                + $" <bdi>{item.Actor}</bdi> <bdi>{item.Assignee}</bdi> {Encode(item.Reason ?? "")}"
                + (item.ReverificationJobId is { } verified
                    ? $" <a href='{baseUrl}/assessments/{verified}'>المقارنة والدليل</a>" : "") + "</li>"));
            var controls = member.CanRun
                ? await FindingControlsAsync(finding, baseUrl, context, antiforgery, access, organization)
                : "";
            if (member.CanRun && detail.Occurrences.FirstOrDefault() is { } baseline)
            {
                controls += ReverificationLink(organization, baseline.JobId, finding.Id);
                var assessment = $"{baseUrl}/assessments/{baseline.JobId}";
                controls += $"<p><a href='{assessment}/repair'>مراجعة أهلية التخطيط وأهداف الإصلاح</a> · <a href='{assessment}'>دليل الحكم</a></p>";
            }
            var scope = CatalogCheckSettings.IsRepositoryCheck(finding.CheckId) ? "" : $" · الفرع <bdi>{Encode(finding.Branch)}</bdi>";
            return Page($"<h1>المخالفة {ScopeCheckLabel(finding.CheckId)}</h1>"
                + $"<p>المستودع <bdi>{finding.RepositoryId}</bdi>{scope} · الموضوع <bdi>{Encode(finding.Subject)}</bdi></p>"
                + $"<p>المتابعة {FindingStatusLabel(finding.Status)} · المسؤول <bdi>{finding.Assignee?.ToString() ?? "غير معيّن"}</bdi></p>"
                + $"<p>آخر حكم مطبّق <a href='{baseUrl}/assessments/{detail.LatestJobId}'>{VerdictBadge(detail.LatestVerdict)}</a> · {FormatObservedAt(detail.LastObservedAt)}</p>"
                + $"<div class='followup'>{controls}</div><h2>الأدلة السابقة</h2><ul>{evidence}</ul><h2>تاريخ المتابعة</h2><ul>{events}</ul>"
                + $"<a href='{baseUrl}/findings'>العودة إلى المخالفات</a>");
        });

        tenantRoutes.MapPost(path + "/{id:guid}", async (Guid organization, Guid id, HttpContext context,
            [FromForm] string action, [FromForm] long version, [FromForm] string? status, [FromForm] Guid? assignee,
            [FromForm] string? reason, Sc02AccessStore access, FindingStore store) =>
        {
            if (await Membership(context, access, organization) is not { CanRun: true })
                return Results.NotFound();
            var token = context.RequestAborted;
            if (context.Request.Form.Keys.Any(key => key is not ("__RequestVerificationToken" or "action" or "version" or "status" or "assignee" or "reason")))
                return Results.BadRequest("يقبل هذا الطلب تحديث المتابعة فقط.");
            var valid = action switch
            {
                "Status" => status is "Open" or "InProgress" or "AwaitingVerification"
                    || status == "AdministrativelyClosed" && !string.IsNullOrWhiteSpace(reason),
                "Assign" => assignee is { } account && await access.GetMembershipAsync(organization, account, token) is not null,
                "Comment" => !string.IsNullOrWhiteSpace(reason),
                _ => false
            };
            if (!valid || version < 1)
                return Results.BadRequest("تحقق من حالة المتابعة أو سبب التغيير أو المسؤول المحدد.");
            if (await Membership(context, access, organization) is not { CanRun: true } current)
                return Results.NotFound();
            var result = await store.UpdateAsync(id, version, current.Requester.AccountId, action, status, assignee, reason, token);
            if (result)
                return Results.Redirect($"/organizations/{organization}/findings/{id}");
            return await store.ReadAsync(id, token) is null ? Results.NotFound()
                : Results.Conflict("تغيرت متابعة المخالفة. افتحها مجددًا وراجع الحالة الحالية.");
        });

        tenantRoutes.MapGet(reverify, async (Guid organization, Guid baseline, [FromQuery] Guid requestKey, [FromQuery] Guid? findingId,
            [FromQuery] Guid? policyVersionId, [FromQuery] Guid? repairPlanId,
            HttpContext context, IAntiforgery antiforgery, Sc02AccessStore access, Sc02AssessmentJobStore jobs,
            FindingStore findings, RepairPlanStore plans) =>
        {
            if (await Membership(context, access, organization) is not { } member)
                return Results.NotFound();
            if (requestKey == Guid.Empty || baseline == Guid.Empty || findingId == Guid.Empty
                || policyVersionId == Guid.Empty || repairPlanId == Guid.Empty)
                return Results.BadRequest();
            var token = context.RequestAborted;
            var request = new ReverificationRequest(requestKey, baseline, findingId, policyVersionId, repairPlanId);
            var replay = await jobs.FindAuthorizedReverificationReplayAsync(member.Requester.AccountId, request, token);
            if (ReplayOrDenial(organization, "Assessment", member, replay) is { } response)
                return response;
            var linked = await findings.ReadListAsync(baseline, token);
            var matchesFinding = linked.Any(finding => findingId is null || finding.Id == findingId);
            if (repairPlanId is { } plan)
            {
                var detail = await plans.ReadAsync(plan, token);
                if (detail?.BaselineJobId != baseline || detail.Result?.GetProperty("status").GetString()
                    is not ("Repaired" or "AlreadySatisfied") || findingId is not null && !matchesFinding)
                    return Results.NotFound();
            }
            else if (!matchesFinding)
                return Results.NotFound();
            var policies = await jobs.ReadReverificationPoliciesAsync(baseline, token);
            if (policyVersionId is { } selected && !policies.Any(policy => policy.Id == selected))
                return Results.NotFound();
            var label = policyVersionId is null ? "سياسة التقييم الأصلي" : $"السياسة المختارة <bdi>{policyVersionId}</bdi>";
            return Page($"<h1>إعادة التحقق</h1><p>سيُعاد فحص الفرع المثبّت وفق {label}.</p>"
                + ReverificationForm(organization, request, antiforgery.GetAndStoreTokens(context))
                + ReverificationPolicyChoices(organization, request, policies));
        });

        tenantRoutes.MapPost(reverify, async (Guid organization,
            Guid baseline, [FromForm] Guid requestKey, [FromForm] Guid? findingId, [FromForm] Guid? policyVersionId,
            [FromForm] Guid? repairPlanId, HttpContext context,
            IAntiforgery antiforgery, Sc02AccessStore access, Sc02AssessmentJobStore jobs) =>
        {
            if (await Membership(context, access, organization) is not { } member)
                return Results.NotFound();
            if (requestKey == Guid.Empty || baseline == Guid.Empty || findingId == Guid.Empty
                || policyVersionId == Guid.Empty || repairPlanId == Guid.Empty)
                return Results.BadRequest();
            if (context.Request.Form.Keys.Any(key => key is not
                ("__RequestVerificationToken" or "requestKey" or "findingId" or "policyVersionId" or "repairPlanId")))
                return Results.BadRequest("تحقق من حقول طلب إعادة التحقق.");
            var token = context.RequestAborted;
            var request = new ReverificationRequest(requestKey, baseline, findingId, policyVersionId, repairPlanId);
            try
            {
                var previous = await jobs.FindAuthorizedReverificationReplayAsync(member.Requester.AccountId, request, token);
                if (ReplayOrDenial(organization, "Assessment", member, previous) is { } response)
                    return response;
                var connection = await jobs.ReadReverificationConnectionAsync(baseline, token);
                if (connection is not { } linked
                    || !await access.IsLinkedAsync(organization, linked.ConnectionId, linked.OwnerId, token))
                    return Results.Conflict("التقييم السابق أو اتصال GitHub غير متاح.");
                if (await Membership(context, access, organization) is not { CanRun: true } current)
                    return Results.StatusCode(403);
                var result = await jobs.AcceptAuthorizedReverificationAsync(current.Requester, request,
                    linked.ConnectionId, linked.OwnerId, token);
                return result is AssessmentAdmission.Accepted accepted
                    ? Results.Redirect($"/organizations/{organization}/assessments/{accepted.JobId}")
                    : Results.Conflict("تعذر مطابقة التقييم السابق مع المخالفة والاتصال الحالي.");
            }
            catch (NpgsqlException ex) when (ex.IsTransient)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return Page("<p>قبول إعادة التحقق غير مؤكد. أرسل الطلب نفسه لاسترجاع حالته.</p>"
                    + ReverificationForm(organization, request, antiforgery.GetAndStoreTokens(context)));
            }
        });
    }

    private static string ReverificationUrl(Guid organization, ReverificationRequest request) =>
        $"/organizations/{organization}/assessments/{request.BaselineJobId}/reverify?requestKey={request.RequestKey}"
        + (request.FindingId is { } finding ? $"&findingId={finding}" : "")
        + (request.PolicyVersionId is { } policy ? $"&policyVersionId={policy}" : "")
        + (request.RepairPlanId is { } plan ? $"&repairPlanId={plan}" : "");

    private static string ReverificationLink(Guid organization, Guid baseline, Guid? finding, Guid? plan = null) =>
        $"<p><a href='{Encode(ReverificationUrl(organization, new(Guid.NewGuid(), baseline, finding, RepairPlanId: plan)))}'>إعادة التحقق</a></p>";

    private static string ReverificationForm(Guid organization, ReverificationRequest request, AntiforgeryTokenSet form)
    {
        return $"<form method='post' action='{Encode(ReverificationUrl(organization, request))}'>"
            + Token(form) + HiddenGuid("findingId", request.FindingId) + HiddenGuid("policyVersionId", request.PolicyVersionId)
            + HiddenGuid("repairPlanId", request.RepairPlanId) + HiddenGuid("requestKey", request.RequestKey)
            + "<button>بدء إعادة التحقق</button></form>";
    }

    private static string HiddenGuid(string name, Guid? value) =>
        value is { } id ? $"<input type='hidden' name='{name}' value='{id}'>" : "";

    private static string ReverificationPolicyChoices(Guid organization, ReverificationRequest request,
        IReadOnlyList<(Guid Id, int Revision)> policies) =>
        $"<form method='get' action='/organizations/{organization}/assessments/{request.BaselineJobId}/reverify'>"
        + HiddenGuid("findingId", request.FindingId) + HiddenGuid("repairPlanId", request.RepairPlanId)
        + HiddenGuid("requestKey", Guid.NewGuid()) + "<label>سياسة التقييم <select name='policyVersionId' required>"
        + "<option value=''>اختر نسخة أخرى</option>"
        + string.Concat(policies.Select(policy => $"<option value='{policy.Id}'>نسخة {policy.Revision} · {policy.Id}</option>"))
        + "</select></label><button>مراجعة الاختيار</button></form>";

    private static string ReverificationResults(Guid organization, IReadOnlyList<ReverificationComparison> comparisons)
    {
        if (comparisons.Count == 0)
            return "";
        return "<h2>مقارنة إعادة التحقق</h2><ul>" + string.Concat(comparisons.Select(item =>
        {
            var evidence = item.EvidenceId is { } id ? $" · <a href='#evidence-{id}'>دليل المقارنة</a>" : "";
            return $"<li><a href='/organizations/{organization}/findings/{item.FindingId}'>المخالفة</a> · "
                + ComparisonLabel(item.Outcome, item.Reason, item.Applied) + evidence + "</li>";
        })) + "</ul>";
    }

    private static string ComparisonLabel(string? outcome, string? reason, bool applied) => reason switch
    {
        "NonEquivalentAssessment" => "اختلف شرط المقارنة أو نطاقها أو طريقة تقييمه. بقيت المتابعة على حالها.",
        "InsufficientEvidence" => "الدليل غير كافٍ للحسم. راجع حدود القراءة.",
        "FollowUpChanged" or "NewerEvidencePresent" =>
            (outcome == "Resolved" ? "أشارت القراءة إلى زوال المخالفة. " : "أشارت القراءة إلى استمرار المخالفة. ")
            + (reason == "FollowUpChanged" ? "تغيّرت المتابعة منذ قبول الطلب." : "سبق تطبيق دليل أحدث.")
            + " لم تُطبَّق المقارنة على السجل.",
        _ when applied && outcome == "Resolved" => "ثبت زوال المخالفة في هذه القراءة",
        _ when applied && outcome == "StillViolated" => "ثبت استمرار المخالفة في هذه القراءة",
        _ => "المقارنة غير محسومة"
    };

    private static string FindingLinks(Guid organization, IReadOnlyList<FindingSummary> findings) =>
        findings.Count == 0 ? "" : "<h2>المخالفات المثبتة</h2><ul class='findings'>" + string.Concat(findings.Select(finding =>
        {
            var branch = CatalogCheckSettings.IsRepositoryCheck(finding.CheckId) ? "" : $" · الفرع <bdi>{Encode(finding.Branch)}</bdi>";
            return $"<li><div class='row'><a href='/organizations/{organization}/findings/{finding.Id}'>{ScopeCheckLabel(finding.CheckId)}</a>"
                + $"<span class='badge neutral'>{FindingStatusLabel(finding.Status)}</span></div>"
                + $"المستودع <bdi>{finding.RepositoryId}</bdi>{branch} · الموضوع <bdi>{Encode(finding.Subject)}</bdi></li>";
        })) + "</ul>";

    private static async Task<string> FindingControlsAsync(FindingSummary finding, string baseUrl, HttpContext context,
        IAntiforgery antiforgery, Sc02AccessStore access, Guid organizationId)
    {
        var form = antiforgery.GetAndStoreTokens(context);
        var members = await access.ReadActiveMembersAsync(organizationId, context.RequestAborted);
        var roles = string.Concat(members.Select(member =>
            $"<option value='{member.AccountId}'{(member.AccountId == finding.Assignee ? " selected" : "")}>GitHub {member.GitHubUserId}</option>"));
        var target = $"{baseUrl}/findings/{finding.Id}";
        var fields = $"{Token(form)}<input type='hidden' name='version' value='{finding.Version}'>";
        var states = string.Concat(new[] { "Open", "InProgress", "AwaitingVerification", "AdministrativelyClosed" }
            .Select(state => $"<option value='{state}'{(state == finding.Status ? " selected" : "")}>{FindingStatusLabel(state)}</option>"));
        return $"<form method='post' action='{target}'>{fields}<label>حالة المتابعة <select name='status' required>"
            + $"<option value=''>اختر الحالة</option>{states}</select></label>"
            + "<label>سبب الإغلاق الإداري <input name='reason'></label><button name='action' value='Status'>حفظ الحالة</button></form>"
            + $"<form method='post' action='{target}'>{fields}<label>مسؤول المعالجة <select name='assignee' required>"
            + $"<option value=''>اختر عضوًا</option>{roles}</select></label>"
            + "<button name='action' value='Assign'>تعيين المسؤول</button></form>"
            + $"<form method='post' action='{target}'>{fields}<label>تعليق <input name='reason' required></label>"
            + "<button name='action' value='Comment'>حفظ التعليق</button></form>";
    }

    private static string FindingStatusLabel(string? status) => status switch
    {
        "Open" => "مفتوحة", "InProgress" => "قيد المعالجة", "AwaitingVerification" => "بانتظار التحقق",
        "AdministrativelyClosed" => "مغلقة إداريًا", "VerifiedResolved" => "زالت بالتحقق", _ => ""
    };

    private static string FindingEventLabel(string kind) => kind switch
    {
        "Opened" => "تسجيل المخالفة", "Reopened" => "إعادة الفتح", "Status" => "تحديث الحالة",
        "Assign" => "إسناد المعالجة", "Comment" => "تعليق", "VerifiedResolved" => "أثبت الدليل زوال المخالفة",
        "Reverified" => "أكّدت إعادة التحقق استمرار المخالفة", _ => ""
    };

    private static string FormatObservedAt(DateTime time) =>
        $"<time datetime='{time:O}' dir='ltr'>{time:yyyy-MM-dd HH:mm:ss} UTC</time>";
}
