using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Vanta.Persistence;

namespace Vanta.Web;

public static partial class Program
{
    private static void MapJobActions(RouteGroupBuilder tenantRoutes)
    {
        tenantRoutes.MapGet("/notifications", async Task<IResult> (Guid organization, Guid? before,
            HttpContext context, Sc02AccessStore access, Sc02AssessmentLeaseStore leases) =>
        {
            if (await Membership(context, access, organization) is not { } member)
                return Results.NotFound();
            var notifications = await leases.ReadJobNotificationsAsync(member.Requester.AccountId, before, context.RequestAborted);
            var root = $"/organizations/{organization}/notifications";
            var items = string.Concat(notifications.Take(50).Select(item =>
                $"<li><a href='{JobUrl(organization, item.JobId, item.Kind)}'>{JobKindLabel(item.Kind)}</a>"
                + $" · {TerminalJobLabel(item.Status)} · {FormatObservedAt(item.CreatedAt)}"
                + (item.Reason is { } reason ? $" · <bdi>{Encode(reason)}</bdi>" : "") + "</li>"));
            var page = items.Length == 0 ? "<p>لا توجد تنبيهات في هذه الصفحة.</p>" : $"<ul>{items}</ul>";
            if (notifications.Count > 50)
                page += $"<a href='{root}?before={notifications[49].JobId}'>التنبيهات الأقدم</a>";
            return Page($"<h1>تنبيهات المهام</h1>{page}<p><a href='/organizations/{organization}'>المؤسسة</a></p>");
        });

        tenantRoutes.MapPost("/jobs/{job:guid}/cancel", async Task<IResult> (Guid organization,
            Guid job, [FromForm] string confirmation, HttpContext context, Sc02AccessStore access, Sc02AssessmentLeaseStore leases) =>
        {
            if (await Membership(context, access, organization) is not { } member)
                return Results.NotFound();
            if (confirmation != "yes")
                return Results.BadRequest();
            if (!member.CanRun)
                return Results.StatusCode(403);
            var token = context.RequestAborted;
            if (await leases.ReadJobRequesterAsync(job, token) is not { } requester)
                return Results.NotFound();
            if (member.Role != "Admin" && member.Requester.AccountId != requester)
                return Results.StatusCode(403);
            if (await Membership(context, access, organization) is not { CanRun: true } current)
                return Results.StatusCode(403);
            if (await leases.CancelRequestedJobAsync(job, current.Requester.AccountId, current.Role == "Admin", token) is not { } result)
                return Results.StatusCode(403);
            var target = JobUrl(organization, job, result.Kind);
            return result.Status == "Cancelled" ? Results.Redirect(target)
                : Page($"<p>انتهت المهمة قبل تطبيق الإلغاء.</p><a href='{target}'>عرض حالتها</a>", 409);
        });

        tenantRoutes.MapPost("/jobs/{job:guid}/retry", async Task<IResult> (Guid organization,
            Guid job, [FromForm] Guid requestKey, HttpContext context, Sc02AccessStore access, Sc02AssessmentLeaseStore leases) =>
        {
            if (await Membership(context, access, organization) is not { CanRun: true })
                return Results.StatusCode(403);
            if (requestKey == Guid.Empty)
                return Results.BadRequest();
            var token = context.RequestAborted;
            if (await leases.ReadFailedJobConnectionAsync(job, token) is not { } link
                || !await access.IsLinkedAsync(organization, link.ConnectionId, link.OwnerId, token))
                return Results.NotFound();
            if (await Membership(context, access, organization) is not { CanRun: true } current)
                return Results.StatusCode(403);
            var queued = await leases.RetryFailedJobAsync(job, current.Requester, requestKey, token);
            return queued is { } result ? Results.Redirect(JobUrl(organization, result.JobId, result.Kind))
                : Page("<p>تعذّر قبول طلب المحاولة الجديدة. راجع الاتصال وحالة المهمة السابقة.</p>", 409);
        });
    }

    private static async Task<string> JobCancellationFormAsync(Guid organization, Guid job, string status, Sc02Membership member,
        HttpContext context, IAntiforgery csrf, Sc02AssessmentLeaseStore leases)
    {
        if (status is not ("Queued" or "RetryWaiting" or "Running") || !member.CanRun
            || member.Role != "Admin" && await leases.ReadJobRequesterAsync(job, context.RequestAborted) != member.Requester.AccountId)
            return "";
        var token = Token(csrf.GetAndStoreTokens(context));
        return $"<form method='post' action='/organizations/{organization}/jobs/{job}/cancel'>{token}"
            + "<input type='hidden' name='confirmation' value='yes'><button>إلغاء المهمة</button></form>";
    }

    // A current member can recover an existing receipt. Only a new request requires CanRun.
    private static IResult? ReplayOrDenial(Guid organization, string kind, Sc02Membership member, AssessmentAdmission? previous) =>
        previous switch
        {
            AssessmentAdmission.Accepted receipt => Results.Redirect(JobUrl(organization, receipt.JobId, kind)),
            not null => Results.Conflict(),
            null when !member.CanRun => Results.StatusCode(StatusCodes.Status403Forbidden),
            _ => null
        };

    private static string JobUrl(Guid organization, Guid job, string kind) => kind == "RepairPlan"
        ? RepairPlanUrl(organization, job) : $"/organizations/{organization}/assessments/{job}";

    private static string JobKindLabel(string kind) => kind == "RepairPlan" ? "خطة إصلاح" : "تقييم أو إعادة تحقق";

    private static async Task<string> JobRetryControlsAsync(Guid organization, Guid job, string status, Sc02Membership member,
        HttpContext context, IAntiforgery csrf, Sc02AssessmentLeaseStore leases)
    {
        var link = await leases.ReadRetryOriginAsync(job, context.RequestAborted) is { } previous
            ? $"<p><a href='{JobUrl(organization, previous.JobId, previous.Kind)}'>المهمة المتعثرة السابقة</a></p>" : "";
        if (status != "Failed" || !member.CanRun)
            return link;
        var token = Token(csrf.GetAndStoreTokens(context));
        return link + $"<form method='post' action='/organizations/{organization}/jobs/{job}/retry'>{token}"
            + $"<input type='hidden' name='requestKey' value='{Guid.NewGuid()}'>"
            + "<button>طلب مهمة جديدة بعد معالجة السبب</button></form>";
    }

    private static string TerminalJobLabel(string status) => status switch
    {
        "Completed" => "اكتملت", "Partial" => "اكتملت بتغطية جزئية",
        "Failed" => "تعذّرت", _ => "أُلغيت"
    };
}
