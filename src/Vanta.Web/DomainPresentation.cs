using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vanta.Web;

public static partial class Program
{
    private static string PageTitle(string content)
    {
        var heading = Regex.Match(content, "<h1>(.*?)</h1>");
        return heading.Success ? Regex.Replace(heading.Groups[1].Value, "<[^>]+>", "") : "تفاصيل الطلب";
    }

    private static string DescribePolicy(string json)
    {
        using var policy = JsonDocument.Parse(json);
        return DescribeValue(policy.RootElement);
    }

    private static string DescribeValue(JsonElement? data, string? fieldName = null)
    {
        if (data is not { } value) return "غير متاح";
        return value.ValueKind switch
        {
            JsonValueKind.Object => string.Join(" · ", value.EnumerateObject().Select(field =>
                $"{Encode(FieldName(field.Name))}: {DescribeValue(field.Value, field.Name)}")),
            JsonValueKind.Array => value.GetArrayLength() == 0 ? "قائمة فارغة" :
                string.Join("، ", value.EnumerateArray().Select(item => DescribeValue(item, fieldName))),
            JsonValueKind.True => "نعم",
            JsonValueKind.False => "لا",
            JsonValueKind.String when fieldName is "permissions" or "allowedActions" or "visibility" or "publicApproval" or "states"
                => Encode(CatalogRepositoryPolicyInput.Choice(value.GetString()!)),
            JsonValueKind.String => Encode(value.GetString()!),
            JsonValueKind.Number => Encode(value.ToString()),
            _ => "غير معلوم"
        };
    }

    private static string RemediationAdvice(JsonElement result)
    {
        var check = result.GetProperty("check").GetString();
        var guidance = check switch
        {
            "SC-01" => "راجع الطبقة المطبقة التي تشترط طلب دمج.",
            "SC-02" => result.GetProperty("required").GetInt32() > 10
                ? "يتجاوز الحد المطلوب المجال الذي تقبله قاعدة GitHub. راجع نسخة السياسة."
                : "راجع حد الموافقات في كل طبقة مؤثرة قبل تغيير القاعدة.",
            "SC-03" => "راجع منع الدفع القسري، وحدد الحسابات التي يجب أن تحتفظ بالدفع العادي.",
            "SC-04" => "راجع قيد حذف الفرع في قواعد الحماية المنطبقة.",
            "SC-05" => "أثبت أن مسار CI يرسل الأسماء المطلوبة إلى الفرع ثم أضف الفحوص الناقصة فقط.",
            "SC-06" => "طابق كل اسم مع التطبيق الناشر. إذا اختلف ناشر مثبت بين الطبقات، راجع مالك التطبيق ومصدر القيد قبل استبداله.",
            "SC-07" or "SC-08" => "راجع شروط مراجعة آخر دفع والموافقات القديمة في قاعدة طلبات الدمج.",
            "SC-09" => "راجع اشتراط توقيع الالتزامات على الفرع.",
            "SC-10" => "طابق الطرف ووضع الاستثناء والمجموعة مع سجل الاعتماد قبل تعديل الاستثناء.",
            "SC-11" or "SC-12" => "راجع صلاحيات workflow الافتراضية في المستودع والمؤسسة.",
            "SC-13" => "جرد مراجع Actions وreusable workflows المستخدمة. قارن الأنماط والاستثناءات بقائمة السياسة واختبرها قبل تقييد المصادر. توسيع السماح الموروث يحتاج قرار مالك المؤسسة.",
            "SC-14" => "حدّث المراجع غير المتوافقة واختبر workflows المعنية؛ بعد ذلك فعّل التثبيت في إعدادات المستودع.",
            "SC-15" or "SC-16" or "SC-17" => "راجع سياسة تشغيل طلبات Fork بحسب ظهور المستودع وصلاحياته.",
            "SC-18" => "حدد مستهلك كل مفتاح مخالف. جهّز بديل قراءة أو اعتماد نشر مفوّضًا، اختبر النشر، ثم ألغِ المفتاح القديم. اعتماد المفتاح استثناءً يحتاج موافقة مستقلة.",
            "SC-19" => "قارن الظهور المطلوب بالمسجّل. قبل أي تغيير، راجع كشف الشيفرة وصلاحيات المتعاونين وتأثيره على Forks مع مالك البيانات. بعد الاعتماد، غيّر الظهور وأعد الفحص.",
            "SC-20" => "حدّد الخطافات المخالفة، جهّز وجهة HTTPS بشهادة موثوقة واختبر استلام الحدث، ثم فعّل التحقق من TLS. إعادة الفحص تثبت الإعداد؛ نجاح التسليم يتطلب مراجعة سجل الوجهة.",
            "SC-21" or "SC-22" => "تحقق من أهلية المستودع وتفعيل خدمة الحماية المطلوبة.",
            "SC-23" => "افتح التنبيهات المخالفة وافحص حالتها وشدتها والحزمة المتأثرة. اختبر تحديث الاعتمادية أو اطلب قرارًا موثقًا من مالك المخاطر عند تعذّر المعالجة، ثم أعد الفحص بنفس مهلة السياسة.",
            "SC-24" => "طابق الفرع والأداة والفئة. عالج خطأ مهمة التحليل عند وجوده أو شغّل التحليل إذا تقادم؛ تحقق من رفع نتيجة ناجحة ضمن المهلة ثم أعد الفحص.",
            _ => "راجع السياسة والدليل."
        };
        var verdict = result.GetProperty("verdict").GetString();
        if (verdict == "Inconclusive") return "<p>استكمل المصدر الناقص قبل اقتراح تغيير في الإعدادات.</p>";
        if (verdict != "Violated") return "";
        var targets = result.TryGetProperty("observed", out var summary) && summary.ValueKind == JsonValueKind.Object
            && summary.TryGetProperty("violatingIds", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? $"<p>العناصر التي أثبت الدليل مخالفتها · {DescribeValue(ids)}</p>" : "";
        return $"<h2>متابعة المعالجة</h2><p>{guidance}</p>{targets}";
    }

    private static string FieldName(string key) => key switch
    {
        "observedCount" => "عدد العناصر",
        "violatingIds" => "العناصر المخالفة",
        "latestSuccess" => "آخر نجاح",
        "id" => "المعرّف",
        "ageDays" => "العمر بالأيام",
        "failed" => "فشل التحليل",
        "warningPresent" => "وجود تحذير في التحليل",
        "createdAt" => "وقت الإنشاء",
        "reason" => "السبب",
        "enabled" => "التفعيل",
        "checks" => "فحوص الحالة",
        "context" => "فحص الحالة",
        "appId" => "تطبيق GitHub",
        "requiredApprovals" => "الموافقات المطلوبة",
        "contexts" => "أسماء الفحوص",
        "requirePullRequest" => "اشتراط طلب دمج",
        "blockBranchDeletion" => "تقييد حذف الفرع",
        "dismissStaleApprovals" => "إبطال الموافقات القديمة",
        "requireLastPushApproval" => "موافقة مستقلة على آخر دفع",
        "requireSignedCommits" => "توقيع الالتزامات",
        "blockForcePush" => "منع الدفع القسري",
        "approvedBypassActors" => "الاستثناءات المعتمدة",
        "commitSha" => "مرجع الالتزام",
        "actorId" => "معرّف الطرف",
        "rulesetId" => "مجموعة القواعد",
        "bypassMode" => "وضع التجاوز",
        _ => CatalogRepositoryPolicyInput.Label(key)
    };
}
