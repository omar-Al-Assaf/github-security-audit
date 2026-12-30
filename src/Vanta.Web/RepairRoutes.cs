using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Vanta.Persistence;
using Vanta.GitHub;

namespace Vanta.Web;

public static partial class Program
{
    private static void MapRepairRoutes(RouteGroupBuilder tenantRoutes)
    {
        const string planRoute = "/assessments/{baseline:guid}/repair";
        tenantRoutes.MapGet(planRoute, async (Guid organization, Guid baseline, [FromQuery] Guid? objectivesId,
            [FromQuery] Guid? requestKey, HttpContext context, IAntiforgery antiforgery,
            Sc02AccessStore access, Sc02AssessmentResultStore assessments, RepairPlanStore plans, Sc02AssessmentJobStore jobs) =>
        {
            var member = await Membership(context, access, organization);
            if (member is null)
                return Results.NotFound();
            var token = context.RequestAborted;
            if (objectivesId is { } version && requestKey is { } key)
            {
                var request = new RepairPlanRequest(key, baseline, version);
                var replay = await jobs.FindAuthorizedRepairReplayAsync(member.Requester.AccountId, request, token);
                if (ReplayOrDenial(organization, "RepairPlan", member, replay) is { } response)
                    return response;
            }
            if ((await assessments.ReadAsync(baseline, token))?.Result is not { } assessment)
                return Results.NotFound();
            var saved = await plans.ReadListAsync(baseline, token);
            var history = saved.Count == 0 ? "<p>لا توجد خطط محفوظة لهذا التقييم.</p>"
                : "<h2>الخطط السابقة</h2><ul>" + string.Concat(saved.Select(plan =>
                    $"<li><a href='{RepairPlanUrl(organization, plan.Id)}'>أهداف النسخة {plan.ObjectiveRevision}</a>"
                    + $" · <bdi>{Encode(plan.Status)}</bdi></li>")) + "</ul>";
            if (!member.CanRun)
                return Page("<h1>خطط الإصلاح</h1>" + history);
            var versions = await plans.ReadObjectivesAsync(baseline, token);
            var check = assessment.GetProperty("check").GetString();
            var actorMode = RepairBasis.SupportedChecks.Contains(check);
            var available = versions.Where(v => v.Specification.PolicyPlan is { } scope ? scope.Baseline == baseline : actorMode).ToArray();
            var form = antiforgery.GetAndStoreTokens(context);
            var assessmentUrl = $"/organizations/{organization}/assessments/{baseline}";
            var target = assessmentUrl + "/repair";
            if (objectivesId is { } selected && requestKey is { } pending && available.Any(v => v.Id == selected))
                return Page($"<h1>طلب خطة إصلاح</h1>{RepairRequestForm(organization, new(pending, baseline, selected), form)}");
            var choices = string.Concat(available.Select(value =>
                $"<li><a href='{Encode(RepairRequestUrl(organization, new(Guid.NewGuid(), baseline, value.Id)))}'>"
                + $"طلب خطة بأهداف النسخة {value.Revision}</a></li>"));
            var body = $"<h1>أهداف وخطط الإصلاح</h1>{RemediationAdvice(assessment)}"
                + $"<p>{ScopeCheckLabel(assessment.GetProperty("check").GetString()!)} · <bdi>{Encode(assessment.GetProperty("branch").GetString()!)}</bdi></p>"
                + history + $"<ul>{choices}</ul>";
            if (check == "SC-02" && assessment.GetProperty("required").GetInt32() > 10)
                body += "<p>يتجاوز حد الموافقات نموذج التخطيط لطلبات الدمج. راجع الحد مع مسؤول السياسة قبل طلب خطة.</p>";
            if (check == "SC-10" && assessment.GetProperty("verdict").GetString() == "Inconclusive")
                body += "<p>الحكم المرجعي غير محسوم. استكمل دليل الاستثناءات وأعد التقييم قبل طلب خطة مبنية عليه.</p>";
            if (available.Length == 0)
                body += "<p>يحتاج هذا النطاق إلى اعتماد أهداف إصلاح أولًا.</p>";
            if (member.Role == "Admin")
            {
                var previous = versions.FirstOrDefault();
                body += PolicyEditor(target, form, previous?.Revision ?? 0, await plans.ReadPolicySourcesAsync(baseline, token));
                if (actorMode)
                    body += "<h2>تخطيط قواعد الفرع لأطراف محددة</h2>"
                        + ObjectiveEditor(target, form, versions.FirstOrDefault(v => v.Specification.PolicyPlan is null),
                            previous?.Revision ?? 0, assessment);
            }
            return Page(body);
        });

        tenantRoutes.MapPost(planRoute + "/objectives", async (Guid organization, Guid baseline,
            [FromForm] int previousRevision, [FromForm] string? specification, HttpContext context, GitHubDirectory github,
            Sc02AccessStore access, Sc02AssessmentJobStore jobs, RepairPlanStore plans, Sc02AssessmentResultStore assessments) =>
        {
            if (await Membership(context, access, organization) is not { Role: "Admin" })
                return Results.StatusCode(403);
            var token = context.RequestAborted;
            if ((await assessments.ReadAsync(baseline, token))?.Result is not { } result)
                return Results.NotFound();
            var fields = await context.Request.ReadFormAsync(token);
            var policyForm = fields["planMode"] == "policy";
            RepairObjectives? objective = null;
            if (!policyForm)
            {
                objective = specification is not null ? RepairObjectives.Parse(specification)
                    : await ReadObjectiveForm(fields, github,
                        (await plans.ReadObjectivesAsync(baseline, token)).FirstOrDefault(v => v.Specification.PolicyPlan is null), result, token);
                if (objective?.FindConflict() is { } conflict)
                    return Page($"<h1>تعارض في أهداف الإصلاح</h1><p role='alert'>للحساب {Encode(conflict.Allow.Login)}، السماح بعملية «{Encode(OperationLabel(conflict.Allow.Operation))}» يتعارض مع منع «{Encode(OperationLabel(conflict.Deny.Operation))}».</p>", 400);
                if (objective is null) return InvalidObjectives();
            }
            var connection = await jobs.ReadReverificationConnectionAsync(baseline, token);
            if (connection is not { } linked || !await access.IsLinkedAsync(organization, linked.ConnectionId, linked.OwnerId, token))
                return Results.NotFound();
            if (await Membership(context, access, organization) is not { Role: "Admin" } current)
                return Results.StatusCode(403);
            var approved = policyForm
                ? await plans.ApprovePolicyObjectivesAsync(baseline, current.Requester.AccountId, previousRevision,
                    sources => ReadPolicyForm(fields, baseline, sources), token)
                : await plans.ApproveObjectivesAsync(baseline, current.Requester.AccountId, previousRevision, objective!, token);
            if (approved is null) return InvalidObjectives();
            return approved.Value
                ? Results.Redirect($"/organizations/{organization}/assessments/{baseline}/repair")
                : Results.Conflict("تغير إصدار الأهداف. افتح الصفحة لمراجعة آخر نسخة.");

            static IResult InvalidObjectives() =>
                Page("<h1>تعذّر اعتماد الأهداف</h1><p role='alert'>تحقق من أسماء حسابات GitHub والأهداف المتعارضة وحدود التعديل والبحث، ثم عد إلى النموذج.</p>", 400);
        });

        tenantRoutes.MapPost(planRoute, async (Guid organization, Guid baseline, [FromForm] Guid objectivesId, [FromForm] Guid requestKey,
            HttpContext context, IAntiforgery antiforgery, Sc02AccessStore access, Sc02AssessmentJobStore jobs) =>
        {
            var member = await Membership(context, access, organization);
            if (member is null)
                return Results.NotFound();
            if (objectivesId == Guid.Empty || requestKey == Guid.Empty)
                return Results.BadRequest();
            var token = context.RequestAborted;
            var request = new RepairPlanRequest(requestKey, baseline, objectivesId);
            try
            {
                var replay = await jobs.FindAuthorizedRepairReplayAsync(member.Requester.AccountId, request, token);
                if (ReplayOrDenial(organization, "RepairPlan", member, replay) is { } response)
                    return response;
                var connection = await jobs.ReadReverificationConnectionAsync(baseline, token);
                if (connection is not { } linked
                    || !await access.IsLinkedAsync(organization, linked.ConnectionId, linked.OwnerId, token))
                    return Results.NotFound();
                if (await Membership(context, access, organization) is not { CanRun: true } current)
                    return Results.StatusCode(403);
                var result = await jobs.AcceptAuthorizedRepairAsync(current.Requester, request, linked.ConnectionId, linked.OwnerId, token);
                return result is AssessmentAdmission.Accepted accepted
                    ? Results.Redirect(RepairPlanUrl(organization, accepted.JobId))
                    : Results.Conflict("نسخة الأهداف أو نطاقها غير متاح.");
            }
            catch (NpgsqlException exception) when (exception.IsTransient)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return Page("<p>قبول الطلب غير مؤكد. أرسل الطلب نفسه لاسترجاعه.</p>"
                    + RepairRequestForm(organization, request, antiforgery.GetAndStoreTokens(context)));
            }
        });

