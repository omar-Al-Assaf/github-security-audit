using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Vanta.Persistence;

namespace Vanta.Web;

public static partial class Program
{
    private const string UnverifiedBypass = "تعذّر التحقق من أحد مراجع الاستثناءات من أدلة المؤسسة المتاحة لاتصال مفوّض. راجع دليل مجموعة القواعد والطرف ووضع التجاوز.";

    private sealed record PolicyConfirmation(Guid Id, Guid Organization, Guid Account, Guid? BaseVersion,
        string Name, JsonElement Requirements);

    private static void MapPolicyRoutes(RouteGroupBuilder tenantRoutes)
    {
        var group = tenantRoutes.MapGroup("/policies");
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            if (!Guid.TryParse(context.Request.RouteValues["organization"]?.ToString(), out var organization))
                return Results.NotFound();
            var access = context.RequestServices.GetRequiredService<Sc02AccessStore>();
            if (await Membership(context, access, organization) is not { Role: "Admin" })
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await next(invocation);
        });

        group.MapGet("", async (Guid organization, HttpContext context, PolicyVersionStore policies) =>
        {
            var path = $"/organizations/{organization}/policies";
            var versions = await policies.ListAsync(context.RequestAborted);
            var list = versions.Count == 0 ? "<p>لا توجد سياسات تقييم محفوظة.</p>"
                : "<ul>" + string.Concat(versions.Select(version =>
                    $"<li><a href='{path}/{version.Id}'>{PolicyName(version)} · النسخة {version.VersionNumber}</a></li>")) + "</ul>";
            return Page($"<h1>سياسات التقييم</h1><p><a class='primary' href='{path}/new'>إنشاء سياسة</a></p>{list}<a href='/organizations/{organization}'>المؤسسة</a>");
        });
        group.MapGet("/new", (Guid organization, HttpContext context, IAntiforgery antiforgery) =>
            PolicyEditor($"/organizations/{organization}/policies", null, AssessmentPolicyInput.Empty, antiforgery.GetAndStoreTokens(context)));
        group.MapGet("/{versionId:guid}", async Task<IResult> (Guid organization, Guid versionId, HttpContext context, PolicyVersionStore policies) =>
        {
            var path = $"/organizations/{organization}/policies";
            if (await policies.ReadAsync(versionId, context.RequestAborted) is not { } version)
                return Results.NotFound();
            var approver = version.ApprovedBy is { } account ? $"المعتمِد <bdi>{account}</bdi>" : "المعتمِد غير مسجّل";
            var approvedAt = version.ApprovedAt.ToString("u", CultureInfo.InvariantCulture);
            var input = AssessmentPolicyInput.FromVersion(version);
            return Page($"<h1>{PolicyName(version)}</h1><p>النسخة {version.VersionNumber} · مرجع النسخة <bdi>{version.Id}</bdi></p>"
                + $"<p>{approver} · وقت الاعتماد <bdi>{approvedAt}</bdi></p>"
                + PolicySettings(input, HasUnrecordedBypass(version, input))
                + $"<p><a href='{path}/{version.Id}/edit'>إعداد نسخة معدّلة</a> · <a href='{path}'>سياسات التقييم</a></p>");
        });
        group.MapGet("/{versionId:guid}/edit", async Task<IResult> (Guid organization, Guid versionId, HttpContext context, IAntiforgery antiforgery,
            PolicyVersionStore policies) =>
        {
            var path = $"/organizations/{organization}/policies";
            if (await policies.ReadAsync(versionId, context.RequestAborted) is not { } version)
                return Results.NotFound();
            var input = AssessmentPolicyInput.FromVersion(version);
            var note = HasUnrecordedBypass(version, input) ? "قائمة الاستثناءات غير مسجّلة بصيغة معتمدة في هذه النسخة. اختر إعداد الفحص للنسخة الجديدة." : null;
            return PolicyEditor(path, versionId, input, antiforgery.GetAndStoreTokens(context), note);
        });

        group.MapPost("/{versionId:guid?}", async Task<IResult> (Guid organization, Guid? versionId, [FromForm] IFormCollection form,
            HttpContext context, IAntiforgery antiforgery, IDataProtectionProvider protection, Sc02AccessStore access,
            PolicyVersionStore policies, PolicyBypassReferences bypassReferences) =>
        {
            var path = $"/organizations/{organization}/policies";
            var token = context.RequestAborted;
            var protector = protection.CreateProtector("Vanta.AssessmentPolicy.Confirmation.v1");
            var intent = form["intent"].ToString();
            if (intent == "approve")
            {
                if (ReadProtectedForm<PolicyConfirmation>(protector, form["confirmation"].ToString()) is not { } confirmation
                    || confirmation.Organization != organization || confirmation.BaseVersion != versionId)
                    return PolicyError(path, "تعذّر التحقق من مراجعة السياسة. افتح النموذج وراجعها من جديد.", 400);
                if (await Membership(context, access, organization) is not { Role: "Admin" } member
                    || member.Requester.AccountId != confirmation.Account)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var confirmationUrl = $"{path}/{confirmation.Id}";
                if ((await policies.ReadAsync(confirmation.Id, token))?.ApprovedBy == confirmation.Account)
                    return Results.Redirect(confirmationUrl);
                if (!await VerifyBypassReferencesAsync(bypassReferences, organization, confirmation.Requirements, token))
                    return PolicyError(path, UnverifiedBypass, 400);
                if (await Membership(context, access, organization) is not { Role: "Admin" } current
                    || current.Requester.AccountId != confirmation.Account)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var approved = await policies.ApproveAsync(versionId, confirmation.Name, current.Requester.AccountId,
                    confirmation.Requirements, token, confirmation.Id);
                if (approved == confirmation.Id || (await policies.ReadAsync(confirmation.Id, token))?.ApprovedBy == confirmation.Account)
                    return Results.Redirect(confirmationUrl);
                return PolicyError(path, "اعتمد مسؤول نسخة أحدث أثناء التحرير. راجع أحدث نسخة قبل إعداد تعديل جديد.", 409);
            }

            if (versionId is { } opened && await policies.ReadAsync(opened, token) is null)
                return Results.NotFound();
            if (AssessmentPolicyInput.Read(form) is not { } input)
                return PolicyError(path, "تعذّر قراءة حقول السياسة. افتح النموذج من جديد.", 400);
            var formToken = antiforgery.GetAndStoreTokens(context);
            if (intent == "add-check")
                return PolicyEditor(path, versionId, input, formToken);
            if (intent == "add-bypass")
                return PolicyEditor(path, versionId, input with { BypassApprovals = [.. input.BypassApprovals, BypassApprovalFields.Empty] }, formToken);
            if (intent.Length == 0 && int.TryParse(form["removeBypass"].ToString(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var index) && index < input.BypassApprovals.Count)
                return PolicyEditor(path, versionId, input with { BypassApprovals = input.BypassApprovals.Where((_, position) => position != index).ToArray() }, formToken);
            if (intent != "review")
                return PolicyError(path, "إجراء السياسة غير صالح.", 400);
            if (input.Validate(out var requirements) is { } error)
                return PolicyEditor(path, versionId, input, formToken, error, 400);
            if (!await VerifyBypassReferencesAsync(bypassReferences, organization, requirements, token))
                return PolicyEditor(path, versionId, input, formToken, UnverifiedBypass, 400);
            if (await Membership(context, access, organization) is not { Role: "Admin" } reviewer)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var name = input.Name.Trim();
            var reviewed = new PolicyConfirmation(Guid.NewGuid(), organization, reviewer.Requester.AccountId, versionId, name, requirements);
            var signed = protector.Protect(JsonSerializer.Serialize(reviewed));
            var returnPath = versionId is { } basis ? $"{path}/{basis}" : path;
            return Page($"<h1>مراجعة سياسة التقييم</h1><p><bdi>{Encode(name)}</bdi></p>{PolicySettings(input)}"
                + $"<form method='post' action='{returnPath}'>{Token(formToken)}{PolicyHidden("confirmation", signed)}"
                + $"<button name='intent' value='approve'>اعتماد النسخة</button></form><a href='{returnPath}'>إلغاء</a>");
        });
    }

    private static Task<bool> VerifyBypassReferencesAsync(PolicyBypassReferences references, Guid organization,
        JsonElement requirements, CancellationToken token) => requirements.TryGetProperty("SC-10", out var check)
        ? references.AreVerifiedAsync(organization, check.GetProperty("approvedBypassActors"), token)
        : Task.FromResult(true);

    private static string RenderStatusApps(string apps) => string.Concat(apps.Split('\n', StringSplitOptions.RemoveEmptyEntries).Append("").Select(row =>
    {
        var split = row.LastIndexOf('=');
        var name = split < 0 ? row : row[..split];
        var id = split < 0 ? "" : row[(split + 1)..];
        return $"<label>اسم فحص الحالة<input name='checkContext' dir='ltr' value='{Encode(name)}'></label>"
            + $"<label>معرّف تطبيق GitHub الناشر<input name='checkAppId' inputmode='numeric' dir='ltr' value='{Encode(id)}'></label>";
    }));

    private static string PolicyName(PolicyVersion version) => version.Name is { } name ? Encode(name)
        : $"سياسة سابقة <bdi>{version.PolicyId}</bdi>";

    private static bool HasUnrecordedBypass(PolicyVersion version, AssessmentPolicyInput input) =>
        !input.CheckBypass && version.Requirements.TryGetProperty("SC-10", out _);

    private static IResult PolicyError(string path, string error, int status) =>
        Page($"<h1>سياسة التقييم</h1><p role='alert'>{Encode(error)}</p><a href='{path}'>سياسات التقييم</a>", status);

    private static IResult PolicyEditor(string path, Guid? versionId, AssessmentPolicyInput input, AntiforgeryTokenSet csrf,
        string? message = null, int? status = null)
    {
        var title = versionId is null ? "إنشاء سياسة تقييم" : "إعداد نسخة سياسة معدّلة";
        var action = versionId is { } existing ? $"{path}/{existing}" : path;
        var alert = message is null ? "" : $"<p role='alert'>{Encode(message)}</p>";
        var rows = string.Concat(input.BypassApprovals.Select(RenderBypassFields));
        var branch = input.BranchChecks ?? CatalogBranchPolicyInput.Empty;
        var additional = string.Concat(CatalogRepositoryPolicyInput.Checks.Select(check =>
            CatalogRepositoryPolicyInput.Editor(check, ScopeCheckLabel(check), input.AdditionalChecks?.Fields.GetValueOrDefault(check))));
        return Page($$"""
            <h1>{{title}}</h1>{{alert}}
            <form method='post' action='{{action}}'>{{Token(csrf)}}
            <p><label>اسم السياسة <input name='name' value='{{Encode(input.Name)}}' required></label></p>
            <div class="tools"><a href="#branch">حماية الفرع</a><a href="#repository">المستودع وخدمات الأمان</a><a href="#review">مراجعة السياسة</a></div>
            <fieldset id="branch"><legend>حماية الفرع</legend>
            <p>{{PolicyCheckbox("requirePullRequest", "SC-01 · اشتراط Pull Request", input.RequirePullRequest)}}</p>
            <p><label><bdi>SC-02</bdi> · الحد الأدنى للموافقات <input type='number' name='requiredApprovals' min='0' max='2147483647' step='1' value='{{Encode(input.RequiredApprovals)}}'></label> <small>اتركه فارغًا إذا لم تختر الفحص.</small></p>
            <p>{{PolicyCheckbox("blockForcePush", "SC-03 · منع الدفع القسري", input.BlockForcePush)}}</p>
            <p>{{PolicyCheckbox("blockBranchDeletion", "SC-04 · تقييد حذف الفرع", branch.BlockDeletion)}}</p>
            <p><label><bdi>SC-05</bdi> · أسماء فحوص الحالة المطلوبة، اسم في كل سطر
            <textarea name='statusContexts' dir='ltr' rows='3'>{{Encode(branch.Contexts)}}</textarea></label></p>
            <fieldset><legend>SC-06 · التطبيق الذي ينشر نتيجة الفحص</legend>
            {{RenderStatusApps(branch.Apps)}}
            <button name='intent' value='add-check' formnovalidate>إضافة فحص آخر</button></fieldset>
            <p>{{PolicyCheckbox("dismissStaleApprovals", "SC-07 · إبطال الموافقات القديمة", branch.DismissStaleApprovals)}}</p>
            <p>{{PolicyCheckbox("requireLastPushApproval", "SC-08 · موافقة مستقلة على آخر دفع", branch.RequireLastPushApproval)}}</p>
            <p>{{PolicyCheckbox("requireSignedCommits", "SC-09 · توقيع الالتزامات", branch.RequireSignedCommits)}}</p>
            <p>{{PolicyCheckbox("checkBypass", "SC-10 · اعتماد استثناءات مجموعات القواعد", input.CheckBypass)}}</p>
            <p>تفعيل الفحص بقائمة فارغة يعني عدم اعتماد أي استثناء. تُطابق المراجع المدخلة مع أدلة المؤسسة المحفوظة.</p>
            {{rows}}<p><button name='intent' value='add-bypass' formnovalidate>إضافة استثناء</button></p></fieldset>
            <details id="repository" open><summary>إعدادات Actions والمستودع وخدمات الأمان</summary>
            <p>اختر تضمين الضابط ثم حدّد شرطه.</p>{{additional}}</details>
            <p id='review'><button name='intent' value='review'>مراجعة قبل الاعتماد</button></p></form><a href='{{action}}'>إلغاء</a>
            """, status);
    }

    private static string RenderBypassFields(BypassApprovalFields row, int index) => $$"""
        <fieldset><legend>الاستثناء {{index + 1}}</legend>
        <p><label>معرّف مجموعة القواعد <input name='rulesetId' inputmode='numeric' value='{{Encode(row.RulesetId)}}'></label></p>
        <p><label>نوع المصدر {{PolicySelect("sourceType", row.SourceType, "اختر النوع", ["Repository", "Organization", "Enterprise"])}}</label>
        <label>اسم المصدر <input name='source' value='{{Encode(row.Source)}}'></label></p>
        <p><label>نوع الطرف {{PolicySelect("actorType", row.ActorType, "اختر النوع", ["Integration", "RepositoryRole", "Team", "User", "EnterpriseRole", "OrganizationAdmin", "EnterpriseOwner", "DeployKey"])}}</label>
        <label>معرّف الطرف <input name='actorId' inputmode='numeric' value='{{Encode(row.ActorId)}}'></label>
        <small>اترك المعرّف فارغًا لأنواع الأطراف التي تمثّل فئة كاملة.</small></p>
        <p><label>وضع التجاوز {{PolicySelect("bypassMode", row.BypassMode, "أي وضع", ["always", "pull_request", "exempt"])}}</label></p>
        <button name='removeBypass' value='{{index}}' formnovalidate>إزالة هذا الاستثناء</button></fieldset>
        """;

    private static string PolicySettings(AssessmentPolicyInput input, bool unrecordedBypass = false)
    {
        var items = new List<string>();
        if (input.RequirePullRequest)
            items.Add("<li><bdi>SC-01</bdi> · اشتراط Pull Request</li>");
        if (!string.IsNullOrWhiteSpace(input.RequiredApprovals))
            items.Add($"<li><bdi>SC-02</bdi> · الحد الأدنى للموافقات <bdi>{Encode(input.RequiredApprovals.Trim())}</bdi></li>");
        if (input.BlockForcePush)
            items.Add("<li><bdi>SC-03</bdi> · منع الدفع القسري</li>");
        if (input.BranchChecks is { } branch)
        {
            if (branch.BlockDeletion)
                items.Add($"<li>{ScopeCheckLabel("SC-04")}</li>");
            if (!string.IsNullOrWhiteSpace(branch.Contexts))
                items.Add($"<li>{ScopeCheckLabel("SC-05")} <pre dir='ltr'>{Encode(branch.Contexts.Trim())}</pre></li>");
            if (!string.IsNullOrWhiteSpace(branch.Apps))
                items.Add($"<li>{ScopeCheckLabel("SC-06")} <pre dir='ltr'>{Encode(branch.Apps.Trim())}</pre></li>");
            if (branch.DismissStaleApprovals)
                items.Add($"<li>{ScopeCheckLabel("SC-07")}</li>");
            if (branch.RequireLastPushApproval)
                items.Add($"<li>{ScopeCheckLabel("SC-08")}</li>");
            if (branch.RequireSignedCommits)
                items.Add($"<li>{ScopeCheckLabel("SC-09")}</li>");
        }
        if (input.CheckBypass)
        {
            var entries = string.Concat(input.BypassApprovals.Where(row => !row.IsEmpty).Select(row =>
                $"<li>مجموعة <bdi>{Encode(row.RulesetId.Trim())}</bdi> من <bdi>{Encode(row.SourceType)} · {Encode(row.Source.Trim())}</bdi>"
                + $" · طرف <bdi>{Encode(row.ActorType)} {Encode(row.ActorId.Trim())}</bdi> · وضع التجاوز <bdi>{Encode(string.IsNullOrWhiteSpace(row.BypassMode) ? "أي وضع" : row.BypassMode.Trim())}</bdi></li>"));
            var details = entries.Length == 0 ? "<p>لا توجد استثناءات معتمدة.</p>" : $"<ul>{entries}</ul>";
            items.Add($"<li><bdi>SC-10</bdi> · اعتماد استثناءات مجموعات القواعد{details}</li>");
        }
        else if (unrecordedBypass)
            items.Add("<li><bdi>SC-10</bdi> · قائمة الاستثناءات غير مسجّلة بصيغة معتمدة.</li>");
        if (input.AdditionalChecks is { } additional)
            items.AddRange(additional.Fields.Select(check =>
                $"<li>{ScopeCheckLabel(check.Key)} <bdi>{DescribePolicy(check.Value)}</bdi></li>"));
        return items.Count == 0 ? "<p>لا توجد إعدادات معروضة.</p>" : "<ul>" + string.Concat(items) + "</ul>";
    }

    private static string PolicyCheckbox(string name, string label, bool selected) =>
        $"<label><input type='checkbox' name='{name}' value='true'{(selected ? " checked" : "")}> {Encode(label)}</label>";

    private static string PolicySelect(string name, string selected, string empty, string[] options) =>
        $"<select name='{name}'><option value=''>{empty}</option>"
        + string.Concat(options.Select(value => $"<option value='{value}'{(selected == value ? " selected" : "")}>{value}</option>")) + "</select>";

    private static string PolicyHidden(string name, string value) =>
        $"<input type='hidden' name='{name}' value='{Encode(value)}'>";
}
