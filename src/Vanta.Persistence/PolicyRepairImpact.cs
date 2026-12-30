using System.Text.Json;

namespace Vanta.Persistence;

public sealed record PolicyUseOption(string Operation, string Resource, string Label);

public static partial class PolicyRepairPlanner
{
    // The collector persists the effective value and the authority that can constrain it.
    // An absent parent reading can only yield a conditional plan with a preflight.
    private static Domain? ParentRestriction(ReportItem row, JsonElement policy)
    {
        if (row.PolicyLayers is not { ValueKind: JsonValueKind.Array } layers) return null;
        foreach (var layer in layers.EnumerateArray())
        {
            var source = Text(Field(layer, "source"));
            var values = Field(layer, "fields");
            string? field = (row.Check, source) switch
            {
                ("SC-11", "OrganizationWorkflowPermissions") when Text(Field(policy, "permissions")) == "write"
                    && Text(Field(values, "permissions")) == "read" => "permissions",
                ("SC-12", "OrganizationWorkflowPermissions") when RequiresGrant("allowApproval", "canApproveReviews") => "canApproveReviews",
                ("SC-15", "OrganizationPrivateForkPolicy") when RequiresGrant("allowSecrets", "sendSecrets") => "sendSecrets",
                ("SC-16", "OrganizationPrivateForkPolicy") when RequiresGrant("allowWriteToken", "sendWriteTokens") => "sendWriteTokens",
                ("SC-17", "OrganizationPrivateForkPolicy") when Field(policy, "privateApproval").ValueKind == JsonValueKind.False
                    && Field(values, "requireApproval").ValueKind == JsonValueKind.True => "requireApproval",
                ("SC-13", "OrganizationActionsPermissions") when Text(Field(values, "allowedActions")) is { } upper
                    && (upper == "local_only" && Text(Field(policy, "allowedActions")) != "local_only"
                        || upper == "selected" && Text(Field(policy, "allowedActions")) == "all") => "allowedActions",
                _ => null
            };
            if (field is not null)
                return Block($"يفرض إعداد المؤسسة {field} القيمة {Field(values, field)}. تعديل المستودع وحده لا يحقق السياسة.", "ExternalAuthority");
            if (row.Check == "SC-13" && source == "OrganizationActionsPermissions"
                && Text(Field(values, "allowedActions")) == "selected" && Text(Field(policy, "allowedActions")) == "local_only")
                return Block("لا يغطي قارئ السياسات الحالي تقاطع قائمة المؤسسة المنتقاة مع نمط المصادر المحلية.", "Evidence");
            if (row.Check == "SC-13" && source == "OrganizationSelectedActions" && Text(Field(policy, "allowedActions")) == "selected")
            {
                var selection = Field(values, "selection");
                if (RequiresGrant("githubOwnedAllowed", "gitHubOwned", selection) || RequiresGrant("verifiedAllowed", "verified", selection))
                    return Block("تمنع قائمة المؤسسة فئة مصادر تتطلبها السياسة. يلزم قرار من مالك الطبقة الموروثة.", "ExternalAuthority");
                if (Field(selection, "patterns") is { ValueKind: JsonValueKind.Array } parent
                    && !parent.EnumerateArray().Select(Text).ToHashSet().SetEquals(policy.GetProperty("patternsAllowed").EnumerateArray().Select(Text)))
                    return Block("تختلف أنماط المؤسسة عن القائمة المطلوبة. لا يمكن إثبات تقاطعها من قارئ السياسات الحالي.", "Evidence");
            }

            bool RequiresGrant(string requirement, string setting, JsonElement? owner = null) =>
                Field(policy, requirement).ValueKind == JsonValueKind.True
                && Field(owner ?? values, setting).ValueKind == JsonValueKind.False;
        }
        return null;
    }