        tenantRoutes.MapGet("/repair-plans/{job:guid}", async (Guid organization, Guid job,
            HttpContext context, Sc02AccessStore access, RepairPlanStore plans, IAntiforgery csrf, Sc02AssessmentLeaseStore leases) =>
        {
            var member = await Membership(context, access, organization);
            if (member is null)
                return Results.NotFound();
            var token = context.RequestAborted;
            var detail = await plans.ReadAsync(job, token);
            if (detail is null)
                return Results.NotFound();
            var body = $"<h1>خطة الإصلاح</h1><p>حالة المهمة <bdi>{Encode(detail.Status)}</bdi></p>"
                + $"<p><a href='/organizations/{organization}/assessments/{detail.BaselineJobId}'>التقييم المرجعي</a>"
                + $" · نسخة الأهداف <bdi>{detail.ObjectiveVersionId}</bdi></p>";
            if (detail.Result is { } result)
            {
                if (result.TryGetProperty("policyPlan", out var mode) && mode.ValueKind == JsonValueKind.True)
                    return Page(body + RenderPolicyPlan(organization, result, member.CanRun, await plans.ReadPolicyVerificationAsync(job, token)));
                var status = result.GetProperty("status").GetString()!;
                var objectives = await plans.ReadPlanObjectivesAsync(job, token);
                body += $"<p>{RepairStatusLabel(status)} · {RepairReason(result.GetProperty("reason").GetString()!)}</p>"
                    + $"<h2>قبل الخطة</h2>{RenderRepairGoals(result.GetProperty("before"), objectives)}";
                if (status is "Repaired" or "AlreadySatisfied")
                {
                    if (status == "Repaired" && result.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Object)
                        body += $"<p>الكلفة داخل النموذج · {cost.GetProperty("writes").GetInt32()} عمليات حفظ، "
                            + $"{cost.GetProperty("newRulesets").GetInt32()} مجموعات جديدة، {cost.GetProperty("changedRules").GetInt32()} تعديلات على قواعد أو استثناءات.</p>";
                    if (status == "Repaired")
                        body += (result.TryGetProperty("stepEffects", out _)
                            ? "<p>يفضّل البحث أقل عدد مرات حفظ ثم أقل عدد مجموعات جديدة ثم أقل عدد تغييرات. عند التعادل يرجّح الخطة التي تمنع عددًا أقل من العمليات الإضافية للأطراف المحددة. يعرض كل حفظ ما تغيّر بعده في أهدافك.</p>" : "")
                            + RenderComparedAlternative(result) + RenderRepairEdits(result, objectives) + "<p>طبّق الخطوات المفوّضة بالترتيب في GitHub، ثم أعد التحقق من الفرع. إذا تغيرت القواعد راجع الخطة قبل المتابعة.</p>";
                    body += $"<h2>بعد الخطة بحسب النموذج</h2>{RenderRepairGoals(result.GetProperty("after"), objectives)}";
                    if (result.TryGetProperty("sideEffects", out var effects) && effects.GetArrayLength() > 0)
                        body += RenderRepairSideEffects(effects, objectives);
                }
                body += "<details><summary>التعديلات والقرارات المتوقعة ومصادرها</summary>"
                    + $"<pre dir='ltr'>{Encode(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }))}</pre></details>";
                if (member.CanRun && status is "Repaired" or "AlreadySatisfied")
                    body += ReverificationLink(organization, detail.BaselineJobId, null, job);
            }
            else if (detail.Reason is { } reason)
                body += $"<p>سبب حالة المهمة <bdi>{Encode(reason)}</bdi></p>";
            body += await JobCancellationFormAsync(organization, job, detail.Status, member, context, csrf, leases);
            body += await JobRetryControlsAsync(organization, job, detail.Status, member, context, csrf, leases);
            return Page(body);
        });
    }

    private static string RepairReason(string reason) => reason switch
    {
        "ConfiguredDeletionRuleRequiredOnDefaultBranch" => "يمنع GitHub حذف الفرع الافتراضي أصلًا. يطلب SC-04 أيضًا قاعدة حماية صريحة، ولهذا تتضمن الخطة إضافتها. بعد التطبيق أعد الفحص للتأكد من وجود القاعدة.",
        "CannotDeleteDefaultBranch" => "يمنع GitHub حذف مرجع الفرع الافتراضي. لا تستطيع تعديلات قواعد الفرع تحقيق هدف السماح بحذفه.",
        "DefaultBranchStatusUnverified" => "تعذر إثبات ما إذا كان المرجع افتراضيًا طوال جمع الأدلة.",
        "AssessmentDeletionEvidenceIncomplete" => "تحتاج الخطة إلى قراءة مكتملة لقيد حذف الفرع الذي بُني عليه التقييم.",
        "ClassicProtectionOutsideRepairModel" => "للّفرع حماية تقليدية لا يحاكي المحرك أثرها على كل حساب. راجعها يدويًا.",
        "RuleOutsideRepairModel" or "PullRequestRequirementOutsideRepairModel" => "تتضمن الطبقات النافذة شرطًا لا يحاكي المحرك أثره على العمليات المطلوبة. راجع دليل القاعدة.",
        "BypassActorEligibilityOutsideRepairModel" => "تتضمن القاعدة نوع طرف أو وضع استثناء لا يدعمه تحليل الحسابات.",
        "SearchBudgetExpired" => "توقف البحث عند حد الوقت أو عدد المرشحين قبل إكمال المقارنة.",
        "ConflictingGoals" => "تتطلب الأهداف قرارات متعارضة للطرف نفسه.",
        "ProtectedDecisionsWouldChange" => "استُبعدت تغييرات تمس القرارات المحمية، ولم تظهر خطة مقبولة ضمن الحدود.",
        "NoAuthorizedWrite" => "لا تتضمن التفويضات الحالية عملية حفظ قابلة للتطبيق على الفرع.",
        "WriteRoleOutsideEditDomain" => "يتطلب الهدف السماح لطرف لا يملك صلاحية الكتابة؛ تعديل قواعد الفرع لا يمنحه تلك الصلاحية.",
        "NoPlanInSupportedEditDomain" => "لم تحقق التعديلات المفوّضة الأهداف ضمن حد عمليات الحفظ.",
        "ActorEligibilityUnverified" => "تعذّر إثبات صلاحية حساب معني في المستودع.",
        "AssessmentBypassEvidenceIncomplete" => "استكمل دليل استثناءات التقييم المرجعي وأعد التقييم.",
        "AssessmentEvidenceChanged" => "تغيّرت الحماية عن دليل التقييم المرجعي. أعد التقييم قبل التخطيط.",
        "ApprovalPolicyOutsideRepairModel" => "يتجاوز عدد الموافقات في سياسة الفرع المجال الذي يمثله نموذج طلبات الدمج.",
        "GoalsAlreadySatisfied" => "تطابق القرارات الحالية أهداف الحسابات المحددة.",
        "GoalsMetWithinApprovedEditDomain" => "تتوقع الخطة تحقيق الأهداف بعد تطبيق التعديلات المفوّضة. يؤكد التقييم الجديد الأثر الفعلي.",
        _ => ReadingLimitLabel(reason)
    };

    private static string RepairStatusLabel(string status) => status switch
    {
        "Repaired" => "خطة مقترحة", "AlreadySatisfied" => "الأهداف مستوفاة", "Incomplete" => "الأدلة غير كافية",
        "Unsupported" => "الحالة غير مدعومة", "BudgetExpired" => "انتهت ميزانية البحث",
        "Contradictory" => "الأهداف متعارضة", _ => "لم توجد خطة ضمن المجال المدعوم"
    };

    private static string OperationLabel(string operation) => RepairOperations.FirstOrDefault(item => item.Code == operation).Label ?? operation;

    private static string RenderRepairGoals(JsonElement goals, RepairObjectives? objectives = null)
    {
        var rows = string.Concat(goals.EnumerateArray().Select(goal =>
        {
            var required = goal.GetProperty("requiredAllowed").GetBoolean() ? "سماح" : "منع";
            var decision = goal.GetProperty("allowed").ValueKind switch
            {
                JsonValueKind.True => "مسموح", JsonValueKind.False => "ممنوع", _ => "غير محسوم"
            };
            var sources = goal.TryGetProperty("sources", out var sourceList)
                ? string.Join("، ", sourceList.EnumerateArray().Select(RenderRepairSource)) : "";
            var userId = goal.GetProperty("userId").GetInt64();
            var login = objectives?.Goals.FirstOrDefault(g => g.UserId == userId)?.Login;
            return $"<tr><td data-label='طرف GitHub'><bdi>{Encode(login ?? userId.ToString())}</bdi></td>"
                + $"<td data-label='العملية'>{Encode(OperationLabel(goal.GetProperty("operation").GetString()!))}</td>"
                + $"<td data-label='المطلوب'>{required}</td><td data-label='القرار'>{decision}</td>"
                + $"<td data-label='مصدر القرار'>{sources}</td></tr>";
        }));
        return rows.Length == 0 ? "" : "<table aria-label='قرارات الخطة'><thead><tr><th>طرف GitHub</th><th>العملية</th><th>المطلوب</th><th>القرار</th><th>مصدر القرار</th></tr>"
            + $"</thead><tbody>{rows}</tbody></table>";
    }

    private static string RenderRepairSource(JsonElement source)
    {
        var reason = source.GetProperty("reason").GetString() switch
        {
            "ActorCannotWrite" => "الطرف لا يملك صلاحية الكتابة",
            "PullRequestRequired" => "اشتراط Pull Request",
            "ForcePushBlocked" => "منع Force Push",
            "CannotDeleteDefaultBranch" => "قيد GitHub على الفرع الافتراضي",
            "DefaultBranchStatusUnverified" => "حالة الفرع الافتراضي غير مؤكدة",
            "DeletionBlocked" => "قيد منع حذف الفرع",
            "ApprovalRequired" => "اشتراط موافقة",
            "PullRequestOnlyBypass" => "استثناء فريق عبر طلب الدمج فقط",
            "AlwaysBypass" => "استثناء دائم",
            var value => Encode(value ?? "")
        };
        if (source.GetProperty("rulesetId") is { ValueKind: JsonValueKind.Number } id)
            reason += $" · المجموعة <bdi>{id.GetInt64()}</bdi>";
        if (source.TryGetProperty("teamIds", out var teams))
            reason += $" · الفرق <bdi>{string.Join(", ", teams.EnumerateArray().Select(team => team.GetInt64()))}</bdi>";
        return reason;
    }

    private static string RenderRepairSideEffects(JsonElement effects, RepairObjectives? objectives)
    {
        var items = effects.EnumerateArray().Select(effect =>
        {
            var user = effect.GetProperty("userId").GetInt64();
            var login = objectives?.Goals.FirstOrDefault(g => g.UserId == user)?.Login;
            var operation = Encode(OperationLabel(effect.GetProperty("operation").GetString()!));
            var outcome = effect.GetProperty("afterAllowed").GetBoolean() ? "أصبحت مسموحة" : "أصبحت ممنوعة";
            return $"<li>الطرف <bdi>{Encode(login ?? user.ToString())}</bdi> · {operation} · {outcome}</li>";
        });
        return $"<h2>آثار على العمليات خارج الأهداف</h2><ul>{string.Concat(items)}</ul>";
    }

    private static string RenderComparedAlternative(JsonElement plan)
    {
        if (!plan.TryGetProperty("comparedAlternative", out var other)) return "";
        var cost = other.GetProperty("cost");
        var groups = other.GetProperty("rulesets").EnumerateArray()
            .Select(id => id.ValueKind == JsonValueKind.Null ? "مجموعة جديدة" : id.GetInt64().ToString());
        int selectedDenials = plan.GetProperty("sideEffects").EnumerateArray().Count(change => !change.GetProperty("afterAllowed").GetBoolean());
        return $"<p>تَحقّق البحث أيضًا من خطة للمجموعات <bdi>{string.Join("، ", groups)}</bdi>. "
            + $"احتاجت إلى {cost.GetProperty("writes").GetInt32()} عمليات حفظ و{cost.GetProperty("newRulesets").GetInt32()} مجموعات جديدة "
            + $"و{cost.GetProperty("changedRules").GetInt32()} تغييرات. كان عدد العمليات الإضافية الممنوعة {other.GetProperty("additionalDenials").GetInt32()} "
            + $"مقابل {selectedDenials} في الخطة المختارة.</p>";
    }

    private static string RenderOrderingReason(JsonElement plan, int step, RepairObjectives? objectives)
    {
        if (!plan.TryGetProperty("orderConstraints", out var order)
            || !order.TryGetProperty(step.ToString(System.Globalization.CultureInfo.InvariantCulture), out var broken)) return "";
        string? reason = broken.GetProperty("rule").GetString() switch
        {
            "SC-01" => "يزيل اشتراط طلب الدمج مؤقتًا",
            "SC-02" => $"يخفض الحماية مؤقتًا عن {broken.GetProperty("minimumReviews").GetInt32()} موافقات مؤهلة",
            "SC-03" => "يفتح الدفع القسري مؤقتًا",
            "ActorOperation" => ActorEffect(),
            _ => null
        };
        return reason is null ? "" : $"<p>تقديم الخطوة {step + 1} على الخطوة {step} {reason}.</p>";

        string ActorEffect()
        {
            long id = broken.GetProperty("userId").GetInt64();
            var login = objectives?.Goals.FirstOrDefault(goal => goal.UserId == id)?.Login ?? id.ToString();
            string verb = broken.GetProperty("requiredAllowed").GetBoolean() ? "يمنع" : "يسمح بعملية";
            var operation = OperationLabel(broken.GetProperty("operation").GetString()!);
            return $"{verb} {Encode(operation)} مؤقتًا للحساب <bdi>{Encode(login)}</bdi>";
        }
    }

    private static string RenderRepairEdits(JsonElement plan, RepairObjectives? objectives = null)
    {
        var effects = plan.TryGetProperty("stepEffects", out var saved) ? saved : default;
        var steps = plan.GetProperty("edits").EnumerateArray().Select((edit, index) =>
        {
            var group = edit.GetProperty("rulesetId") is { ValueKind: JsonValueKind.Number } id
                ? $"مجموعة القواعد <bdi>{id.GetInt64()}</bdi>" : "مجموعة قواعد جديدة";
            var changes = new List<string>();
            if (edit.GetProperty("addPullRequestWithOneApproval").GetBoolean())
                changes.Add("إضافة شرط Pull Request بموافقة واحدة");
            if (edit.TryGetProperty("setPullRequestApprovals", out var count))
                changes.Add(count.GetInt32() == 0 ? "ضبط شرط Pull Request دون اشتراط موافقة"
                    : $"ضبط حد الموافقات المؤهلة على {count.GetInt32()}");
            if (edit.TryGetProperty("removePullRequest", out var removePr) && removePr.GetBoolean())
                changes.Add("حذف قاعدة اشتراط Pull Request");
            if (edit.TryGetProperty("addDeletionBlock", out var deletion) && deletion.GetBoolean())
                changes.Add("إضافة قيد منع حذف الفرع");
            if (edit.GetProperty("addForcePushBlock").GetBoolean())
                changes.Add("منع Force Push");
            if (edit.TryGetProperty("removeForcePushBlock", out var removeForce) && removeForce.GetBoolean())
                changes.Add("حذف قاعدة منع Force Push");
            if (edit.TryGetProperty("removeAlwaysBypassTeamIds", out var teams))
                changes.Add($"حذف الاستثناء الدائم للفرق <bdi>{string.Join(", ", teams.EnumerateArray().Select(team => team.GetInt64()))}</bdi>");
            var impact = effects.ValueKind == JsonValueKind.Array && effects.GetArrayLength() > index
                && effects[index].GetArrayLength() > 0 ? RenderRepairGoals(effects[index], objectives) : "";
            return $"<li>{group} · <bdi>{Encode(edit.GetProperty("branch").GetString()!)}</bdi> · {string.Join("، ", changes)}{impact}{RenderOrderingReason(plan, index + 1, objectives)}</li>";
        });
        return $"<h2>التعديلات المقترحة بالترتيب</h2><ol>{string.Concat(steps)}</ol>";
    }

    private static string RepairPlanUrl(Guid organization, Guid job) => $"/organizations/{organization}/repair-plans/{job}";

    private static string RepairRequestUrl(Guid organization, RepairPlanRequest request) =>
        $"/organizations/{organization}/assessments/{request.BaselineJobId}/repair?objectivesId={request.ObjectivesVersionId}&requestKey={request.RequestKey}";

    private static string RepairRequestForm(Guid organization, RepairPlanRequest request, AntiforgeryTokenSet token) =>
        $"<form method='post' action='{Encode(RepairRequestUrl(organization, request))}'>"
        + Token(token) + HiddenGuid("objectivesId", request.ObjectivesVersionId) + HiddenGuid("requestKey", request.RequestKey)
        + "<button>طلب الخطة</button></form>";
}
