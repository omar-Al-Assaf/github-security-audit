using System.Text;
using Vanta.Persistence;

namespace Vanta.Web;

public static partial class Program
{
    private static void MapAssessmentHistory(RouteGroupBuilder tenantRoutes)
    {
        tenantRoutes.MapGet("/assessments", async (Guid organization, Guid? before,
            HttpContext context, Sc02AccessStore access, Sc02AssessmentResultStore results) =>
        {
            var token = context.RequestAborted;
            if (await Membership(context, access, organization) is null)
                return Results.NotFound();

            const int pageSize = 20;
            var rows = await results.ReadPublishedAsync(before, pageSize + 1, token);
            var assessments = rows.GroupBy(row => row.JobId).ToArray();
            var path = $"/organizations/{organization}/assessments";
            var html = new StringBuilder("<h1>تقييمات المؤسسة المنشورة</h1>");
            html.Append($"<p><a href='/organizations/{organization}/findings'>حالات المتابعة الحالية للمخالفات</a></p>");
            if (assessments.Length == 0)
                html.Append(before is null ? "<p>لا توجد تقييمات منشورة.</p>" : "<p>لا توجد تقييمات أقدم في هذه الصفحة.</p>");
            foreach (var group in assessments.Take(pageSize))
            {
                var item = group.First();
                var url = $"{path}/{item.JobId}";
                var scope = CatalogCheckSettings.IsRepositoryCheck(item.Check) ? "" : $" · <bdi>{Encode(item.Branch)}</bdi>";
                html.Append($"<article><div class='row'><h2><a href='{url}'>{ScopeCheckLabel(item.Check)}</a></h2>{VerdictBadge(item.Verdict)}</div>")
                    .Append($"<p>المستودع <bdi>{Encode(item.Repository)}</bdi>{scope} · {FormatObservedAt(item.PublishedAt)}</p>");
                if (item.PolicyVersionChanged)
                    html.Append("<p>استُخدمت نسخة سياسة مختلفة عن التقييم الأصلي.</p>");
                if (item.Verdict == "Inconclusive")
                    html.Append("<p>راجع حدود القراءة لمعرفة ما ينقص الدليل.</p>");
                if (item.Partial)
                    html.Append("<p>التغطية جزئية. راجع حدود المصادر مع الحكم المنشور.</p>");
                foreach (var row in group.Where(row => row.FindingId.HasValue))
                {
                    var change = row.Change switch
                    {
                        "Opened" => "سُجلت مخالفة جديدة", "ObservedAgain" => "رُصدت المخالفة مرة أخرى",
                        _ => ComparisonLabel(row.Change, row.Reason, row.Applied)
                    };
                    html.Append($"<p>{change} · <a href='/organizations/{organization}/findings/{row.FindingId}'>")
                        .Append($"المتابعة الآن {FindingStatusLabel(row.FindingStatus)} · <bdi>{Encode(row.Subject!)}</bdi></a>");
                    if (row.EvidenceId is { } proof)
                        html.Append($" · <a href='{url}#evidence-{proof}'>الدليل المرتبط بالمخالفة</a>");
                    html.Append(row.FindingStatus switch
                    {
                        "AwaitingVerification" => " · راجع ما إذا ورد دليل جديد بعد الإبلاغ عن المعالجة.",
                        "Open" or "InProgress" => " · راجع الدليل مع مسؤول المعالجة.",
                        _ => ""
                    });
                    html.Append("</p>");
                }
                html.Append($"<div class='tools'><a href='{url}#evidence'>قراءات هذا التقييم وحدودها</a>"
                    + $"<a href='{url}/report'>التقرير</a><a href='{url}/compare'>المقارنة</a></div></article>");
            }
            if (assessments.Length > pageSize)
                html.Append($"<p><a href='{path}?before={assessments[pageSize - 1].Key}'>تقييمات أقدم</a></p>");
            if (before is not null)
                html.Append($"<p><a href='{path}'>أحدث التقييمات</a></p>");
            return Page(html.Append($"<a href='/organizations/{organization}'>المؤسسة</a>").ToString());
        });
    }
}
