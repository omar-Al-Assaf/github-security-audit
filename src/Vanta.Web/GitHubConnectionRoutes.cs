using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Mvc;
using Vanta.GitHub;
using Vanta.Persistence;

namespace Vanta.Web;

public static partial class Program
{
    private const string GitHubAppLinkScheme = "GitHubAppLink";
    private static bool CanLinkGitHub(IConfiguration config) => config.GetValue<long>("GitHubApp:ApplicationId") > 0
        && !string.IsNullOrWhiteSpace(config["GitHubApp:ClientId"]) && !string.IsNullOrWhiteSpace(config["GitHubApp:ClientSecret"]);

    private static void ConfigureGitHubOAuth(OAuthOptions options)
    {
        options.AuthorizationEndpoint = "https://github.com/login/oauth/authorize";
        options.TokenEndpoint = "https://github.com/login/oauth/access_token";
        options.UserInformationEndpoint = "https://api.github.com/user";
        options.UsePkce = true;
    }

    private static void AddGitHubLinkAuthentication(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        if (!CanLinkGitHub(config))
            return;
        builder.Services.AddAuthentication().AddOAuth(GitHubAppLinkScheme, options =>
        {
            options.ClientId = config["GitHubApp:ClientId"]!;
            options.ClientSecret = config["GitHubApp:ClientSecret"]!;
            options.CallbackPath = "/github-app/callback";
            ConfigureGitHubOAuth(options);
            options.BackchannelHttpHandler = new HttpClientHandler { AllowAutoRedirect = false };
            options.Events.OnCreatingTicket = async context =>
            {
                var http = context.HttpContext;
                var token = http.RequestAborted;
                var principal = (await http.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme)).Principal;
                var attempts = http.RequestServices.GetRequiredService<GitHubLinkStore>();
                var access = http.RequestServices.GetRequiredService<Sc02AccessStore>();
                if (!TrySession(principal, out var actor, out var session)
                    || !Guid.TryParse(context.Properties.GetString("session"), out var started) || session != started
                    || !Guid.TryParse(context.Properties.GetString("organization"), out var organization)
                    || !Guid.TryParse(context.Properties.GetString("attempt"), out var id)
                    || await access.GetMembershipAsync(organization, actor, token) is not { Role: "Admin" }
                    || await attempts.ReadAttemptAsync(id, organization, actor, token) is not { Proof: null }
                    || await access.ReadGitHubUserIdAsync(actor, token) is not { } githubUser || context.AccessToken is null)
                    throw new AuthenticationFailureException("GitHub App linking could not be authorized for this session.");
                var github = http.RequestServices.GetRequiredService<GitHubDirectory>();
                var catalogs = await github.ReadOwnerInstallationsAsync(context.AccessToken, githubUser,
                    config.GetValue<long>("GitHubApp:ApplicationId"), token);
                if (catalogs is null || !await attempts.CompleteAttemptAsync(id, organization, actor,
                    JsonSerializer.SerializeToElement(catalogs), token))
                    throw new AuthenticationFailureException("The GitHub installation inventory could not be verified.");
                context.Properties.RedirectUri = $"/organizations/{organization}/connections/select/{id}";
            };
            options.Events.OnTicketReceived = context =>
            {
                context.HandleResponse();
                context.Response.Redirect(context.ReturnUri ?? "/organizations");
                return Task.CompletedTask;
            };
            options.Events.OnRemoteFailure = async context =>
            {
                context.HandleResponse();
                context.Response.StatusCode = 403;
                await context.Response.WriteAsync("تعذّر التحقق من تفويض GitHub لهذا الاتصال.", context.HttpContext.RequestAborted);
            };
        });
    }

    private static void MapGitHubConnectionRoutes(RouteGroupBuilder tenantRoutes, IConfiguration config)
    {
        var linkEnabled = CanLinkGitHub(config);
        var group = tenantRoutes.MapGroup("/connections");
        group.AddEndpointFilter(RequireOrganizationAdmin);
        group.MapGet("", async (Guid organization, HttpContext context, IAntiforgery csrf, TenantGitHubConnections connections) =>
        {
            var path = $"/organizations/{organization}/connections";
            var list = await connections.ListAsync(context.RequestAborted);
            var rows = string.Concat(list.Select(connection => $"<li><a href='{path}/{connection.Id}'>{Encode(connection.OwnerLogin ?? connection.OwnerId.ToString())}</a>"
                + $" · {Encode(connection.Status)} · {connection.RepositoryIds.Length} مستودعًا</li>"));
            var add = linkEnabled ? $"<form method='post' action='{path}/authorize'>{Token(csrf.GetAndStoreTokens(context))}<button>التحقق من تثبيت GitHub App</button></form>"
                : "<p>يتطلب الربط إعداد GitHub App لهذا المضيف.</p>";
            if (linkEnabled && config["GitHubApp:Slug"] is { Length: > 0 } slug
                && slug.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
                add = $"<p><a href='https://github.com/apps/{slug}/installations/new' rel='noreferrer' target='_blank'>تثبيت التطبيق في GitHub</a> ثم تحقق من التثبيت هنا.</p>" + add;
            return Page($"<h1>اتصالات GitHub</h1>{add}<ul>{rows}</ul><a href='/organizations/{organization}'>المؤسسة</a>");
        });
        group.MapPost("/authorize", async Task<IResult> (Guid organization, HttpContext context, GitHubLinkStore attempts,
            [FromForm] IFormCollection form) =>
        {
            var path = $"/organizations/{organization}/connections";
            if (!linkEnabled)
                return OrganizationError(path, "يتطلب الربط إعداد GitHub App لهذا المضيف.", 503);
            if (!TrySession(context.User, out var actor, out var session)
                || await attempts.BeginAsync(organization, actor, context.RequestAborted) is not { } attempt)
                return Results.NotFound();
            var properties = new AuthenticationProperties { RedirectUri = path };
            properties.SetString("organization", organization.ToString("D"));
            properties.SetString("attempt", attempt.ToString("D"));
            properties.SetString("session", session.ToString("D"));
            return Results.Challenge(properties, [GitHubAppLinkScheme]);
        });
        group.MapGet("/select/{id:guid}", async Task<IResult> (Guid organization, Guid id, HttpContext context,
            IAntiforgery csrf, GitHubLinkStore attempts) =>
        {
            if (!TrySession(context.User, out var actor, out _)
                || await attempts.ReadAttemptAsync(id, organization, actor, context.RequestAborted) is not { Proof: { } proof })
                return Results.NotFound();
            var path = $"/organizations/{organization}/connections";
            var token = Token(csrf.GetAndStoreTokens(context));
            var tables = string.Concat((proof.Deserialize<GitHubInstallationCatalog[]>() ?? []).Select(catalog =>
                $"<section><h2>{Encode(catalog.Owner)}</h2>" + (catalog.Complete
                    ? $"<form method='post' action='{path}/select/{id}'>{token}{PolicyHidden("installationId", catalog.InstallationId.ToString())}"
                        + $"{RepositoryOptions(catalog.Repositories.Select(ToRepository), [])}<button>ربط أو إعادة تفويض المستودعات المختارة</button></form>"
                    : $"<p>الجرد جزئي. أعد التحقق قبل اعتماد الاختيار.</p>{RepositoryOptions(catalog.Repositories.Select(ToRepository), [], selectable: false)}") + "</section>"));
            return Page($"<h1>تثبيتات GitHub المصرّح بها</h1>{(tables.Length == 0 ? "<p>لا يوجد تثبيت استوفى شرط مالك مؤسسة GitHub لهذا الحساب.</p>" : tables)}<a href='{path}'>الاتصالات</a>");
        });
        group.MapPost("/select/{id:guid}", async Task<IResult> (Guid organization, Guid id, HttpContext context, GitHubLinkStore attempts,
            TenantGitHubConnections connections, [FromForm] IFormCollection form) =>
        {
            if (!TrySession(context.User, out var actor, out _)
                || await attempts.ReadAttemptAsync(id, organization, actor, context.RequestAborted) is not { Proof: { } proof } attempt)
                return Results.NotFound();
            var path = $"/organizations/{organization}/connections";
            if (!long.TryParse(form["installationId"], out var selected) || ReadRepositoryIds(form) is not { Length: > 0 } ids
                || (proof.Deserialize<GitHubInstallationCatalog[]>() ?? []).SingleOrDefault(catalog => catalog.InstallationId == selected)
                    is not { Complete: true } catalog)
                return OrganizationError($"{path}/select/{id}", "اختر مستودعات من تثبيت مفوّض اكتمل جرده.", 400);
            var token = context.RequestAborted;
            var repositories = catalog.Repositories.Select(ToRepository).ToArray();
            if (await attempts.FindActiveOwnerAsync(organization, catalog.OwnerId, token) is { } prior && prior.ConnectionId != attempt.Id)
            {
                if (await connections.ReadAsync(prior.ConnectionId, token) is not { } existing)
                    return OrganizationError(path, "تعذّر التحقق من الاتصال الحالي.", 409);
                return await connections.SaveInventoryAsync(prior, actor, existing.Revision, catalog.Owner, catalog.VerifiedAt,
                    ids, repositories, token, catalog.InstallationId, attempt.Id)
                    ? Results.Redirect($"{path}/{prior.ConnectionId}") : OrganizationError(path, "تغيّر الاتصال أو انتهى تفويضه.", 409);
            }
            return await connections.SaveLinkAsync(attempt, catalog.OwnerId, catalog.InstallationId, catalog.Owner, catalog.VerifiedAt,
                ids, repositories, token)
                ? Results.Redirect($"{path}/{id}") : OrganizationError(path, "تعارض الربط أو انتهى التفويض أو خرج مستودع عن الجرد المتحقق منه.", 409);
        });
        group.MapGet("/{id:guid}", async Task<IResult> (Guid organization, Guid id, HttpContext context, IAntiforgery csrf,
            TenantGitHubConnections connections, GitHubLinkStore links) =>
        {
            if (await connections.ReadAsync(id, context.RequestAborted) is not { } selected)
                return Results.NotFound();
            var path = $"/organizations/{organization}/connections";
            var link = await links.ReadLinkAsync(organization, id, context.RequestAborted);
            var token = Token(csrf.GetAndStoreTokens(context));
            var actions = "";
            if (link?.Status == "Active" && selected.Status == "Active")
            {
                actions = $"<form method='post' action='{path}/{id}/refresh'>{token}<button>تحديث الجرد والتفويض</button></form>"
                    + $"<form method='post' action='{path}/{id}/disconnect'>{token}<button>فصل الاتصال محليًا</button></form>";
                if (selected.VerifiedAt is not null)
                    actions += $"<form method='post' action='{path}/{id}/selection'>{token}{PolicyHidden("revision", selected.Revision.ToString())}"
                        + $"{RepositoryOptions(selected.Repositories, selected.RepositoryIds)}<button>حفظ المستودعات المختارة</button></form>";
            }
            else if (link?.Status == "Disconnecting")
                actions = "<p>جارٍ إنهاء الفصل وإلغاء المهام غير النهائية.</p>";
            var date = selected.VerifiedAt is { } verified ? FormatObservedAt(verified) : "غير مسجّل";
            var name = selected.OwnerLogin ?? selected.OwnerId.ToString();
            return Page($"<h1>اتصال {Encode(name)}</h1><p>التثبيت <bdi>{selected.InstallationId}</bdi> · آخر جرد مكتمل {date}</p>"
                + $"<p>يُتحقق من الفرع وتغطية كل فحص عند تنفيذ التقييم.</p>{actions}<a href='{path}'>الاتصالات</a>");
        });
        group.MapPost("/{id:guid}/refresh", async Task<IResult> (Guid organization, Guid id, HttpContext context, GitHubDirectory github,
            GitHubLinkStore links, TenantGitHubConnections connections, Sc02AccessStore access, [FromForm] IFormCollection form) =>
        {
            var token = context.RequestAborted;
            var path = $"/organizations/{organization}/connections/{id}";
            if (await links.ReadLinkAsync(organization, id, token) is not { Status: "Active" } link
                || await connections.ReadAsync(id, token) is not { Status: "Active" } selected)
                return Results.NotFound();
            if (config["GitHubApp:PrivateKeyPath"] is not { Length: > 0 } keyFile || config["GitHubApp:ClientId"] is not { Length: > 0 } client)
                return OrganizationError(path, "اعتماد التطبيق لتحديث الجرد غير مُهيّأ.", 503);
            using var rsa = RSA.Create();
            try { rsa.ImportFromPem(await File.ReadAllTextAsync(keyFile, token)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException)
            {
                return OrganizationError(path, "تعذّر تحميل اعتماد التحديث.", 503);
            }
            var catalog = await github.RefreshAsync(selected.InstallationId, link.OwnerId, config.GetValue<long>("GitHubApp:ApplicationId"), client, rsa, token);
            if (catalog is null)
                return OrganizationError(path, "تعذّر التحقق من التثبيت. يظهر الجرد السابق بتاريخ تحققه.", 503);
            if (!catalog.Complete)
                return Page($"<h1>جرد جزئي</h1><p>تعذّر استكمال القائمة. الجرد المحفوظ هو آخر تحقق مكتمل.</p>"
                    + RepositoryOptions(catalog.Repositories.Select(ToRepository), [], selectable: false) + $"<a href='{path}'>الاتصال</a>", 503);
            if (await Membership(context, access, organization) is not { Role: "Admin" } member)
                return Results.NotFound();
            var inventory = catalog.Repositories.Select(ToRepository).ToArray();
            var retained = selected.RepositoryIds.Intersect(inventory.Select(repo => repo.Id)).ToArray();
            return await connections.SaveInventoryAsync(link, member.Requester.AccountId, selected.Revision, catalog.Owner,
                catalog.VerifiedAt, retained, inventory, token) ? Results.Redirect(path)
                : OrganizationError(path, "تغيّر إصدار الاتصال أو تفويضه أثناء التحديث.", 409);
        });
        group.MapPost("/{id:guid}/selection", async Task<IResult> (Guid organization, Guid id, HttpContext context, GitHubLinkStore links,
            TenantGitHubConnections connections, [FromForm] IFormCollection form) =>
        {
            var token = context.RequestAborted;
            var path = $"/organizations/{organization}/connections/{id}";
            if (!TrySession(context.User, out var actor, out _) || await links.ReadLinkAsync(organization, id, token) is not { Status: "Active" } link
                || await connections.ReadAsync(id, token) is not { Status: "Active", VerifiedAt: { } verified, OwnerLogin: { } login } saved)
                return Results.NotFound();
            return long.TryParse(form["revision"], out var revision) && ReadRepositoryIds(form) is { } ids
                && await connections.SaveInventoryAsync(link, actor, revision, login, verified, ids, saved.Repositories, token)
                ? Results.Redirect(path) : OrganizationError(path, "تغيّر الاتصال أو يتضمن الاختيار مستودعًا خارج الجرد.", 409);
        });
        group.MapPost("/{id:guid}/disconnect", async Task<IResult> (Guid organization, Guid id, HttpContext context, GitHubLinkStore links,
            TenantGitHubConnections connections, [FromForm] IFormCollection form) =>
        {
            var token = context.RequestAborted;
            if (!TrySession(context.User, out var actor, out _) || await links.ReadLinkAsync(organization, id, token) is not { } link)
                return Results.NotFound();
            var path = $"/organizations/{organization}/connections/{id}";
            if (!await links.StartDisconnectAsync(link, actor, token))
                return OrganizationError(path, "الاتصال غير قابل للفصل حاليًا.", 409);
            await connections.SettleAsync(link with { Status = "Disconnecting" }, token);
            return Results.Redirect(path);
        });
    }

    private static ConnectionRepository ToRepository(GitHubRepositoryEntry value) => new(value.Id, value.Name, value.DefaultBranch);
    private static long[]? ReadRepositoryIds(IFormCollection form)
    {
        var selected = new HashSet<long>();
        foreach (var value in form["repositoryId"])
            if (!long.TryParse(value, out var id) || id <= 0 || !selected.Add(id))
                return null;
        return selected.Order().ToArray();
    }

    private static string RepositoryOptions(IEnumerable<ConnectionRepository> repositories, long[] selected, bool selectable = true)
    {
        var ids = selected.ToHashSet();
        return "<ul>" + string.Concat(repositories.Select(repo =>
        {
            var caption = $"<bdi>{Encode(repo.Name)}</bdi> · <bdi>{repo.Id}</bdi> · الفرع الافتراضي <bdi>{Encode(repo.DefaultBranch ?? "غير معلوم")}</bdi>";
            return selectable ? $"<li><label><input type='checkbox' name='repositoryId' value='{repo.Id}'{(ids.Contains(repo.Id) ? " checked" : "")}> {caption}</label></li>"
                : $"<li>{caption}</li>";
        })) + "</ul>";
    }
}
