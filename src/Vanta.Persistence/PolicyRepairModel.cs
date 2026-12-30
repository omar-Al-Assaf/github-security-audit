using System.Text.Json;

namespace Vanta.Persistence;

// The Admin approves an evidence-bound edit domain. These grants authorize a forecast only.
public sealed record PolicyRepairChoice(Guid JobId, bool Primary, bool Alternative, bool KeepCurrentOperation);
public sealed record ProtectedPolicyUse(Guid Basis, string Actor, string Operation, string Resource);
public sealed record PolicyRepairScope(Guid Baseline, PolicyRepairChoice[] Choices, ReportItem[] Sources, ProtectedPolicyUse[]? Uses = null);
public sealed record RepairStrategy(string Primary, string Operation, string? Alternative = null);
public sealed record PolicyFact(string Scope, string Property, string Subject, string Value)
{
    public string Verification => Property switch
    {
        "repair-dependency" => "SourceReviewAndAlert",
        "produce-analysis" => "SuccessfulProviderAnalysis",
        _ when Property.StartsWith("prepared-", StringComparison.Ordinal) => "OperatorTest",
        _ => "EffectiveConfiguration"
    };
}
public sealed record PolicyGoal(Guid Origin, string Check, string Scope, Guid? Evidence, DateTime? ObservedAt,
    long RepositoryId, Guid PolicyVersionId, string? Question, string? Evaluator, PolicyFact[] Required);
public sealed record PolicyAction(Guid Origin, string Check, string Scope, string Strategy, string Instruction,
    PolicyFact[] Effects, string[] Preconditions, string[] Impacts, bool RequiresPreparation = false,
    PolicyFact[]? Requires = null);
public sealed record AffectedAssessment(Guid Origin, string Check, string? Scope, string? Verdict, Guid? Evidence);
public sealed record PolicyStep(PolicyAction Action, Guid[] Addresses, int[] After, string[] VerifyBefore, string[] VerifyAfter,
    AffectedAssessment[] Affected);
public sealed record PolicyIssue(Guid Origin, string Kind, string Detail);
public sealed record PolicyPlanResult(string Status, string Reason, bool PolicyPlan, PolicyGoal[] Goals, PolicyStep[] Steps,
    PolicyIssue[] Issues, int Candidates);

