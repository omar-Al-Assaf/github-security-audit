using Microsoft.AspNetCore.Antiforgery;
using Vanta.Persistence;

namespace Vanta.Web;

public static partial class Program
{
    private const string Brand = """
        <a class="brand" dir="ltr" href="/" aria-label="Vanta · الرئيسية">
        <svg viewBox="0 0 36 32" width="36" height="32" aria-hidden="true">
        <path fill="#51e4c4" d="M0 2h9l9 16L27 2h9L19 32h-2Z"/>
        <path fill="currentColor" d="M13 2h10l-5 9Z"/></svg>Vanta</a>
        """;

    private const string SignInPage = """
        <div class="intro">
          <h1>تقييم أمان مستودعات GitHub</h1>
          <p>افحص إعدادات المستودعات والفروع وفق سياسة مؤسستك. راجع الدليل وراء كل حكم وتابع المخالفات حتى إعادة التحقق.</p>
          <a class="primary" href="/signin">تسجيل الدخول عبر GitHub <span aria-hidden="true">←</span></a>
          <small>بعد تسجيل الدخول، اختر مؤسسة لديك عضوية فيها أو افتح رابط الدعوة.</small>
        </div>
        """;

    private sealed record Workspace(Guid Organization, Sc02Membership Member);

    private static readonly string Styles = ReadStyles();

