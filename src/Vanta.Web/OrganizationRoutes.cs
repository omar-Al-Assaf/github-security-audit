using Npgsql;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Vanta.GitHub;
using Vanta.Persistence;

namespace Vanta.Web;

public static partial class Program
{
    private sealed record InvitationReview(Guid Organization, Guid Actor, GitHubAccount Recipient, string Role);
    private static readonly string[] OrganizationRoles = ["Admin", "Evaluator", "Reviewer"];

    private static void MapOrganizationRoutes(WebApplication app, RouteGroupBuilder tenantRoutes)
    {
        var accountLimit = app.Configuration.GetValue<int>("Vanta:Provisioning:PerAccountLimit");
        var pendingLimit = app.Configuration.GetValue<int>("Vanta:Provisioning:PendingLimit");
        app.MapGet("/organizations", async Task<IResult> (HttpContext context, OrganizationStore organizations) =>
        {
            if (!TrySession(context.User, out var actor, out _))
                return Results.StatusCode(403);
            var items = await organizations.ListForAccountAsync(actor, context.RequestAborted);
            var list = string.Concat(items.Select(item =>
                $"<li><a href='/organizations/{item.Organization.Id}'><bdi>{Encode(item.Organization.Name)}</bdi></a>"
                + $" · {RoleLabel(item.Role)} · {DirectoryStatus(item.Organization.Status)}<small dir='ltr'>{item.Organization.Id}</small></li>"));
            var create = accountLimit > 0 && pendingLimit > 0 ? "<p><a class='primary' href='/organizations/new'>إنشاء مؤسسة</a></p>" : "";
            return Page("<h1>مؤسساتي</h1>" + (items.Count == 0 ? "<p>لا توجد عضوية نشطة. افتح رابط الدعوة للانضمام إلى مؤسسة.</p>"
                : $"<p>اختر المؤسسة التي تريد العمل ضمنها.</p><ul>{list}</ul>") + create);
        }).RequireAuthorization();
        app.MapGet("/organizations/new", (HttpContext context, IAntiforgery csrf) => accountLimit > 0 && pendingLimit > 0
            ? Page($"<h1>إنشاء مؤسسة</h1><form method='post' action='/organizations'>{Token(csrf.GetAndStoreTokens(context))}"
                + $"{PolicyHidden("requestKey", Guid.NewGuid().ToString("D"))}<label>اسم المؤسسة <input name='name' required></label> <button>إنشاء المؤسسة</button></form><a href='/organizations'>إلغاء</a>")
            : OrganizationError("/organizations", "تهيئة المؤسسات غير مفعّلة في هذا المضيف.", 503)).RequireAuthorization();
        app.MapPost("/organizations", async Task<IResult> (HttpContext context, [FromForm] string name, [FromForm] Guid requestKey,
            OrganizationStore organizations) =>
        {
            if (!TrySession(context.User, out var actor, out _))
                return Results.StatusCode(403);
            if (accountLimit < 1 || pendingLimit < 1)
                return OrganizationError("/organizations", "تهيئة المؤسسات غير مفعّلة في هذا المضيف.", 503);
            if (string.IsNullOrWhiteSpace(name) || name.Contains('\0') || requestKey == Guid.Empty)
                return OrganizationError("/organizations/new", "أدخل اسم مؤسسة صالحًا.", 400);
            return await organizations.CreateAsync(actor, requestKey, name, accountLimit, pendingLimit, context.RequestAborted) is { } id
                ? Results.Redirect($"/organizations/{id}")
                : OrganizationError("/organizations", "تعارض طلب الإنشاء أو بلغ التجهيز الحد المسموح.", 409);
        }).RequireAuthorization();
        app.MapGet("/organizations/{organization:guid}", async Task<IResult> (Guid organization, HttpContext context,
            Sc02AccessStore access) =>
        {
            if (await Membership(context, access, organization) is not { DirectoryStatus: { } status } member)
                return Results.NotFound();
            var root = $"/organizations/{organization}";
            var work = status == "Ready" ? Workflows(organization, member)
                : $"<p>تتاح التقييمات بعد اكتمال التجهيز. <a href='{root}'>تحديث الحالة</a></p>";
            var members = status != "Ready" && member.Role == "Admin" ? $"<p><a href='{root}/members'>الأعضاء والدعوات</a></p>" : "";
            return Page($"<h1><bdi>{Encode(member.OrganizationName)}</bdi></h1><p>حالة التجهيز {DirectoryStatus(status)} · <bdi>{organization}</bdi></p>{work}{members}");
        }).RequireAuthorization();

        tenantRoutes.MapGet("/health", async Task<IResult> (
            WebTenant tenant, HttpContext context) =>
        {
            try
            {
                await using var connection = await tenant.Source.OpenConnectionAsync(context.RequestAborted);
                return Results.StatusCode(await Sc02AccessStore.HasRequiredTenantSchemaAsync(connection, context.RequestAborted) ? 200 : 503);
            }
            catch (NpgsqlException)
            {
                return Results.StatusCode(503);
            }
        });

        var membersGroup = app.MapGroup("/organizations/{organization:guid}/members").RequireAuthorization();
        membersGroup.AddEndpointFilter(RequireOrganizationAdmin);
        membersGroup.MapGet("", async (Guid organization, HttpContext context, IAntiforgery csrf, OrganizationStore organizations) =>
        {
            var path = $"/organizations/{organization}/members";
            var formToken = Token(csrf.GetAndStoreTokens(context));
            var members = await organizations.ReadMembersAsync(organization, context.RequestAborted);
            var invitations = await organizations.ReadInvitationsAsync(organization, context.RequestAborted);
            var items = string.Concat(members.Select(member => $"<li><form method='post' action='{path}/{member.Id}'>{formToken}"
                + $"{PolicyHidden("revision", member.Revision.ToString())}<bdi>{member.GitHubUserId}</bdi> "
                + $"<label>الدور {PolicySelect("role", member.Role, "اختر", OrganizationRoles)}</label> "
                + $"<label>حالة العضوية {PolicySelect("status", member.Status, "اختر", ["Active", "Disabled"])}</label> <button>حفظ</button></form></li>"));
            var inviteRows = string.Concat(invitations.Select(invite => $"<li>{Encode(invite.Login)} · {Encode(invite.Role)} · {Encode(invite.Status)} · {FormatObservedAt(invite.ExpiresAt)}"
                + (invite.Status == "Pending" ? $" · <a href='/invitations/{invite.Id}'>رابط الدعوة</a><form method='post' action='{path}/invitations/{invite.Id}/cancel'>{formToken}<button>إلغاء الدعوة</button></form>" : "") + "</li>"));
            return Page($"<h1>الأعضاء والدعوات</h1><ul>{items}</ul><h2>إصدار دعوة</h2><form method='post' action='{path}/invitations/review'>{formToken}"
                + $"<label>حساب GitHub <input name='login' required></label> <label>الدور {PolicySelect("role", "", "اختر", OrganizationRoles)}</label> <button>مراجعة الدعوة</button></form>"
                + $"<ul>{inviteRows}</ul><a href='/organizations/{organization}'>المؤسسة</a>");
        });
        membersGroup.MapPost("/{id:guid}", async Task<IResult> (Guid organization, Guid id, HttpContext context, OrganizationStore organizations,
            [FromForm] long revision, [FromForm] string role, [FromForm] string status) =>
        {
            if (!TrySession(context.User, out var actor, out _))
                return Results.StatusCode(403);
            var path = $"/organizations/{organization}/members";
            return await organizations.UpdateMemberAsync(organization, actor, id, revision, role, status, context.RequestAborted)
                ? Results.Redirect(path) : OrganizationError(path, "تعذّر التغيير. تحقق من الإصدار ووجود مسؤول فعّال آخر عند الحاجة.", 409);
        });
        membersGroup.MapPost("/invitations/review", async Task<IResult> (Guid organization, HttpContext context, IAntiforgery csrf,
            IDataProtectionProvider protection, GitHubDirectory github, [FromForm] string login, [FromForm] string role) =>
        {
            var path = $"/organizations/{organization}/members";
            if (!TrySession(context.User, out var actor, out _))
                return Results.StatusCode(403);
            var recipient = OrganizationRoles.Contains(role) ? await github.FindAccountAsync(login.Trim(), context.RequestAborted) : null;
            if (recipient is null)
                return OrganizationError(path, "تعذّر التحقق من حساب GitHub أو الدور المختار.", 400);
            var proof = protection.CreateProtector("Vanta.Invitation.v1").Protect(JsonSerializer.Serialize(new InvitationReview(organization, actor, recipient, role)));
            return Page($"<h1>مراجعة الدعوة</h1><p>الحساب <bdi>{Encode(recipient.Login)}</bdi> · الدور {Encode(role)}</p>"
                + $"<form method='post' action='{path}/invitations'>{Token(csrf.GetAndStoreTokens(context))}{PolicyHidden("confirmation", proof)}<button>إصدار الدعوة</button></form><a href='{path}'>إلغاء</a>");
        });
        membersGroup.MapPost("/invitations", async Task<IResult> (Guid organization, HttpContext context, IDataProtectionProvider protection,
            OrganizationStore organizations, [FromForm] string confirmation) =>
        {
            var path = $"/organizations/{organization}/members";
            var review = ReadProtectedForm<InvitationReview>(protection.CreateProtector("Vanta.Invitation.v1"), confirmation);
            if (!TrySession(context.User, out var actor, out _) || review is null || review.Actor != actor || review.Organization != organization)
                return OrganizationError(path, "تعذّر التحقق من مراجعة الدعوة.", 400);
            if (await organizations.InviteAsync(organization, actor, review.Recipient.Id, review.Recipient.Login,
                    review.Role, context.RequestAborted) is not { } id)
                return OrganizationError(path, "الحساب عضو حالي أو لديه دعوة معلّقة.", 409);
            return Page($"<h1>أُصدرت الدعوة</h1><p><a href='/invitations/{id}'>رابط الدعوة للمشاركة</a></p><a href='{path}'>الأعضاء والدعوات</a>");
        });
        membersGroup.MapPost("/invitations/{id:guid}/cancel", async Task<IResult> (Guid organization, Guid id, HttpContext context,
            OrganizationStore organizations, [FromForm] IFormCollection form) =>
        {
            var path = $"/organizations/{organization}/members";
            if (!TrySession(context.User, out var actor, out _))
                return Results.StatusCode(403);
            return await organizations.CancelInvitationAsync(organization, actor, id, context.RequestAborted)
                ? Results.Redirect(path) : OrganizationError(path, "الدعوة غير معلّقة أو غير متاحة.", 409);
        });
        app.MapGet("/invitations/{id:guid}", async Task<IResult> (Guid id, HttpContext context, IAntiforgery csrf, OrganizationStore organizations) =>
        {
            if (!TrySession(context.User, out var actor, out _)
                || await organizations.ReadInvitationForAccountAsync(id, actor, context.RequestAborted) is not { } invite)
                return Results.NotFound();
            var action = invite.Status == "Pending" ? $"<form method='post' action='/invitations/{id}'>{Token(csrf.GetAndStoreTokens(context))}<button>قبول الدعوة</button></form>" : "";
            return Page($"<h1>دعوة إلى {Encode(invite.OrganizationName)}</h1><p>الدور {Encode(invite.Role)} · الحالة {Encode(invite.Status)}</p>{action}");
        }).RequireAuthorization();
        app.MapPost("/invitations/{id:guid}", async Task<IResult> (Guid id, HttpContext context, OrganizationStore organizations,
            [FromForm] IFormCollection form) =>
        {
            if (!TrySession(context.User, out var actor, out _)
                || await organizations.ReadInvitationForAccountAsync(id, actor, context.RequestAborted) is null)
                return Results.NotFound();
            return await organizations.AcceptInvitationAsync(id, actor, context.RequestAborted) is { } organization
                ? Results.Redirect($"/organizations/{organization}") : OrganizationError($"/invitations/{id}", "الدعوة غير قابلة للقبول حاليًا.", 409);
        }).RequireAuthorization();
    }

    private static IResult OrganizationError(string path, string message, int status) =>
        Page($"<h1>إدارة المؤسسة</h1><p role='alert'>{Encode(message)}</p><a href='{path}'>العودة</a>", status);

    private static string DirectoryStatus(string status) => status switch
    {
        "Pending" => "بانتظار التجهيز", "Provisioning" => "جارٍ التجهيز", "Ready" => "جاهزة", _ => "تعذّر التجهيز"
    };
}