    internal static bool ValidUses(IEnumerable<ProtectedPolicyUse> uses, IReadOnlyDictionary<Guid, ReportItem> sources)
        => uses.All(u => u is not null && !string.IsNullOrWhiteSpace(u.Actor) && !u.Actor.Any(char.IsControl)
            && sources.TryGetValue(u.Basis, out var row) && row.EvidenceId is not null && row.Complete
            && row.Status == "Completed" && row.Verdict is "Satisfied" or "Violated"
            && UseOptions(row).Any(o => o.Operation == u.Operation && o.Resource == u.Resource));

    // These are declarations of legitimate work by the Admin, never inferred membership, permission or usage.
    public static IEnumerable<PolicyUseOption> UseOptions(ReportItem r)
    {
        yield return new("ExternalContinuity", "", "استمرار عملية خارجية تتطلب اختبارًا من مالكها");
        switch (r.Check)
        {
            case "SC-01": yield return new("DirectUpdate", "", "تحديث مباشر خاضع لقواعد الفرع"); break;
            case "SC-02" when Number(r.Expected ?? default) is > 0 and <= 10:
                yield return new("BelowThreshold", "", "الدمج بأقل من عدد المراجعات المطلوب للطرف الخاضع للقاعدة"); break;
            case "SC-03": yield return new("ForceUpdate", "", "دفع قسري خاضع لقواعد الفرع"); break;
            case "SC-04": yield return new("DeleteRef", "", "حذف مرجع الفرع الخاضع للقاعدة"); break;
            case "SC-05":
            case "SC-06":
                if (r.Expected is not { } p || !CatalogCheckSettings.IsValid(r.Check, p)) break;
                foreach (var e in p.GetProperty(r.Check == "SC-05" ? "contexts" : "checks").EnumerateArray())
                {
                    var name = r.Check == "SC-05" ? e.GetString()! : e.GetProperty("context").GetString()!;
                    yield return new("PublishCheck", name, $"استمرار إصدار نتيجة «{name}» لهذا الفرع");
                }
                break;
            case "SC-07": yield return new("ReuseStaleReview", "", "استخدام موافقة سابقة بعد تغيير المحتوى"); break;
            case "SC-08": yield return new("LastPusherOnly", "", "الدمج باعتماد صاحب آخر دفع وحده"); break;
            case "SC-09": yield return new("UnsignedCommit", "", "إدخال التزام غير موقّع خاضع للقاعدة"); break;
            case "SC-10":
                if (r.Observed is not { ValueKind: JsonValueKind.Array } groups) break;
                foreach (var group in groups.EnumerateArray())
                    if (Field(group, "bypassActors") is { ValueKind: JsonValueKind.Array } actors)
                        foreach (var actor in actors.EnumerateArray().Where(a => Text(Field(a, "outcome")) == "Violated"))
                        {
                            var subject = ExceptionSubject(group, actor);
                            yield return new("KeepException", subject, $"استمرار الاستثناء {subject} نفسه");
                        }
                break;
            case "SC-11":
                yield return new("DefaultWrite", "", "الكتابة بالرمز الافتراضي الموروث");
                yield return new("JobWrites", "", "استمرار نتيجة وظيفة موثوقة ترث الكتابة ويمكن تفويضها صراحةً"); break;
            case "SC-12": yield return new("BotReview", "", "إنشاء طلب الدمج أو اعتماده بواسطة رمز Actions"); break;
            case "SC-13":
                yield return new("ExactOutsideSource", "", "استعمال إجراء من خارج المؤسسة بهويته الحالية");
                yield return new("UnlistedVerifiedSource", "", "استعمال إجراء خارجي بعينه من ناشر موثّق خارج GitHub والأنماط المذكورة");
                yield return new("PortableOutsideJob", "", "استمرار نتيجة العمل مع إمكان نقل مصدر الإجراء"); break;
            case "SC-14":
                yield return new("MutableRef", "", "استعمال مرجع متحرك لإجراء يخضع لشرط التثبيت");
                yield return new("PortableTaggedJob", "", "استمرار عمل يستخدم وسمًا حاليًا ويمكن تثبيته"); break;
            case "SC-15":
            case "SC-16":
                yield return new("ForkRelease", "", "عمل صادر عن نسخة خاصة ويتطلب سرًا ورمز كتابة معًا"); break;
            case "SC-17":
                yield return new("ExternalUnattended", "", "تشغيل المساهمين الخارجيين دون مشرف"); break;
            case "SC-18":
            case "SC-20":
            case "SC-23":
                if (r.Observed is not { } inventory || Field(Field(inventory, "summary"), "violatingIds") is not { ValueKind: JsonValueKind.Array } ids) break;
                foreach (var v in ids.EnumerateArray().Where(v => Number(v) > 0))
                {
                    var id = v.ToString();
                    if (r.Check == "SC-18")
                    {
                        yield return new("ExactKey", id, $"الكتابة بالمفتاح {id} نفسه");
                        yield return new("Deployment", id, $"استمرار النشر الذي يستخدم المفتاح {id}، مع السماح بنقله لاعتماد بديل");
                    }
                    else if (r.Check == "SC-20") yield return new("OriginalReceiver", id, $"استمرار التسليم إلى هوية مستقبل الخطاف {id} نفسها");
                    else yield return new("KeepPackage", id, $"الاحتفاظ بالاعتمادية المرتبطة بالتنبيه {id} مع السماح بترقيتها");
                }
                break;
            case "SC-19":
                yield return new("PublicRead", "", "استمرار القراءة العامة دون اعتماد");
                yield return new("PrivateAudience", "", "حصر القراءة في الجهات المخوّلة للمستودع الخاص"); break;
            case "SC-21":
            case "SC-22":
                yield return new("SecretProtection", "", "استمرار أهلية حماية الأسرار بعد تغيير الرؤية");
                if (r.Check == "SC-22") yield return new("UnfilteredPush", "", "قبول دفع يتضمن سرًا مشمولًا بالحماية دون استثناء");
                break;
            case "SC-24": yield return new("OriginalPipeline", "", "استمرار إنتاج التحليل من المسار المعتمد نفسه"); break;
        }
    }