    private static string ReadStyles()
    {
        using var reader = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("Vanta.Web.Workspace.css")!);
        return reader.ReadToEnd();
    }

    private static IResult Page(string content, int? status = null) => new HtmlPage(content, status);

    private sealed class HtmlPage(string content, int? status) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            var signedIn = context.User.Identity?.IsAuthenticated == true;
            var header = signedIn ? Navigation(context) : Brand;
            return TypedResults.Content($$"""
                <!doctype html><html lang="ar" dir="rtl"><head><meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <title>{{PageTitle(content)}} · Vanta</title><style>{{Styles}}</style></head>
                <body class="{{(signedIn ? "app" : "welcome")}}">
                <a class="skip" href="#main">انتقل إلى المحتوى</a>
                <header>{{header}}</header><main id="main" tabindex="-1">{{content}}</main></body></html>
                """, "text/html; charset=utf-8", statusCode: status).ExecuteAsync(context);
        }
    }

    private static string RoleLabel(string role) => role switch
    {
        "Admin" => "مسؤول", "Evaluator" => "مقيّم", "Reviewer" => "مراجع", _ => Encode(role)
    };

    private static string Navigation(HttpContext context)
    {
        var path = context.Request.Path;
        var csrf = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        string Link(string url, string title, string icon, bool section = false)
        {
            var current = path == url ? " aria-current='page'"
                : section && path.StartsWithSegments(url) ? " aria-current='location'" : "";
            return $"<a href='{url}'{current}><svg viewBox='0 0 24 24' aria-hidden='true'><path d='{icon}'/></svg>{title}</a>";
        }
        var links = Link("/", "الرئيسية", "M3 11 12 3 21 11V21H15V14H9V21H3Z")
            + Link("/organizations", "مؤسساتي", "M3 21V4H14V21M14 9H21V21H2M7 9H10M7 14H10");
        var identity = "";
        if (context.Items[typeof(Workspace)] is Workspace(var id, var member))
        {
            var root = $"/organizations/{id}";
            identity = $"<a class='identity' href='{root}'><bdi>{Encode(member.OrganizationName)}</bdi><span>{RoleLabel(member.Role)}</span></a>";
            if (member.DirectoryStatus == "Ready")
            {
                links += "<span>مساحة العمل</span>"
                    + Link(root + "/assessments", "التقييمات", "M5 3H19V21H5ZM8 9 10 11 15 6M9 16H15", true)
                    + Link(root + "/findings", "المخالفات", "M12 3 22 21H2ZM12 10V14M12 17V17.1", true)
                    + Link(root + "/notifications", "تنبيهات المهام", "M4 17H20L18 14V9A6 6 0 0 0 6 9V14ZM10 21H14", true);
                if (member.CanRun)
                    links += Link(root + "/scopes", "نطاقات التقييم", "M3 9V3H9M15 3H21V9M21 15V21H15M9 21H3V15M9 9H15V15H9Z", true);
                if (member.Role == "Admin")
                    links += "<span>إدارة المؤسسة</span>"
                        + Link(root + "/connections", "اتصالات GitHub", "M8 11V6A3 3 0 0 1 11 3H14A3 3 0 0 1 17 6V11M8 13V18A3 3 0 0 0 11 21H14A3 3 0 0 0 17 18V13M12.5 9V15", true)
                        + Link(root + "/policies", "سياسات التقييم", "M12 2 21 6V11Q21 17 12 22Q3 17 3 11V6ZM8 11 11 14 16 9", true)
                        + Link(root + "/members", "الأعضاء والدعوات", "M3 21V19A6 6 0 0 1 15 19V21M9 3A4 4 0 1 0 9.01 3M19 8V14M16 11H22", true);
                if (member.Role is "Admin" or "Reviewer")
                    links += Link(root + "/audit", "سجل التدقيق", "M3 5V10H8M3 10A9 9 0 1 1 4 16M12 7V12L16 14", true);
            }
        }
        return $"""
            {Brand}{identity}
            <details class="menu"><summary aria-controls="sections">قائمة التنقل</summary></details>
            <nav id="sections" aria-label="التنقل">{links}</nav>
            <form method='post' action='/signout'>{Token(csrf)}<button name="confirmation" value="yes">تسجيل الخروج</button></form>
            """;
    }

    private static string Workflows(Guid organization, Sc02Membership member)
    {
        var root = $"/organizations/{organization}";
        var start = member.CanRun ? $"""
            <section class="start">
              <svg width="155" height="100" viewBox="0 0 155 100" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="2.5">
                <path d="M12 75H142M38 75C72 75 54 25 86 25H142"/>
                <g fill="#174554"><circle cx="12" cy="75" r="6"/><circle cx="38" cy="75" r="6"/>
                <circle cx="86" cy="25" r="6"/><circle cx="142" cy="25" r="6"/><circle cx="142" cy="75" r="6"/></g>
                <path d="M87 69 102 63 117 69V77Q117 87 102 94Q87 87 87 77Z" fill="#174554"/>
              </svg>
              <h2>تشغيل تقييم</h2>
              <p>اختر نطاقًا محفوظًا أو أنشئ نطاقًا جديدًا. راجع المستودعات ونسخة السياسة والفحوص قبل التشغيل.</p>
              <a class="primary" href='{root}/scopes'>نطاقات التقييم ←</a>
            </section>
            """ : "";
        var setup = member.Role == "Admin" ? $"""
            <h2>إعداد المؤسسة</h2>
            <ol class="setup">
              <li><a href='{root}/connections'>اتصالات GitHub</a><small>تحقّق من التثبيت والمستودعات المصرّح بها.</small></li>
              <li><a href='{root}/policies'>سياسات التقييم</a><small>حدّد شروط الفحوص واعتمد نسخة السياسة.</small></li>
              <li><a href='{root}/members'>الأعضاء والدعوات</a><small>ادعُ فريقك وحدّد دور كل عضو.</small></li>
            </ol>
            """ : "";
        var audit = member.Role is "Admin" or "Reviewer" ? $"<p><a href='{root}/audit'>سجل التدقيق</a></p>" : "";
        return $"""
            {start}
            <h2>المراجعة والمتابعة</h2>
            <ul class="tasks">
              <li><a href='{root}/assessments'>تقييمات المؤسسة</a><small>راجع الأحكام والأدلة وقارن التقارير.</small></li>
              <li><a href='{root}/findings'>المخالفات</a><small>تتبّع المعالجة ونتائج إعادة التحقق.</small></li>
              <li><a href='{root}/notifications'>تنبيهات المهام</a><small>راجع ما اكتمل أو تعذّر من طلباتك.</small></li>
            </ul>
            {setup}{audit}
            """;
    }
}