// Facts denote effective configuration predicates within ONE repository/policy/run.
// External outcomes (an alert closing or a scan succeeding) are verification obligations, never written facts.
public static partial class PolicyRepairPlanner
{
    public static RepairStrategy? Strategy(string check) => check switch
    {
        "SC-01" => new("اشتراط طلب دمج", "التحديث المباشر الخاضع للقاعدة"),
        "SC-02" => new("اشتراط الحد المعتمد من المراجعات", "الدمج بأقل من الحد المعتمد"),
        "SC-03" => new("منع الدفع القسري", "الدفع القسري الخاضع للقاعدة"),
        "SC-04" => new("منع حذف الفرع", "حذف الفرع الخاضع للقاعدة"),
        "SC-05" => new("اشتراط الفحوص المفقودة", "الدمج دون الفحص المطلوب"),
        "SC-06" => new("تقييد ناشر فحص الحالة", "قبول نتيجة الفحص من ناشر غير معتمد"),
        "SC-07" => new("إسقاط الموافقات القديمة", "استخدام الموافقة السابقة بعد تغير المحتوى"),
        "SC-08" => new("مراجعة آخر دفع", "الاعتماد على موافقة صاحب آخر دفع وحده"),
        "SC-09" => new("اشتراط التوقيع", "قبول التزام غير موقّع خاضع للقاعدة"),
        "SC-10" => new("إزالة الاستثناء المخالف المحدد", "الاحتفاظ بالاستثناء المخالف نفسه"),
        "SC-11" => new("ضبط صلاحيات الرمز الافتراضية", "الحفاظ على إعداد الرمز الافتراضي الحالي",
            "تحديد أقل صلاحية لازمة للوظيفة الموثوقة واختبارها قبل تقييد الافتراضي"),
        "SC-12" => new("ضبط إنشاء طلبات الدمج واعتمادها بواسطة Actions", "الحفاظ على إعداد طلبات الدمج الآلية الحالي"),
        "SC-13" => new("ضبط مصادر Actions وفق السياسة", "الحفاظ على مجموعة المصادر الفعلية الحالية",
            "نقل الأعمال المتأثرة إلى مصادر معتمدة واختبارها قبل التقييد"),
        "SC-14" => new("اشتراط التثبيت بمعرّف الالتزام الكامل", "استخدام مرجع متحرك لإجراء يخضع لشرط التثبيت",
            "تثبيت مراجع الأعمال على التزامات موثوقة والتحقق منها قبل فرض القاعدة"),
        "SC-15" => new("ضبط إرسال الأسرار إلى أعمال الفروع المنسوخة", "الحفاظ على إعداد إرسال الأسرار الحالي"),
        "SC-16" => new("ضبط رمز الكتابة لأعمال الفروع المنسوخة", "الحفاظ على إعداد كتابة الرمز الحالي"),
        "SC-17" => new("ضبط اعتماد تشغيل أعمال المساهمين", "الحفاظ على مستوى الموافقة الحالي"),
        "SC-18" => new("إزالة المفتاح المخالف بعد إثبات توقف مستهلكيه", "الاحتفاظ بالكتابة باستخدام المفتاح المخالف نفسه",
            "ترحيل المستهلكين إلى اعتماد مفوّض واختباره قبل إزالة المفتاح"),
        "SC-19" => new("تغيير مستوى رؤية المستودع", "الحفاظ على مستوى الرؤية الحالي"),
        "SC-20" => new("تأمين النقل إلى المستقبِل نفسه", "استمرار النقل غير الآمن إلى المستقبِل",
            "نقل التسليم إلى مستقبِل بديل مفوّض بعد اختبار هويته"),
        "SC-21" => new("تفعيل فحص الأسرار", "بقاء فحص الأسرار معطّلًا"),
        "SC-22" => new("تفعيل حماية الدفع", "السماح بالدفع بالأسرار التي ستمنعها الحماية"),
        "SC-23" => new("ترقية الاعتمادية المتأثرة", "الإبقاء على النسخة المتأثرة في المسار المعني",
            "إزالة الاعتمادية المتأثرة بعد إثبات إمكان الاستغناء عنها"),
        "SC-24" => new("إصلاح مسار التحليل وتشغيله", "عدم إصدار تحليل جديد مطابق",
            "استخدام مسار رفع مستقل مفوّض لنفس الأداة والفئة والفرع"),
        _ => null
    };