    private enum Impact { Independent, Denied, NeedsProof }
    private static Impact EffectOn(PolicyAction action, ProtectedPolicyUse use, ReportItem basis)
    {
        if (action.Scope != "repository" && basis.Scope != "repository" && action.Scope != basis.Scope)
            return Impact.Independent;
        if (use.Operation == "ExternalContinuity") return Impact.NeedsProof;
        foreach (var fact in action.Effects)
            if (ImpactOfFact(action, fact, use) is { } known) return known;
        return action.Origin == use.Basis || MayAffect(action, basis) ? Impact.NeedsProof : Impact.Independent;
    }

    private static Impact? ImpactOfFact(PolicyAction action, PolicyFact f, ProtectedPolicyUse use)
    {
        bool sameResource = action.Origin == use.Basis && f.Subject == use.Resource;
        return use.Operation switch
        {
            "DirectUpdate" or "ForceUpdate" when f.Property == "pull-request" => Impact.Denied,
            "BelowThreshold" when f.Property == "reviews-at-least" => Impact.Denied,
            "ForceUpdate" when f.Property == "block-force" => Impact.Denied,
            "DeleteRef" when f.Property == "block-delete" => Impact.Denied,
            "ReuseStaleReview" when f.Property == "dismiss-stale" => Impact.Denied,
            "LastPusherOnly" when f.Property == "last-push-review" => Impact.Denied,
            "UnsignedCommit" when f.Property == "signed-commits" => Impact.Denied,
            "KeepException" when sameResource && f.Property == "exception-removed" => Impact.Denied,
            "DefaultWrite" when f.Property == "token-default" && f.Value == "read" => Impact.Denied,
            "JobWrites" when f.Property == "token-default" && f.Value == "read" && !action.RequiresPreparation => Impact.Denied,
            "BotReview" when f.Property == "allowApproval" && f.Value == "False" => Impact.Denied,
            "ExactOutsideSource" when f.Property == "action-sources" && f.Value != "all" =>
                f.Value == "local_only" ? Impact.Denied : Impact.NeedsProof,
            "UnlistedVerifiedSource" when f.Property == "action-sources" && f.Value == "local_only"
                || f.Property == "verified-actions" && f.Value == "False" => Impact.Denied,
            "PortableOutsideJob" when f.Property == "action-sources" && f.Value == "local_only" && !action.RequiresPreparation => Impact.Denied,
            "MutableRef" when f.Property == "requireShaPinning" => Impact.Denied,
            "PortableTaggedJob" when f.Property == "requireShaPinning" && !action.RequiresPreparation => Impact.Denied,
            "ForkRelease" when f.Property is "allowSecrets" or "allowWriteToken" && f.Value == "False" => Impact.Denied,
            "ForkRelease" when f.Property == "visibility" && f.Value == "public" => Impact.Denied,
            "ExternalUnattended" when f.Property == "privateApproval" && f.Value == "True"
                || f.Property == "public-approval-at-least" => Impact.Denied,
            "ExactKey" when sameResource && f.Property == "retire-key" => Impact.Denied,
            "Deployment" when sameResource && f.Property == "retire-key" && !action.RequiresPreparation => Impact.Denied,
            "OriginalReceiver" when sameResource && f.Property == "secure-hook" && action.RequiresPreparation => Impact.Denied,
            "KeepPackage" when sameResource && f.Property == "repair-dependency" && action.RequiresPreparation => Impact.Denied,
            "PublicRead" when f.Property == "visibility" && f.Value != "public" => Impact.Denied,
            "PrivateAudience" when f.Property == "visibility" && f.Value != "private" => Impact.Denied,
            "UnfilteredPush" when f.Property == "push-protection" => Impact.Denied,
            "OriginalPipeline" when action.Origin == use.Basis && action.RequiresPreparation => Impact.Denied,
            _ => null
        };
    }

