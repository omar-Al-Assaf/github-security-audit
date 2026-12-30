using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Vanta.Persistence;

namespace Vanta.Web;

public static partial class Program
{
    private sealed record ScopeForm(string Name, Guid ConnectionId, Guid PolicyVersionId, AssessmentScopeSelection Selection);
    private sealed record ScopeReview(Guid Organization, Guid Account, Guid Id, long Revision, ScopeForm Form);
    private sealed record ScopeRunRequest(Guid Organization, Guid Account, Sc02AssessmentRequest Request);

    private static void MapAssessmentScopeRoutes(RouteGroupBuilder tenantRoutes)
    {
        var group = tenantRoutes.MapGroup("/scopes");
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            if (!Guid.TryParse(context.Request.RouteValues["organization"]?.ToString(), out var organization))
                return Results.NotFound();
            var access = context.RequestServices.GetRequiredService<Sc02AccessStore>();
            if (await Membership(context, access, organization) is not { CanRun: true })
                return Results.StatusCode(403);
            return await next(invocation);
        });

        group.MapGet("", async (Guid organization, HttpContext context, AssessmentScopeStore scopes) =>
        {
            var path = $"/organizations/{organization}/scopes";
            var saved = await scopes.ListAsync(context.RequestAborted);
            var rows = string.Concat(saved.Select(scope =>
                $"<li><a href='{path}/{scope.Id}'>{Encode(scope.Name)}</a> · {ScopePolicy(scope.PolicyName, scope.PolicyNumber, scope.PolicyVersionId)}</li>"));
            var list = rows.Length > 0 ? $"<ul>{rows}</ul>" : "<p>لا توجد نطاقات تقييم محفوظة.</p>";
            return Page($"<h1>نطاقات التقييم</h1><p><a class='primary' href='{path}/new'>إنشاء نطاق</a></p>{list}<a href='/organizations/{organization}'>المؤسسة</a>");
        });
        group.MapGet("/new", async (Guid organization, HttpContext context, IAntiforgery csrf, Sc02AccessStore access,
            AssessmentScopeStore scopes, PolicyVersionStore policies) =>
            await ScopeEditorAsync($"/organizations/{organization}/scopes", null, 0, new("", Guid.Empty, Guid.Empty, new([], [])), context, csrf, access,
                scopes, policies, organization));
        group.MapGet("/{scopeId:guid}/edit", async Task<IResult> (Guid organization, Guid scopeId, HttpContext context, IAntiforgery csrf,
            Sc02AccessStore access, AssessmentScopeStore scopes, PolicyVersionStore policies) =>
        {
            var path = $"/organizations/{organization}/scopes";
            if (await scopes.ReadAsync(scopeId, context.RequestAborted) is not { } saved)
                return Results.NotFound();
            return await ScopeEditorAsync(path, scopeId, saved.Revision,
                new(saved.Name, saved.ConnectionId, saved.PolicyVersionId, saved.Selection), context, csrf, access,
                scopes, policies, organization);
        });
        group.MapGet("/{scopeId:guid}", async Task<IResult> (Guid organization, Guid scopeId, HttpContext context, IAntiforgery csrf,
            IDataProtectionProvider protection, Sc02AccessStore access, AssessmentScopeStore scopes, Sc02AssessmentJobStore jobs) =>
        {
            var path = $"/organizations/{organization}/scopes";
            var token = context.RequestAborted;
            if (await scopes.ReadAsync(scopeId, token) is not { } saved)
                return Results.NotFound();
            if (await Membership(context, access, organization) is not { CanRun: true } member)
                return Results.StatusCode(403);
            var available = (await LinkedConnectionsAsync(scopes, access, organization, token, saved.ConnectionId)).SingleOrDefault();
            var action = "<p>تعذّر تشغيل النطاق بالاتصال أو المستودعات المحفوظة. راجع النطاق.</p>";
            var coverage = "";
            if (available is not null && saved.Selection.RepositoryIds.All(available.RepositoryIds.Contains))
            {
                coverage = RenderScopeCoverage(saved.Selection, await scopes.ReadCoverageAsync(saved, available, token));
                var request = new ScopeRunRequest(organization, member.Requester.AccountId,
                    new(Guid.NewGuid(), scopeId, saved.Revision));
                var signed = protection.CreateProtector("Vanta.AssessmentScope.Run.v1").Protect(JsonSerializer.Serialize(request));
                action = $"<form method='post' action='{path}/{scopeId}/run'>{Token(csrf.GetAndStoreTokens(context))}"
                    + $"{PolicyHidden("runRequest", signed)}<button>تشغيل التقييم</button></form>";
            }
            var runs = $"/organizations/{organization}/assessment-runs";
            var recent = await jobs.ReadRecentScopeRunsAsync(scopeId, token);
            var history = recent.Count == 0 ? "" : "<h2>أحدث طلبات التشغيل</h2><ul>" + string.Concat(recent.Select(run =>
                $"<li><a href='{runs}/{run.Id}'>{FormatObservedAt(run.AcceptedAt)}</a></li>")) + "</ul>";
            return Page($"<h1>{Encode(saved.Name)}</h1><p>إصدار النطاق {saved.Revision} · المرجع <bdi>{scopeId}</bdi></p>"
                + ScopeContents(saved.ConnectionId, saved.PolicyVersionId, saved.PolicyName, saved.PolicyNumber, saved.Selection)
                + $"{coverage}{action}<p><a href='{path}/{scopeId}/edit'>تعديل النطاق</a> · <a href='{path}'>نطاقات التقييم</a></p>{history}");
        });

        group.MapPost("/{scopeId:guid?}", async Task<IResult> (Guid organization, Guid? scopeId, [FromForm] IFormCollection form, HttpContext context,
            IAntiforgery csrf, IDataProtectionProvider protection, Sc02AccessStore access, AssessmentScopeStore scopes,
            PolicyVersionStore policies) =>
        {
            var path = $"/organizations/{organization}/scopes";
            var token = context.RequestAborted;
            var returnPath = scopeId is { } currentId ? $"{path}/{currentId}" : path;
            var protector = protection.CreateProtector("Vanta.AssessmentScope.Review.v1");
            var intent = form["intent"].ToString();
            ScopeForm input;
            long revision;
            var id = scopeId ?? Guid.NewGuid();
            ScopeReview? confirmation = null;
            if (intent == "save")
            {
                confirmation = ReadProtectedForm<ScopeReview>(protector, form["confirmation"].ToString());
                if (confirmation is null || confirmation.Organization != organization
                    || (scopeId is null ? confirmation.Revision != 0 : confirmation.Id != scopeId || confirmation.Revision <= 0))
                    return ScopeError(returnPath, "تعذّر التحقق من مراجعة النطاق. راجع الاختيارات من جديد.", 400);
                (id, revision, input) = (confirmation.Id, confirmation.Revision, confirmation.Form);
            }
            else
            {
                if (intent is not ("review" or "connection"))
                    return ScopeError(returnPath, "إجراء النطاق غير صالح.", 400);
                if (!TryReadScopeForm(form, scopeId, out var draft, out revision, out var error))
                    return ScopeError(returnPath, error, 400);
                input = draft;
                if (scopeId is not null && (await scopes.ReadAsync(id, token))?.Revision != revision)
                    return ScopeError(returnPath, "تغيّر النطاق أثناء التحرير. افتح إصداره الحالي وراجع اختياراتك.", 409);
                if (intent == "connection")
                    return await ScopeEditorAsync(path, scopeId, revision, input, context, csrf, access, scopes, policies, organization);
            }

            var connection = (await LinkedConnectionsAsync(scopes, access, organization, token, input.ConnectionId)).SingleOrDefault();
            if (connection is null || !input.Selection.RepositoryIds.All(connection.RepositoryIds.ToHashSet().Contains))
                return ScopeError(returnPath, "اختر اتصالًا مفوّضًا ومستودعات ظاهرة ضمن ذلك الاتصال.", 400);
            var policy = await policies.ReadAsync(input.PolicyVersionId, token);
            if (policy is null || !input.Selection.CheckIds.All(check => AssessmentScopeStore.PolicySupports(policy, check)))
                return ScopeError(returnPath, "اختر نسخة سياسة متاحة للمؤسسة تحتوي على قيم الفحوص المختارة.", 400);
            if (await Membership(context, access, organization) is not { CanRun: true } member
                || confirmation is not null && confirmation.Account != member.Requester.AccountId)
                return Results.StatusCode(403);
            if (confirmation is not null)
            {
                if (await scopes.SaveAsync(id, revision, connection, policy.Id, input.Name, input.Selection,
                        member.Requester.AccountId, token) is null)
                    return ScopeError(returnPath, "تغيّر النطاق أو تعذّر التحقق من الاتصال. راجع الإصدار الحالي وأعد المحاولة.", 409);
                return Results.Redirect($"{path}/{id}");
            }

            var reviewed = new ScopeReview(organization, member.Requester.AccountId, id, revision, input);
            var signed = protector.Protect(JsonSerializer.Serialize(reviewed));
            var selected = AssessmentPolicyInput.FromVersion(policy);
            var settings = selected with
            {
                RequirePullRequest = input.Selection.CheckIds.Contains("SC-01"),
                RequiredApprovals = input.Selection.CheckIds.Contains("SC-02") ? selected.RequiredApprovals : "",
                BlockForcePush = input.Selection.CheckIds.Contains("SC-03"),
                CheckBypass = input.Selection.CheckIds.Contains("SC-10"),
                BranchChecks = selected.BranchChecks?.ForChecks(input.Selection.CheckIds),
                AdditionalChecks = selected.AdditionalChecks?.ForChecks(input.Selection.CheckIds)
            };
            return Page($"<h1>مراجعة نطاق التقييم</h1><p><bdi>{Encode(input.Name)}</bdi></p>"
                + ScopeContents(connection.Id, policy.Id, policy.Name, policy.VersionNumber, input.Selection)
                + $"<h2>قيم السياسة المعتمدة للفحوص المختارة</h2>{PolicySettings(settings)}"
                + $"<form method='post' action='{returnPath}'>{Token(csrf.GetAndStoreTokens(context))}{PolicyHidden("confirmation", signed)}"
                + $"<button name='intent' value='save'>حفظ النطاق</button></form><a href='{returnPath}'>إلغاء</a>");
        });

        group.MapPost("/{scopeId:guid}/run", async Task<IResult> (Guid organization, Guid scopeId, [FromForm] string runRequest, HttpContext context,
            IDataProtectionProvider protection, Sc02AccessStore access, AssessmentScopeStore scopes, Sc02AssessmentJobStore jobs) =>
        {
            var path = $"/organizations/{organization}/scopes";
            var token = context.RequestAborted;
            var protectedRequest = ReadProtectedForm<ScopeRunRequest>(protection.CreateProtector("Vanta.AssessmentScope.Run.v1"), runRequest);
            if (protectedRequest is null || protectedRequest.Organization != organization || protectedRequest.Request.ScopeId != scopeId)
                return ScopeError($"{path}/{scopeId}", "تعذّر التحقق من طلب التشغيل. افتح النطاق مجددًا.", 400);
            if (await Membership(context, access, organization) is not { CanRun: true } member
                || protectedRequest.Account != member.Requester.AccountId)
                return Results.StatusCode(403);
            var request = protectedRequest.Request;
            var runs = $"/organizations/{organization}/assessment-runs";
            try
            {
                var replay = await jobs.FindAuthorizedReplayAsync(member.Requester.AccountId, request, token);
                if (replay is AssessmentAdmission.Accepted accepted)
                    return Results.Redirect($"{runs}/{accepted.JobId}");
                if (replay is not null)
                    return ScopeError($"{path}/{scopeId}", "تعارض طلب التشغيل مع طلب سابق.", 409);
                if (await scopes.ReadAsync(scopeId, token) is not { } saved)
                    return Results.NotFound();
                var connection = (await LinkedConnectionsAsync(scopes, access, organization, token, saved.ConnectionId)).SingleOrDefault();
                if (saved.Revision != request.ScopeRevision || connection is null)
                    return ScopeError($"{path}/{scopeId}", "تغيّر النطاق أو الاتصال. راجع الإصدار الحالي قبل التشغيل.", 409);
                if (await Membership(context, access, organization) is not { CanRun: true } current)
                    return Results.StatusCode(403);
                return await jobs.AcceptAuthorizedAsync(current.Requester, request, token, connection.Id, connection.OwnerId, group: true)
                    is AssessmentAdmission.Accepted queued ? Results.Redirect($"{runs}/{queued.JobId}")
                    : ScopeError($"{path}/{scopeId}", "تغيّر النطاق أو السياسة أو تفويض المستودعات قبل قبول التشغيل.", 409);
            }
            catch (NpgsqlException ex) when (ex.IsTransient)
            {
                return ScopeError($"{path}/{scopeId}", "قبول التشغيل غير مؤكد. أعد إرسال الطلب نفسه أو راجع أحدث طلبات النطاق.", 503);
            }
        });

        tenantRoutes.MapGet("/assessment-runs/{id:guid}", async Task<IResult> (Guid organization, Guid id,
            HttpContext context, Sc02AccessStore access, Sc02AssessmentJobStore jobs) =>
        {
            if (await Membership(context, access, organization) is null)
                return Results.NotFound();
            var token = context.RequestAborted;
            if (await jobs.ReadScopeRunAsync(id, token) is not { } run)
                return Results.NotFound();
            var root = $"/organizations/{organization}";
            var runs = root + "/assessment-runs";
            var statuses = string.Join(" · ", run.Jobs.GroupBy(job => job.Status).Select(status => $"{ScopeJobStatus(status.Key)} {status.Count()}"));
            var items = string.Concat(run.Jobs.Select(job =>
                $"<li><a href='{root}/assessments/{job.JobId}'>المستودع <bdi>{job.RepositoryId}</bdi> · {ScopeCheckLabel(job.CheckId)}</a> · {ScopeJobStatus(job.Status)}</li>"));
            return Page($"<h1>تشغيل نطاق {Encode(run.ScopeName)}</h1><p>إصدار النطاق {run.ScopeRevision} · "
                + $"{ScopePolicy(run.PolicyName, run.PolicyNumber, run.PolicyVersionId)}</p><p>{statuses}</p><ul>{items}</ul>"
                + $"<p><a href='{runs}/{id}'>تحديث الحالة</a> · <a href='{root}/assessments'>التقييمات المنشورة</a></p>");
        });
    }

    private static async Task<ScopeConnection[]> LinkedConnectionsAsync(AssessmentScopeStore scopes, Sc02AccessStore access,
        Guid organization, CancellationToken token, Guid? connectionId = null)
    {
        var connections = await scopes.ListActiveConnectionsAsync(token, connectionId);
        if (connections.Count == 0) return [];
        var links = await access.ReadActiveLinksAsync(organization, connections.Select(c => c.Id).ToArray(), token);
        return connections.Where(c => links.Contains((c.Id, c.OwnerId))).ToArray();
    }

    private static async Task<IResult> ScopeEditorAsync(string path, Guid? scopeId, long revision, ScopeForm input,
        HttpContext context, IAntiforgery csrf, Sc02AccessStore access, AssessmentScopeStore scopes, PolicyVersionStore policies,
        Guid organization)
    {
        var token = context.RequestAborted;
        var connections = await LinkedConnectionsAsync(scopes, access, organization, token);
        var versions = (await policies.ListAsync(token)).Where(version =>
            AssessmentScopeSelection.SupportedChecks.Any(check => AssessmentScopeStore.PolicySupports(version, check))).ToArray();
        if (connections.Length == 0 || versions.Length == 0)
            return ScopeError(path, "يتطلب إعداد النطاق اتصالًا مفوّضًا ونسخة سياسة تحتوي على قيم فحص متاحة.", 200);
        var selected = connections.SingleOrDefault(connection => connection.Id == input.ConnectionId) ?? connections[0];
        var connectionOptions = string.Concat(connections.Select(connection =>
            $"<option value='{connection.Id}'{(connection.Id == selected.Id ? " selected" : "")}>GitHub · {Encode(connection.OwnerLogin ?? connection.OwnerId.ToString())} · التثبيت {connection.InstallationId}</option>"));
        var versionsHtml = string.Concat(versions.Select(version =>
        {
            var name = version.Name ?? $"سياسة سابقة {version.PolicyId:D}";
            var checks = string.Join("، ", AssessmentScopeSelection.SupportedChecks.Where(check => AssessmentScopeStore.PolicySupports(version, check)));
            return $"<option value='{version.Id}'{(version.Id == input.PolicyVersionId ? " selected" : "")}>{Encode(name)} · النسخة {version.VersionNumber} · {checks}</option>";
        }));
        var captions = selected.Inventory.ToDictionary(repo => repo.Id);
        var repositories = string.Concat(selected.RepositoryIds.Select(repository =>
        {
            var caption = captions.TryGetValue(repository, out var repo)
                ? $"<bdi>{Encode(repo.Name)}</bdi> · <bdi>{repository}</bdi> · الفرع <bdi>{Encode(repo.DefaultBranch ?? "غير معلوم")}</bdi>"
                : $"<bdi>{repository}</bdi>";
            return $"<li><label><input type='checkbox' name='repositoryId' value='{repository}'{(input.Selection.RepositoryIds.Contains(repository) ? " checked" : "")}> {caption}</label></li>";
        }));
        var verified = selected.VerifiedAt is { } time ? FormatObservedAt(time) : "غير مسجّل للاتصال المجهّز مسبقًا";
        var checksHtml = string.Concat(AssessmentScopeSelection.SupportedChecks.Select(check =>
            $"<li><label><input type='checkbox' name='checkId' value='{check}'{(input.Selection.CheckIds.Contains(check) ? " checked" : "")}> {ScopeCheckLabel(check)}</label></li>"));
        var action = scopeId is { } id ? $"{path}/{id}" : path;
        var change = connections.Length > 1 ? "<button name='intent' value='connection' formnovalidate>عرض مستودعات الاتصال</button>" : "";
        return Page($$"""
            <h1>{{(scopeId is null ? "إنشاء نطاق تقييم" : "تعديل نطاق التقييم")}}</h1>
            <form method='post' action='{{action}}'>{{Token(csrf.GetAndStoreTokens(context))}}{{PolicyHidden("revision", revision.ToString(CultureInfo.InvariantCulture))}}
            <p><label>اسم النطاق <input name='name' value='{{Encode(input.Name)}}' required></label></p>
            <p><label>الاتصال <select name='connectionId'>{{connectionOptions}}</select></label> {{change}}</p>
            <p><label>نسخة السياسة <select name='policyVersionId' required><option value=''>اختر نسخة معتمدة</option>{{versionsHtml}}</select></label></p>
            <fieldset><legend>المستودعات المصرّح بها</legend><p>آخر جرد مكتمل {{verified}}. اختر من مستودع واحد إلى {{AssessmentScopeSelection.MaximumRepositories}}.</p><ul class="checks">{{repositories}}</ul></fieldset>
            <fieldset><legend>الفحوص</legend><p>اختر الفحوص المتاحة في نسخة السياسة. تطبّق فحوص الفرع على الفرع الافتراضي لكل مستودع.</p><ul class="checks">{{checksHtml}}</ul></fieldset>
            <p><button name='intent' value='review'>مراجعة النطاق</button></p></form><a href='{{action}}'>إلغاء</a>
            """);
    }

    private static bool TryReadScopeForm(IFormCollection form, Guid? scopeId, out ScopeForm input, out long revision, out string error)
    {
        input = null!;
        revision = 0;
        error = "راجع اسم النطاق واختيار الاتصال ونسخة السياسة.";
        var selectingConnection = form["intent"] == "connection";
        var name = form["name"].ToString().Trim();
        if (form["name"].Count > 1 || name.Contains('\0') || !selectingConnection && name.Length == 0
            || !Guid.TryParse(form["connectionId"], out var connection)
            || !Guid.TryParse(form["policyVersionId"], out var policy) && !selectingConnection)
            return false;
        if (scopeId is not null && (!long.TryParse(form["revision"], NumberStyles.None, CultureInfo.InvariantCulture, out revision) || revision < 1))
        {
            error = "مرجع إصدار النطاق غير صالح.";
            return false;
        }
        var repositories = form["repositoryId"];
        if (repositories.Count > AssessmentScopeSelection.MaximumRepositories)
        {
            error = "اختر 500 مستودع على الأكثر. قسّم الاختيار على أكثر من نطاق.";
            return false;
        }
        var ids = new long[repositories.Count];
        for (var index = 0; index < ids.Length; index++)
            if (!long.TryParse(repositories[index], NumberStyles.None, CultureInfo.InvariantCulture, out ids[index]) || ids[index] <= 0)
            {
                error = "أحد معرّفات المستودعات غير صالح.";
                return false;
            }
        var selection = new AssessmentScopeSelection(ids, form["checkId"].Select(check => check ?? "").ToArray());
        if (!selectingConnection && !selection.IsValid)
        {
            error = "اختر مستودعًا واحدًا على الأقل وفحصًا متاحًا واحدًا على الأقل، دون تكرار.";
            return false;
        }
        input = new(name, connection, policy, selection);
        return true;
    }

    private static T? ReadProtectedForm<T>(IDataProtector protector, string value) where T : class
    {
        if (string.IsNullOrEmpty(value))
            return null;
        try { return JsonSerializer.Deserialize<T>(protector.Unprotect(value)); }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
    }

    private static string ScopeContents(Guid connection, Guid policy, string? name, int number, AssessmentScopeSelection selection) =>
        $"<p>الاتصال <bdi>{connection}</bdi></p><p>{ScopePolicy(name, number, policy)}</p>"
        + $"<p>المستودعات <bdi>{string.Join("، ", selection.RepositoryIds)}</bdi></p>"
        + $"<p>الفحوص المختارة {string.Join(" · ", selection.CheckIds.Select(ScopeCheckLabel))}</p>"
        + "<p>تُحدد هوية الفرع الفعلي وتغطية المصادر عند التنفيذ.</p>";

    private static string ScopePolicy(string? name, int number, Guid version) =>
        $"السياسة {Encode(name ?? "سياسة سابقة")} · النسخة {number} · <bdi>{version}</bdi>";

    private static string RenderScopeCoverage(AssessmentScopeSelection selection, IReadOnlyList<ScopeCoverage> saved)
    {
        var rows = saved.ToDictionary(row => row.Check, StringComparer.Ordinal);
        return "<h2>تغطية آخر قراءة محفوظة</h2><ul>" + string.Concat(selection.CheckIds.Select(check =>
        {
            if (!rows.TryGetValue(check, out var item))
                return $"<li>{ScopeCheckLabel(check)} · مجهولة لهذا النطاق وإصدار السياسة</li>";
            var unknown = selection.RepositoryIds.Length - item.Complete - item.Incomplete - item.NotApplicable;
            return $"<li>{ScopeCheckLabel(check)} · مكتملة {item.Complete} · ناقصة أو تعذرت {item.Incomplete}"
                + $" · غير منطبقة {item.NotApplicable} · بلا قراءة {unknown}"
                + (item.ObservedAt is { } at ? $" · آخر محاولة {FormatObservedAt(at)}" : "") + "</li>";
        })) + "</ul>";
    }

    private static string ScopeCheckLabel(string check) => check switch
    {
        "SC-01" => "<bdi>SC-01</bdi> اشتراط Pull Request",
        "SC-02" => "<bdi>SC-02</bdi> الحد الأدنى للموافقات",
        "SC-03" => "<bdi>SC-03</bdi> منع الدفع القسري",
        "SC-04" => "<bdi>SC-04</bdi> تقييد حذف الفرع",
        "SC-05" => "<bdi>SC-05</bdi> اشتراط فحوص الحالة",
        "SC-06" => "<bdi>SC-06</bdi> التحقق من مصدر فحص الحالة",
        "SC-07" => "<bdi>SC-07</bdi> إبطال الموافقات القديمة",
        "SC-08" => "<bdi>SC-08</bdi> موافقة مستقلة على آخر دفع",
        "SC-09" => "<bdi>SC-09</bdi> توقيع الالتزامات",
        "SC-10" => "<bdi>SC-10</bdi> اعتماد استثناءات مجموعات القواعد",
        "SC-11" => "<bdi>SC-11</bdi> صلاحيات رمز Actions الافتراضي",
        "SC-12" => "<bdi>SC-12</bdi> موافقة Actions على طلبات الدمج",
        "SC-13" => "<bdi>SC-13</bdi> مصادر Actions المسموح بها",
        "SC-14" => "<bdi>SC-14</bdi> تثبيت Actions بمعرّف الالتزام",
        "SC-15" => "<bdi>SC-15</bdi> أسرار تشغيل Fork الخاص",
        "SC-16" => "<bdi>SC-16</bdi> رمز الكتابة في تشغيل Fork الخاص",
        "SC-17" => "<bdi>SC-17</bdi> الموافقة قبل تشغيل مساهمات Fork",
        "SC-18" => "<bdi>SC-18</bdi> اعتماد مفاتيح النشر القابلة للكتابة",
        "SC-19" => "<bdi>SC-19</bdi> ظهور المستودع",
        "SC-20" => "<bdi>SC-20</bdi> نقل Webhooks الآمن",
        "SC-21" => "<bdi>SC-21</bdi> تفعيل Secret Scanning",
        "SC-22" => "<bdi>SC-22</bdi> تفعيل Push Protection",
        "SC-23" => "<bdi>SC-23</bdi> مهلة تنبيهات Dependabot",
        "SC-24" => "<bdi>SC-24</bdi> حداثة Code Scanning",
        _ => Encode(check)
    };

    private static string ScopeJobStatus(string status) => status switch
    {
        "Queued" => "في الانتظار", "Running" => "جارٍ التقييم", "RetryWaiting" => "بانتظار إعادة المحاولة",
        "Completed" => "مكتمل", "Partial" => "تغطية جزئية", "Cancelled" => "ملغى", _ => "متعذّر"
    };

    private static IResult ScopeError(string back, string message, int status) =>
        Page($"<h1>نطاق التقييم</h1><p role='alert'>{Encode(message)}</p><a href='{back}'>العودة ومراجعة النطاق</a>", status);
}