    internal sealed record Domain(PolicyFact[] Goals, PolicyAction[] Actions, string? Block = null, string BlockKind = "Domain");
    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement v) => v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Boolean(JsonElement v) => v.ValueKind is JsonValueKind.True or JsonValueKind.False;
    private static long? Number(JsonElement v) => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
    private static Domain Block(string reason, string kind = "Domain") => new([], [], reason, kind);
    private const string Enabled = "enabled";
    internal static PolicyFact Fact(ReportItem r, string property, string value = Enabled, string subject = "") =>
        new(r.Scope!, property, subject, value);

    private static string ExceptionSubject(JsonElement group, JsonElement actor)
    {
        var type = Text(Field(actor, "actorType"));
        var id = type is "OrganizationAdmin" or "DeployKey" or "EnterpriseOwner" ? null : Number(Field(actor, "actorId"));
        return $"{Field(group, "rulesetId")}/{type}/{id}";
    }

    private static Domain Ground(ReportItem r, RepairStrategy strategy)
    {
        if (r.Expected is not { } p || r.Observed is not { } o || r.EvidenceId is null || r.CollectedAt is null
            || !r.Complete || r.Status != "Completed" || r.Verdict != "Violated" || string.IsNullOrWhiteSpace(r.Question)
            || string.IsNullOrWhiteSpace(r.Evaluator) || string.IsNullOrEmpty(r.Scope)
            || (CatalogCheckSettings.IsRepositoryCheck(r.Check) ? r.Scope != "repository" : !r.Scope.StartsWith("refs/heads/", StringComparison.Ordinal)))
            return Block("يلزم حكم مخالفة ودليل مكتمل بالسياسة والهدف المحددين.", "Evidence");
        if (r.Check is not ("SC-01" or "SC-02" or "SC-03" or "SC-10") && !CatalogCheckSettings.IsValid(r.Check, p))
            return Block("تعذرت قراءة السياسة المحفوظة.");
        if (ParentRestriction(r, p) is { } inherited) return inherited;
        var actions = new List<PolicyAction>();
        var goals = new List<PolicyFact>();

        void Add(PolicyFact goal, string instruction, string prerequisite, string impact,
            PolicyFact[]? also = null, bool alternate = false, bool prepare = false)
        {
            if (!goals.Contains(goal)) goals.Add(goal);
            actions.Add(new(r.JobId, r.Check, r.Scope, alternate ? "alternative" : "primary", instruction,
                [goal, .. also ?? []], [prerequisite], [impact], prepare));
        }
        const string layer = "أثبت وجود تعديل مفوّض محصور في هذا المستودع والفرع، بدون توسيع استثناء أو تغيير طبقة موروثة. توقف عند غياب هذا الإثبات.";
        const string workflow = "أثبت أن سياسة المؤسسة أو المؤسسة الأم تسمح بالقيمة، واختبر الأعمال المتأثرة قبل تغيير الإعداد الفعلي.";
        var pr = Fact(r, "pull-request");
        switch (r.Check)
        {
            case "SC-01" or "SC-03" when p.ValueKind == JsonValueKind.True && o.ValueKind == JsonValueKind.False:
            case "SC-04" or "SC-07" or "SC-08" or "SC-09" when o.ValueKind == JsonValueKind.False:
                var property = r.Check switch
                {
                    "SC-01" => "pull-request",
                    "SC-03" => "block-force",
                    "SC-04" => "block-delete",
                    "SC-07" => "dismiss-stale",
                    "SC-08" => "last-push-review",
                    _ => "signed-commits"
                };
                Add(Fact(r, property), strategy.Primary, layer, strategy.Operation,
                    r.Check is "SC-07" or "SC-08" ? [pr] : []);
                break;
            case "SC-02" when Number(p) is >= 1 and <= 10 && Number(o) >= 0 && Number(o) < Number(p):
                Add(Fact(r, "reviews-at-least", p.ToString()), $"اشترط {p} مراجعات مؤهلة دون خفض أي حد أقوى.", layer,
                    "تحتاج طلبات الدمج إلى مراجعين مؤهلين.", [pr]);
                break;
            case "SC-05" or "SC-06":
                var statusSources = StatusCheckEvidence.Read(o);
                if (statusSources is null) return Block("تعذّرت قراءة دليل فحوص الحالة وناشريها.", "Evidence");
                foreach (var e in p.GetProperty(r.Check == "SC-05" ? "contexts" : "checks").EnumerateArray())
                {
                    bool pinned = r.Check == "SC-06";
                    string context = pinned ? e.GetProperty("context").GetString()! : e.GetString()!;
                    statusSources.TryGetValue(context, out var ids);
                    var required = Fact(r, "required-status", subject: context);
                    if (!pinned && ids is null)
                        Add(required, $"اشترط نتيجة «{context}» مع الاحتفاظ ببقية الفحوص.", layer,
                            $"توقّف الدمج في غياب نتيجة «{context}».");
                    if (!pinned) continue;
                    long publisher = e.GetProperty("appId").GetInt64();
                    if (ids?.Contains(null) == true)
                        return Block($"هوية ناشر «{context}» غير مثبتة.");
                    var publishers = ids?.Where(id => id > 0).ToArray() ?? [];
                    if (publishers.Length > 1) return Block($"تعارض ناشرو «{context}» في الطبقات المقروءة.", "Evidence");
                    if (publishers.Length == 1 && publishers[0] == publisher) continue;
                    Add(Fact(r, "status-publisher", publisher.ToString(), context),
                        $"اشترط نتيجة «{context}» من التطبيق {publisher} على الفرع المحدد.", layer,
                        $"تحقّق من وصول نتيجة التطبيق {publisher} قبل إقصاء الناشرين الآخرين.", [required]);
                }
                break;
            case "SC-10" when p.ValueKind == JsonValueKind.Array && o.ValueKind == JsonValueKind.Array:
                foreach (var group in o.EnumerateArray())
                {
                    if (Text(Field(group, "listState")) != "Visible" || Number(Field(group, "rulesetId")) is not > 0
                        || Field(group, "bypassActors") is not { ValueKind: JsonValueKind.Array } actors)
                        return Block("هوية مجموعة القواعد أو قائمة الاستثناءات غير مكتملة.");
                    foreach (var actor in actors.EnumerateArray().Where(a => Text(Field(a, "outcome")) == "Violated"))
                    {
                        if (Text(Field(group, "sourceType")) != "Repository")
                            return Block($"تعديل استثناء المجموعة {Field(group, "rulesetId")} يتطلب سلطة مالك الطبقة. تفويض هذه الخطة محصور في المستودع.", "ExternalAuthority");
                        string? type = Text(Field(actor, "actorType"));
                        if (type is null || Number(Field(actor, "actorId")) is null && type is not ("OrganizationAdmin" or "DeployKey" or "EnterpriseOwner"))
                            return Block("هوية الطرف المستثنى غير مكتملة.");
                        string subject = ExceptionSubject(group, actor);
                        Add(Fact(r, "exception-removed", subject: subject), $"أزل الاستثناء {subject} من مجموعته المالكة.", layer,
                            $"يخضع الطرف {subject} بعد الإزالة لكل القيود النافذة في المجموعة. افحص عملياته المشروعة.");
                    }
                }
                break;
            case "SC-11" when Text(Field(o, "permissions")) is "read" or "write":
                var perms = p.GetProperty("permissions").GetString()!;
                Add(Fact(r, "token-default", perms), $"{strategy.Primary} إلى {perms}.", workflow,
                    "يتغيّر الافتراضي للأعمال التي ترث الإعداد. راجع الصلاحيات المعلنة لكل عمل.");
                if (perms == "read")
                    Add(Fact(r, "token-default", perms), "اضبط الافتراضي للقراءة بعد نجاح الوظائف التي فُوّضت بالكتابة صراحةً.",
                        "يتطلب تعديل ملفات سير العمل موافقة مالك الشيفرة وفحص مصدر التنفيذ والحدث وأقل إذن لازم.",
                        "تبقى الكتابة محصورة في الوظائف المفوّضة التي اختُبرت.", alternate: true, prepare: true);
                break;
            case "SC-12" or "SC-14" or "SC-15" or "SC-16" when Boolean(o):
            case "SC-17" when Boolean(o) && Boolean(Field(p, "privateApproval")):
                var field = r.Check switch
                {
                    "SC-12" => "allowApproval",
                    "SC-14" => "requireShaPinning",
                    "SC-15" => "allowSecrets",
                    "SC-16" => "allowWriteToken",
                    _ => "privateApproval"
                };
                var desired = p.GetProperty(field).GetBoolean();
                Add(Fact(r, field, desired.ToString()), $"{strategy.Primary} · {(desired ? "تفعيل" : "تعطيل")}.", workflow,
                    strategy.Operation + "؛ افحص أثر التغيير على المستهلكين الفعليين.");
                if (r.Check == "SC-14")
                    Add(Fact(r, field, desired.ToString()), strategy.Primary, workflow, "ستحتاج الإجراءات المشمولة إلى مراجع مثبتة.",
                        alternate: true, prepare: true);
                break;
            case "SC-17" when Text(Field(o, "approvalPolicy")) is not null && Text(Field(p, "publicApproval")) is { } level:
                Add(Fact(r, "public-approval-at-least", level), $"اشترط مستوى اعتماد المساهمين {level}.", workflow,
                    "قد تنتظر أعمال المساهمين اعتماد مشرف.");
                break;
            case "SC-13" when Text(Field(o, "allowedActions")) is "all" or "local_only" or "selected"
                || Boolean(Field(o, "gitHubOwned")) && Boolean(Field(o, "verified")) && Field(o, "patterns").ValueKind == JsonValueKind.Array:
                var mode = p.GetProperty("allowedActions").GetString()!;
                string selection = mode == "selected"
                    ? $"GitHub={p.GetProperty("githubOwnedAllowed").GetBoolean()}, Verified={p.GetProperty("verifiedAllowed").GetBoolean()}, [{string.Join(", ", p.GetProperty("patternsAllowed").EnumerateArray().Select(v => v.GetString()))}]"
                    : mode;
                PolicyFact[] filters = mode != "selected" ? [] : [
                    Fact(r,"github-owned-actions",p.GetProperty("githubOwnedAllowed").GetBoolean().ToString()),
                    Fact(r,"verified-actions",p.GetProperty("verifiedAllowed").GetBoolean().ToString()),
                    Fact(r,"action-patterns",JsonSerializer.Serialize(p.GetProperty("patternsAllowed").EnumerateArray().Select(Text).Order(StringComparer.Ordinal)))];
                goals.AddRange(filters);
                Add(Fact(r, "action-sources", mode), $"اضبط المصادر المسموحة · {selection}.", workflow,
                    "قد يتوقف فحص مطلوب أو رفع نتيجة التحليل إذا كان مصدر العمل محظورًا.", filters);
                if (mode != "all")
                    Add(Fact(r, "action-sources", mode), $"اضبط المصادر المسموحة · {selection}.", workflow,
                        "ينتقل المستهلك إلى مصدر مفوّض تم اختباره.", filters, alternate: true, prepare: true);
                break;
            case var check when CatalogCheckSettings.IsActionsCheck(check) && Field(o, "enabled").ValueKind == JsonValueKind.False:
                return Block("Actions معطّل. يلزم تفويض مستقل لتفعيل تنفيذ الأعمال ثم جمع الإعدادات الفعلية مجددًا.", "ExternalAuthority");
            case "SC-18" or "SC-20" or "SC-23":
                return Inventory(r, p, o);
            case "SC-19" when Text(o) is "public" or "private" or "internal":
                var visibility = p.GetProperty("visibility").GetString()!;
                Add(Fact(r, "visibility", visibility), $"غيّر رؤية المستودع من {o} إلى {visibility}.",
                    "استصدر موافقة مالك المستودع على الجمهور الجديد وافحص الفروع المنسوخة والترخيص قبل النقل.",
                    "يتغير جمهور الوصول، وقد تتغير أهلية ميزات الحماية والفحص وسياسة الفروع المنسوخة.");
                break;
            case "SC-21" or "SC-22" when Text(o) == "disabled":
                Add(Fact(r, r.Check == "SC-21" ? "secret-scanning" : "push-protection"), strategy.Primary,
                    "أثبت أهلية المستودع والترخيص وسلطة مسؤول الأمان على الإعداد.",
                    r.Check == "SC-21" ? "تحتاج التنبيهات الجديدة إلى مستجيبين مفوّضين." : "قد تُحظر عمليات الدفع التي تكشف سرًا مدعومًا.");
                break;
            case "SC-24" when Number(Field(o, "matchingAnalyses")) == 0 || Boolean(Field(o, "failed")):
                var tool = Text(Field(p, "toolGuid")) ?? p.GetProperty("toolName").GetString()!;
                var category = p.GetProperty("category").GetString();
                var days = p.GetProperty("maxAgeDays").GetInt32();
                var upload = Fact(r, "produce-analysis", subject: $"{tool} · {category}");
                var proof = $"أثبت نجاح أحدث تحليل للأداة {tool} والفئة {category} على {r.Scope} ضمن {days} يومًا.";
                Add(upload, $"{strategy.Primary} للأداة {tool} والفئة {category}.", "تأكد من أهلية الفحص واعتماد مسار التحليل وصلاحية رفع نتيجته.", proof);
                Add(upload, $"ارفع التحليل من المسار البديل · {tool} / {category}.", "أثبت سلطة مسار الرفع البديل وتطابق هوية الأداة والفئة والمرجع.", proof, alternate: true, prepare: true);
                break;
        }
        return goals.Count == 0 ? Block("لا تكفي هذه المشاهدة لإسناد تعديل محدد آمن في المجال المدعوم.") : new([.. goals], [.. actions]);
    }

    private static Domain Inventory(ReportItem r, JsonElement policy, JsonElement observed)
    {
        var summary = Field(observed, "summary");
        if (Field(summary, "violatingIds") is not { ValueKind: JsonValueKind.Array } ids || ids.GetArrayLength() == 0
            || Field(observed, "items") is not { ValueKind: JsonValueKind.Array } items)
            return Block("يلزم جرد أدلة مكتمل يربط كل عنصر مخالف بهويته وخصائصه.", "Evidence");
        var goals = new List<PolicyFact>();
        var actions = new List<PolicyAction>();
        var resources = items.EnumerateArray().ToLookup(i => Number(Field(i, r.Check == "SC-23" ? "number" : "id")));
        var seen = new HashSet<long>();
        foreach (var value in ids.EnumerateArray())
        {
            var number = Number(value);
            if (number is not > 0 || !seen.Add(number.Value)) return Block("تعذر إثبات هوية فريدة للعنصر المخالف.", "Evidence");
            string id = value.ToString();
            var matches = resources[number].ToArray();
            if (matches.Length != 1) return Block($"بيانات العنصر {id} غائبة أو متعارضة.");
            var item = matches[0];
            string kind, direct, alternate, prerequisite, consequence;
            if (r.Check == "SC-18" && Field(item, "readOnly").ValueKind == JsonValueKind.False
                && !policy.GetProperty("approvedWriteKeyIds").EnumerateArray().Any(k => Number(k) == Number(value)))
            {
                kind = "retire-key"; direct = $"ألغِ مفتاح النشر {id} بعد حصر مستهلكيه.";
                alternate = $"انقل مستهلكي المفتاح {id} إلى اعتماد مفوّض بأقل صلاحية ثم ألغِ المفتاح القديم.";
                prerequisite = "تحقّق من هوية المفتاح وملكية المستهلك. تتطلب الإزالة سلطة إدارة المفاتيح.";
                consequence = $"يفقد المفتاح {id} الوصول. اختبر وصول النشر بالاعتماد البديل قبل الإلغاء.";
            }
            else if (r.Check == "SC-20" && Field(item, "active").ValueKind == JsonValueKind.True
                && (Field(item, "verifiesTls").ValueKind == JsonValueKind.False || Text(Field(item, "scheme")) is { } scheme && scheme != "https"))
            {
                kind = "secure-hook"; direct = $"فعّل HTTPS والتحقق من الشهادة للمستقبِل الحالي للخطاف {id}.";
                alternate = $"تحقّق من مستقبِل بديل مفوّض ثم انقل الخطاف {id} إليه مع تحقق TLS.";
                prerequisite = "أثبت هوية المستقبِل وصلاحية إدارة الخطاف، واختبر الشهادة والتسليم بأمان قبل التحويل.";
                consequence = $"يتأثر تسليم أحداث الخطاف {id}. يلزم إثبات استمرار التسليم إلى المستهلك المقصود.";
            }
            else if (r.Check == "SC-23" && Text(Field(item, "state")) is { } state
                && Text(Field(item, "severity")) is { } severity && Number(Field(policy.GetProperty("maxAgeDays"), severity)) is { } age)
            {
                var states = policy.GetProperty("states").EnumerateArray().Select(v => v.GetString()).ToArray();
                if (!states.Contains(state)) return Block($"حالة التنبيه {id} خارج سياسة التقادم.");
                if (states.Contains("fixed")) return Block($"تشمل السياسة الحالة المعالَجة؛ إصلاح التنبيه {id} لا يغيّر تاريخ إنشائه ولا يثبت امتثاله.");
                kind = "repair-dependency"; direct = $"حدّث الاعتمادية المسؤولة عن التنبيه {id} ({severity}، الحد {age} يومًا).";
                alternate = $"أزل الاعتمادية المؤثرة في التنبيه {id} إذا أثبت الاختبار إمكان الاستغناء عنها.";
                prerequisite = "تحقق من الحزمة والمسار المتأثر والتغيير المسموح واختبارات التوافق وموافقة مالك الشيفرة.";
                consequence = $"تظل نتيجة التنبيه {id} مجهولة حتى يؤكد GitHub زوال السبب وخروجه من حالات السياسة.";
            }
            else return Block($"خصائص العنصر {id} لا تكفي لإسناد المعالجة.");
            var goal = Fact(r, kind, subject: id);
            goals.Add(goal);
            actions.Add(new(r.JobId, r.Check, r.Scope!, "primary", direct, [goal], [prerequisite], [consequence]));
            actions.Add(new(r.JobId, r.Check, r.Scope!, "alternative", alternate, [goal], [prerequisite], [consequence], true));
        }
        return new([.. goals], [.. actions]);
    }
}