    // Expand only strategies that need an intermediate transition. Verification of its postcondition
    // is a barrier: the next configuration edit is not authorized by merely attempting the preparation.
    private static (PolicyAction Preparation, PolicyAction Finish) Prepare(PolicyAction action)
    {
        var basis = action.Effects[0];
        var ready = basis with { Property = "prepared-" + basis.Property };
        string instruction = action.Check switch
        {
            "SC-11" => "اضبط إذن الكتابة المحدد للوظيفة الموثوقة في مصدرها المراجَع، واختبرها مع الرمز والحدث المقصودين.",
            "SC-13" => "انقل المستهلكين إلى المصادر المعتمدة وشغّل الأعمال المتأثرة.",
            "SC-14" => "ثبّت مراجع الإجراءات الموثوقة في الأعمال وشغّلها قبل فرض قاعدة التثبيت.",
            "SC-18" => $"انقل مستهلكي المفتاح {basis.Subject} إلى اعتماد بديل مفوّض واختبر النشر به.",
            "SC-20" => $"اختبر هوية المستقبِل البديل للخطاف {basis.Subject} ونجاح التسليم الآمن قبل النقل.",
            "SC-23" => $"أثبت باختبارات التوافق إمكان الاستغناء عن الاعتمادية المرتبطة بالتنبيه {basis.Subject}.",
            "SC-24" => $"تحقق من أهلية مسار الرفع البديل وصلاحياته وهوية التحليل {basis.Subject}.",
            _ => throw new InvalidOperationException("Unknown staged strategy")
        };
        string preparationImpact = action.Check switch
        {
            "SC-11" => "تتغير صلاحية الوظيفة المحددة عند التشغيل ضمن الحدث المعتمد.",
            "SC-13" or "SC-14" => "يتغيّر المصدر أو المرجع الذي تستخدمه الوظيفة في اختبار القبول.",
            "SC-18" => "ينتقل المستهلك التجريبي إلى الاعتماد البديل. يلزم ضبط الوصول خلال فترة تداخل الاعتمادين.",
            "SC-20" => "يتلقى المستقبل البديل تسليمًا اختباريًا يتطلب اعتماد الوجهة والبيانات.",
            "SC-23" => "تكشف اختبارات التوافق المستهلكين الذين يعتمدون على الحزمة.",
            _ => "يحتاج مسار الرفع البديل إلى إثبات صلاحياته وتطابق هوية التحليل."
        };
        return (action with { Strategy = "prepare", Instruction = instruction, Effects = [ready], Impacts = [preparationImpact],
                Preconditions = [.. action.Preconditions, "احصل على تفويض مالك المورد لاختبار البديل وحدد المستهلك والنطاق المعنيين."] },
            action with { Requires = [ready] });
    }

    // The evaluator establishes the policy verdict separately. Several other edits (e.g. disabling a
    // webhook) could also satisfy the same policy. Only attest to the observable postcondition.
    public static string VerifyEffect(PolicyGoal goal, ReportItem fresh, DateTime planPublished)
    {
        if (!fresh.Complete || fresh.Status != "Completed" || fresh.Verdict is not ("Satisfied" or "Violated")
            || fresh.Check != goal.Check || fresh.Scope != goal.Scope || fresh.EvidenceId is null
            || fresh.RepositoryId != goal.RepositoryId || fresh.PolicyVersionId != goal.PolicyVersionId
            || fresh.Question != goal.Question || fresh.Evaluator != goal.Evaluator || fresh.EvidenceId == goal.Evidence
            || fresh.CollectionStartedAt is not { } started || started <= planPublished || fresh.Observed is not { } observed)
            return "Unverified";
        if (fresh.Verdict == "Violated" && goal.Check is not ("SC-10" or "SC-18" or "SC-20")) return "Unverified";
        if (goal.Check == "SC-23") return "ExternalProof"; // Alert status cannot identify a change to the package.
        if (goal.Check == "SC-24")
            return Number(Field(observed, "id")) > 0 && Field(observed, "failed").ValueKind == JsonValueKind.False
                && Field(observed, "created") is { ValueKind: JsonValueKind.String } created
                && created.TryGetDateTimeOffset(out var at) && at.UtcDateTime > planPublished ? "Observed" : "Unverified";
        if (goal.Check is "SC-18" or "SC-20")
        {
            if (Field(observed, "items") is not { ValueKind: JsonValueKind.Array } items
                || goal.Required.Length == 0 || items.EnumerateArray().Any(i => Number(Field(i, "id")) is not > 0)) return "Unverified";
            var resources = items.EnumerateArray().ToLookup(i => Number(Field(i, "id")).ToString());
            bool different = false;
            foreach (var fact in goal.Required)
            {
                var matching = resources[fact.Subject].ToArray();
                if (matching.Length > 1) return "Unverified";
                if (goal.Check == "SC-18" && matching.Length != 0)
                {
                    // A deploy key is immutable. A different access mode on the same numeric ID
                    // conflicts with the original inventory; rotation creates a new key.
                    if (Field(matching[0], "readOnly").ValueKind != JsonValueKind.False || fresh.Verdict == "Satisfied")
                        return "Inconsistent";
                    different = true;
                }
                if (goal.Check == "SC-20" && (matching.Length == 0 || Field(matching[0], "active").ValueKind != JsonValueKind.True
                    || Text(Field(matching[0], "scheme")) != "https" || Field(matching[0], "verifiesTls").ValueKind != JsonValueKind.True))
                    different = true;
            }
            return different ? "Different" : "Observed";
        }
        if (goal.Check == "SC-10")
        {
            if (observed.ValueKind != JsonValueKind.Array) return "Unverified";
            foreach (var fact in goal.Required)
            {
                var group = observed.EnumerateArray().Where(g => Text(Field(g, "sourceType")) == "Repository"
                    && Number(Field(g, "rulesetId")).ToString() == fact.Subject.Split('/')[0]).ToArray();
                if (group.Length != 1 || Text(Field(group[0], "listState")) != "Visible"
                    || Field(group[0], "bypassActors") is not { ValueKind: JsonValueKind.Array } actors) return "Unverified";
                if (actors.EnumerateArray().Any(a => ExceptionSubject(group[0], a) == fact.Subject)) return "Different";
            }
        }
        return "Observed";
    }
}
