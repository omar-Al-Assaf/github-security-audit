using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Vanta.Persistence;
using Vanta.GitHub;

namespace Vanta.Web;

public static partial class Program
{
    private static readonly object SessionValidationTime = new();

    public static Task Main(string[] args) => Build(args).RunAsync();

    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        // These diagnostics include the original query string, including OAuth callback parameters.
        builder.Services.PostConfigure<LoggerFilterOptions>(options =>
        {
            var providers = options.Rules.Select(rule => rule.ProviderName).Append(null).Distinct().ToArray();
            foreach (var provider in providers)
                options.Rules.Add(new LoggerFilterRule(provider, "Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning, null));
        });
        var config = builder.Configuration;
        var development = builder.Environment.IsDevelopment();
        var keyDirectory = config["Vanta:DataProtection:KeyDirectory"];
        var certificatePath = config["Vanta:DataProtection:CertificatePath"];
        X509Certificate2? keyCertificate = null;
        if (development && keyDirectory is null && certificatePath is null)
        {
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        }
        else
        {
            if (string.IsNullOrWhiteSpace(keyDirectory) || !Directory.Exists(keyDirectory)
                || string.IsNullOrWhiteSpace(certificatePath))
                throw new InvalidOperationException("A persistent Data Protection key directory and certificate are required.");
            keyCertificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath,
                config["Vanta:DataProtection:CertificatePassword"], X509KeyStorageFlags.EphemeralKeySet);
            if (!keyCertificate.HasPrivateKey)
            {
                keyCertificate.Dispose();
                throw new InvalidOperationException("The Data Protection certificate must include its private key.");
            }
            builder.Services.AddDataProtection().SetApplicationName("Vanta.Web")
                .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory))
                .ProtectKeysWithCertificate(keyCertificate);
        }
        var organizationId = config["Vanta:OrganizationId"] is { Length: > 0 } legacyId ? Guid.Parse(legacyId) : Guid.Empty;
        var scopeId = config["Vanta:ScopeId"] is { Length: > 0 } presetScope ? Guid.Parse(presetScope) : (Guid?)null;
        var revision = config.GetValue<long>("Vanta:ScopeRevision", 1);
        var tenantConnection = config.GetConnectionString("Tenant")!;
        builder.Services.AddKeyedSingleton("management", (_, _) => DatabaseConnections.OpenManagement(
            config.GetConnectionString("Management"), development, config["Vanta:RecoveryGeneration"]));
        builder.Services.AddSingleton(sp => new Sc02AccessStore(sp.GetRequiredKeyedService<NpgsqlDataSource>("management")));
        builder.Services.AddSingleton(sp => new OrganizationStore(sp.GetRequiredKeyedService<NpgsqlDataSource>("management")));
        builder.Services.AddSingleton(sp => new GitHubLinkStore(sp.GetRequiredKeyedService<NpgsqlDataSource>("management")));
        builder.Services.AddHttpClient<GitHubDirectory>().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        if (organizationId != Guid.Empty && tenantConnection is { Length: > 0 })
            builder.Services.AddSingleton(sp => sp.GetRequiredService<Sc02AccessStore>().CreateBoundTenantDataSource(organizationId, tenantConnection, development));
        builder.Services.AddSingleton(sp => new TenantDirectory(sp.GetRequiredService<OrganizationStore>(),
            sp.GetRequiredService<Sc02AccessStore>(), config["Vanta:TenantCredentialsDirectory"], development));
        builder.Services.AddScoped<WebTenant>();
        builder.Services.AddScoped(sp => new Sc02AssessmentJobStore(sp.GetRequiredService<WebTenant>().Source));
        builder.Services.AddScoped(sp => new Sc02AssessmentResultStore(sp.GetRequiredService<WebTenant>().Source));
        builder.Services.AddScoped(sp => new Sc02AssessmentLeaseStore(sp.GetRequiredService<WebTenant>().Source));
        builder.Services.AddScoped(sp => new FindingStore(sp.GetRequiredService<WebTenant>().Source));
        builder.Services.AddScoped(sp => new RepairPlanStore(sp.GetRequiredService<WebTenant>().Source));
        builder.Services.AddScoped(sp => new PolicyVersionStore(sp.GetRequiredService<WebTenant>().Source));
        builder.Services.AddScoped(sp => new AssessmentScopeStore(sp.GetRequiredService<WebTenant>().Source));
        builder.Services.AddScoped(sp => new TenantGitHubConnections(sp.GetRequiredService<WebTenant>().Source, sp.GetRequiredService<GitHubLinkStore>()));
        builder.Services.AddScoped(sp => new PolicyBypassReferences(sp.GetRequiredService<WebTenant>().Source, sp.GetRequiredService<Sc02AccessStore>()));

        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "__Host-VantaSession";
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.Path = "/";
                options.LoginPath = "/signin";
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = false;
                options.Events.OnValidatePrincipal = async context =>
                {
                    var access = context.HttpContext.RequestServices.GetRequiredService<Sc02AccessStore>();
                    if (TrySession(context.Principal, out var account, out var session)
                        && await access.ValidateSessionAsync(account, session, context.HttpContext.RequestAborted) is { } validatedAt)
                        context.HttpContext.Items[SessionValidationTime] = validatedAt;
                    else
                        context.RejectPrincipal();
                };
            })
            .AddOAuth("GitHub", options =>
            {
                options.ClientId = config["GitHubLogin:ClientId"]!;
                options.ClientSecret = config["GitHubLogin:ClientSecret"]!;
                options.CallbackPath = "/signin-github";
                ConfigureGitHubOAuth(options);
                options.Events.OnCreatingTicket = async context =>
                {
                    var token = context.HttpContext.RequestAborted;
                    using var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
                    request.Headers.UserAgent.ParseAdd("Vanta");
                    using var response = await context.Backchannel.SendAsync(request, token);
                    response.EnsureSuccessStatusCode();
                    using var identity = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                    var access = context.HttpContext.RequestServices.GetRequiredService<Sc02AccessStore>();
                    var session = await access.StartSessionAsync(identity.RootElement.GetProperty("id").GetInt64(), token)
                        ?? throw new AuthenticationFailureException("The GitHub response did not identify a valid account.");
                    context.Identity!.AddClaim(new Claim(ClaimTypes.NameIdentifier, session.AccountId.ToString()));
                    context.Identity.AddClaim(new Claim("vanta_session", session.SessionId.ToString()));
                };
                options.Events.OnRemoteFailure = context =>
                {
                    context.HandleResponse();
                    context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Vanta.Authentication")
                        .LogWarning("GitHub sign-in failed for request {TraceId}.", context.HttpContext.TraceIdentifier);
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return context.Response.WriteAsync("تعذر الدخول إلى بيئة التقييم.");
                };
            });
        AddGitHubLinkAuthentication(builder);
        builder.Services.AddAuthorization();
        builder.Services.AddHealthChecks().AddCheck<ManagementReadiness>("management", timeout: TimeSpan.FromSeconds(3));
        builder.Services.AddAntiforgery(settings => settings.Cookie.SecurePolicy = CookieSecurePolicy.Always);

        var app = builder.Build();
        if (keyCertificate is not null)
            app.Lifetime.ApplicationStopped.Register(keyCertificate.Dispose);
        if (!development)
            app.UseHsts();
        app.Use(async (context, next) =>
        {
            if (!development && !context.Request.IsHttps)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next(context);
        });
        app.UseHealthChecks("/health");
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            var requiresTenant = context.GetEndpoint()?.Metadata.GetMetadata<TenantEndpoint>() is not null;
            var legacyHome = context.Request.Path == "/" && organizationId != Guid.Empty && context.User.Identity?.IsAuthenticated == true;
            if (!requiresTenant && !legacyHome)
            {
                await next(context);
                return;
            }

            var hasRoute = Guid.TryParse(context.Request.RouteValues["organization"]?.ToString(), out var route);
            var id = hasRoute ? route : organizationId;
            var access = context.RequestServices.GetRequiredService<Sc02AccessStore>();
            if (id == Guid.Empty || await Membership(context, access, id) is null)
            {
                if (legacyHome)
                    await next(context);
                else
                    context.Response.StatusCode = hasRoute || id == Guid.Empty ? 404 : 403;
                return;
            }
            var current = context.RequestServices.GetRequiredService<WebTenant>();
            var token = context.RequestAborted;
            var legacy = id == organizationId ? context.RequestServices.GetService<NpgsqlDataSource>() : null;
            if (legacy is not null && await access.IsTenantReadyAsync(id, new NpgsqlConnectionStringBuilder(legacy.ConnectionString).Database!, token))
                current.Bind(legacy, owns: false);
            else if (await context.RequestServices.GetRequiredService<TenantDirectory>().OpenAsync(id, worker: false, token) is { } source)
                current.Bind(source, owns: true);
            if (requiresTenant && current.Database is null)
            {
                context.Response.StatusCode = 503;
                return;
            }
            await next(context);
        });
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (TenantDatabaseUnavailableException) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            }
            catch (PostgresException ex) when (ex.ConstraintName == "work_job_pending_capacity"
                && ex.SqlState == PostgresErrorCodes.CheckViolation && !context.Response.HasStarted)
            {
                await Page("<p>بلغت المؤسسة سعة المهام المعلّقة. حاول بعد اكتمال بعض المهام.</p>", 429)
                    .ExecuteAsync(context);
            }
        });
        app.UseAntiforgery();
        app.Use(async (context, next) =>
        {
            if (context.GetEndpoint() is not null && IsSessionInteraction(context)
                && TrySession(context.User, out var account, out var session)
                && context.Items[SessionValidationTime] is DateTime validatedAt)
            {
                context.Response.OnStarting(async () =>
                {
                    if (context.Response.StatusCode is >= 200 and < 400)
                    {
                        var access = context.RequestServices.GetRequiredService<Sc02AccessStore>();
                        try
                        {
                            await access.RecordSessionActivityAsync(account, session, validatedAt, context.RequestAborted);
                        }
                        catch (NpgsqlException error)
                        {
                            var reason = error is PostgresException postgres ? postgres.SqlState : error.GetType().Name;
                            app.Logger.LogWarning("Session activity was not saved ({Reason}).", reason);
                        }
                    }
                });
            }
            await next(context);
        });

        app.MapGet("/signin", (string? returnUrl) =>
        {
            const string invitationPath = "/invitations/";
            var destination = returnUrl?.StartsWith(invitationPath, StringComparison.Ordinal) == true
                && Guid.TryParse(returnUrl[invitationPath.Length..], out var invitation) ? $"{invitationPath}{invitation}" : "/";
            return Results.Challenge(new AuthenticationProperties { RedirectUri = destination }, ["GitHub"]);
        });
        app.MapGet("/", async (HttpContext context, IAntiforgery antiforgery, Sc02AccessStore access, WebTenant tenant) =>
        {
            if (context.User.Identity?.IsAuthenticated != true)
                return Page(SignInPage);
            if (organizationId == Guid.Empty || tenant.Database is null)
                return Results.Redirect("/organizations");
            var member = await Membership(context, access, organizationId);
            if (member is null || !TrySession(context.User, out var account, out _))
                return Results.Redirect("/organizations");
            var run = "";
            if (member.CanRun && scopeId is { } configuredScope)
            {
                var draft = await access.GetOrCreateDraftAsync(account, organizationId, configuredScope, revision, context.RequestAborted);
                var fields = $"{Token(antiforgery.GetAndStoreTokens(context))}<input type='hidden' name='requestKey' value='{draft.RequestKey}'>";
                run = $"<section class='preset'><h2>النطاق المُعدّ مسبقًا</h2><p><bdi>{draft.ScopeId}</bdi> · الإصدار {draft.ScopeRevision}</p>"
                    + $"<form method='post' action='/assessments'>{fields}<button>تشغيل التقييم أو متابعة الطلب الحالي</button></form>"
                    + $"<form method='post' action='/assessments/new'>{fields}<button>تهيئة طلب جديد</button></form></section>";
            }
            else if (await access.ReadDraftAsync(account, organizationId, null, context.RequestAborted) is { } pendingDraft
                && await context.RequestServices.GetRequiredService<Sc02AssessmentJobStore>().FindAuthorizedReplayAsync(account, pendingDraft.Request, context.RequestAborted) is AssessmentAdmission.Accepted replay)
            {
                run = $"<p><a href='/organizations/{organizationId}/assessments/{replay.JobId}'>استرجاع التقييم المقبول</a></p>";
            }
            return Page($"<h1>تقييم المستودع</h1>{run}" + Workflows(organizationId, member)
                + "<p><a href='/assessments/recovery'>استرجاع طلب سابق</a></p>");
        });
        app.MapGet("/assessments/recovery", async (HttpContext context, IAntiforgery antiforgery,
            Sc02AccessStore access, Sc02AssessmentJobStore jobs) =>
        {
            var member = await Membership(context, access, organizationId);
            if (member is null)
                return Results.StatusCode(403);
            var token = context.RequestAborted;
            var account = member.Requester.AccountId;
            var drafts = await access.ReadInactiveDraftsAsync(account, organizationId, token);
            var replays = await jobs.FindAuthorizedReplaysAsync(account, drafts.Select(draft => draft.Request), token);
            var formToken = antiforgery.GetAndStoreTokens(context);
            var entries = new System.Text.StringBuilder();
            foreach (var draft in drafts)
            {
                var key = draft.Request.RequestKey;
                if (replays.TryGetValue(key, out var replay))
                {
                    if (replay is AssessmentAdmission.Accepted accepted)
                        entries.Append($"<li><a href='/organizations/{organizationId}/assessments/{accepted.JobId}'>عرض طلب مقبول <bdi>{key}</bdi></a></li>");
                }
                else if (member.CanRun && draft.CanSubmit)
                {
                    var fields = $"{Token(formToken)}<input type='hidden' name='requestKey' value='{key}'>";
                    entries.Append($"<li><form method='post' action='/assessments'>{fields}<button>استكمال الطلب <bdi>{key}</bdi></button></form></li>");
                }
            }
            var list = entries.Length == 0 ? "<p>لا توجد طلبات سابقة متاحة للاسترجاع.</p>" : $"<ul>{entries}</ul>";
            return Page($"<h1>استرجاع طلب سابق</h1>{list}<a href='/'>العودة</a>");
        }).RequireAuthorization().WithMetadata(new TenantEndpoint());
        app.MapPost("/assessments", async (HttpContext context, [FromForm] Guid requestKey, Sc02AccessStore access,
            WebTenant tenant, Sc02AssessmentJobStore jobs) =>
        {
            var member = await Membership(context, access, organizationId);
            if (member is null || !TrySession(context.User, out var account, out _))
                return Results.StatusCode(403);
            try
            {
                if (requestKey == Guid.Empty)
                    return Results.BadRequest();
                var draft = await access.ReadDraftAsync(account, organizationId, requestKey, context.RequestAborted);
                if (draft is null)
                    return member.CanRun ? Results.Conflict() : Results.StatusCode(403);
                var request = draft.Request;
                var previous = await jobs.FindAuthorizedReplayAsync(member.Requester.AccountId, request, context.RequestAborted);
                if (ReplayOrDenial(organizationId, "Assessment", member, previous) is { } response)
                    return response;
                if (!draft.CanSubmit)
                    return Results.Conflict();
                await using var cmd = tenant.Source.CreateCommand("""
                    SELECT c.connection_id, c.github_organization_id FROM assessment_scope s
                    JOIN github_connection c ON c.connection_id = s.connection_id
                    WHERE s.scope_id = @scope AND s.revision = @revision AND c.status = 'Active'
                    """);
                cmd.Parameters.AddWithValue("scope", request.ScopeId);
                cmd.Parameters.AddWithValue("revision", request.ScopeRevision);
                Guid connectionId;
                long githubOwnerId;
                await using (var row = await cmd.ExecuteReaderAsync(context.RequestAborted))
                {
                    if (!await row.ReadAsync(context.RequestAborted))
                        return Results.Conflict("نطاق التقييم غير متاح.");
                    (connectionId, githubOwnerId) = (row.GetGuid(0), row.GetInt64(1));
                }
                if (!await access.IsLinkedAsync(organizationId, connectionId, githubOwnerId, context.RequestAborted))
                    return Results.Conflict();
                var result = await jobs.AcceptAuthorizedAsync(member.Requester, request, context.RequestAborted, connectionId, githubOwnerId);
                return result is AssessmentAdmission.Accepted accepted
                    ? Results.Redirect($"/organizations/{organizationId}/assessments/{accepted.JobId}") : Results.Conflict("نطاق التقييم أو السياسة غير متاح.");
            }
            catch (NpgsqlException ex) when (ex.IsTransient)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return Page("<p>قبول الطلب غير مؤكد. عد إلى صفحة التقييم وأرسل الطلب الحالي مجددًا.</p><a href='/'>العودة إلى التقييم</a>");
            }
        }).RequireAuthorization().WithMetadata(new TenantEndpoint());
        app.MapPost("/assessments/new", async (HttpContext context, [FromForm] Guid requestKey, Sc02AccessStore access) =>
        {
            if (await Membership(context, access, organizationId) is not { CanRun: true }
                || !TrySession(context.User, out var account, out _))
                return Results.StatusCode(403);
            await access.ResetDraftAsync(account, organizationId, requestKey, context.RequestAborted);
            return Results.Redirect("/");
        }).RequireAuthorization().WithMetadata(new TenantEndpoint());
        app.MapPost("/signout", async (HttpContext context, [FromForm] string confirmation, Sc02AccessStore access) =>
        {
            if (confirmation != "yes" || !TrySession(context.User, out var account, out var session))
                return Results.BadRequest();
            await access.RevokeSessionAsync(account, session, context.RequestAborted);
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/");
        }).RequireAuthorization();

        var tenantRoutes = app.MapGroup("/organizations/{organization:guid}")
            .RequireAuthorization().WithMetadata(new TenantEndpoint());
        MapOrganizationRoutes(app, tenantRoutes);
        MapGitHubConnectionRoutes(tenantRoutes, config);
        MapAssessmentHistory(tenantRoutes);
        MapAssessmentReviewRoutes(tenantRoutes);
        MapJobActions(tenantRoutes);
        MapFindingRoutes(tenantRoutes);
        MapRepairRoutes(tenantRoutes);
        MapPolicyRoutes(tenantRoutes);
        MapAssessmentScopeRoutes(tenantRoutes);
        return app;
    }

    private static async ValueTask<object?> RequireOrganizationAdmin(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        var organization = Guid.Parse(context.Request.RouteValues["organization"]!.ToString()!);
        var access = context.RequestServices.GetRequiredService<Sc02AccessStore>();
        return await Membership(context, access, organization) is { Role: "Admin" }
            ? await next(invocation) : Results.NotFound();
    }

    private static async Task<Sc02Membership?> Membership(HttpContext context, Sc02AccessStore access, Guid organization)
    {
        var member = TrySession(context.User, out var account, out _)
            ? await access.GetMembershipAsync(organization, account, context.RequestAborted) : null;
        // Presentation only. Each authorization check still reads the current membership.
        context.Items[typeof(Workspace)] = member is null ? null : new Workspace(organization, member);
        return member;
    }

    private static bool IsSessionInteraction(HttpContext context)
    {
        var request = context.Request;
        // Successful form posts and user-activated page navigations keep a session active.
        return (HttpMethods.IsPost(request.Method)
                && context.Features.Get<IAntiforgeryValidationFeature>() is { IsValid: true })
            || (HttpMethods.IsGet(request.Method) && request.Headers["Sec-Fetch-Mode"] == "navigate"
                && request.Headers["Sec-Fetch-User"] == "?1");
    }

    private static bool TrySession(ClaimsPrincipal? user, out Guid account, out Guid session)
    {
        session = default;
        return Guid.TryParse(user?.FindFirstValue(ClaimTypes.NameIdentifier), out account)
            && Guid.TryParse(user?.FindFirstValue("vanta_session"), out session);
    }

    private static string VerdictLabel(string? verdict) => verdict switch
    {
        "Satisfied" => "مستوفى", "Violated" => "مخالف", "NotApplicable" => "غير منطبق", _ => "غير محسوم"
    };

    private static string VerdictBadge(string? verdict)
    {
        var tone = verdict switch
        {
            "Satisfied" => "pass", "Violated" => "fail", "NotApplicable" => "neutral", _ => "pending"
        };
        return $"<span class='badge {tone}'>{VerdictLabel(verdict)}</span>";
    }

    private static string ObservationSummary(JsonElement result)
    {
        var observed = result.GetProperty("observed");
        var check = result.GetProperty("check").GetString()!;
        return check switch
        {
            "SC-01" => $"اشتراط Pull Request · {FormatRestriction(observed)}",
            "SC-03" => $"منع Force Push · {FormatRestriction(observed)}",
            "SC-10" => observed.ValueKind == JsonValueKind.Number
                ? $"اعتماد الاستثناءات · عدد الاستثناءات غير المعتمدة المثبتة {observed.GetInt32()}"
                : "اعتماد الاستثناءات في قواعد الفرع",
            "SC-02" => $"الحد المطلوب {result.GetProperty("required").GetInt32()} · العدد المثبت {(observed.ValueKind == JsonValueKind.Null ? "غير معروف" : observed.GetInt32().ToString())}",
            _ => $"<span>المطلوب · <bdi>{DescribeValue(result.GetProperty("required"))}</bdi></span>"
                + $"<span>المشاهد · <bdi>{DescribeValue(observed, check == "SC-19" ? "visibility" : null)}</bdi></span>"
        };
    }

    private static string RenderResult(JsonElement result, JsonElement? original)
    {
        var check = result.GetProperty("check").GetString()!;
        var verdict = VerdictBadge(result.GetProperty("verdict").GetString());
        var actorNote = check is "SC-01" or "SC-03" ? "<p>يصف الحكم إعداد الفرع. تظهر تغطية الاستثناءات في الأدلة.</p>" : "";
        var reason = ReadingLimitLabel(result.GetProperty("reason").GetString()!);
        var explanation = Encode(result.GetProperty("explanation").GetString()!);
        var baseline = original is { } prior
            ? $"<p>في التقييم الأصلي · {ObservationSummary(prior)}</p>" : "";
        var repoId = Encode(result.GetProperty("repositoryId").ToString());
        var repo = result.GetProperty("repositoryName").GetString() is { } name ? $"{Encode(name)} ({repoId})" : repoId;
        var branch = CatalogCheckSettings.IsRepositoryCheck(check) ? ""
            : $" · الفرع <bdi>{Encode(result.GetProperty("branch").GetString()!)}</bdi>";
        return $"""
            <section class="decision">
              <div class="row"><h2>{ScopeCheckLabel(check)}</h2>{verdict}</div>
              <p>المستودع <bdi>{repo}</bdi>{branch}</p>
              <p class="meta">نُشر {FormatObservedAt(result.GetProperty("publishedAt").GetDateTime().ToUniversalTime())} · نسخة السياسة <bdi>{result.GetProperty("policyVersionId").GetGuid()}</bdi></p>
              {baseline}<p class="observation">في هذا التقييم · {ObservationSummary(result)}</p>
              <p><strong>سبب الحكم</strong> · {reason}</p>
              <p class="meta" dir="auto">{explanation}</p>{actorNote}
              <a href='#evidence'>قراءات هذا التقييم وحدودها ↓</a>
            </section>
            """;
    }

    private static string RenderReadings(JsonElement evidence)
    {
        if (evidence.ValueKind != JsonValueKind.Array || evidence.GetArrayLength() == 0)
            return "<h2 id='evidence'>الأدلة</h2><p>لا تتوفر قراءة محفوظة لهذه النتيجة.</p>";
        var goals = string.Concat(evidence.EnumerateArray().Where(item => item.GetProperty("source").GetString() == "RepairGoals")
            .Select(item =>
            {
                var fields = item.GetProperty("fields");
                return $"<h2>القرارات التي توقعتها الخطة</h2>{RenderRepairGoals(fields.GetProperty("expectedGoals"))}"
                    + $"<h2>القرارات بعد إعادة القراءة</h2>{RenderRepairGoals(fields.GetProperty("goals"))}";
            }));
        return $"{goals}<h2 id='evidence'>الأدلة</h2>" + string.Concat(evidence.EnumerateArray().Select(RenderEvidence));
    }

    private static string RenderEvidence(JsonElement item)
    {
        var readStatus = item.GetProperty("readStatus").GetString();
        var state = readStatus switch
        {
            "Succeeded" => "نجحت القراءة", "Failed" => "تعذرت القراءة", "Incomplete" => "قراءة ناقصة",
            "NotRead" => "لم يُقرأ المصدر", "Rejected" => "رُفضت القراءة",
            null => "حالة القراءة غير مسجلة", var status => Encode(status)
        };
        var limit = item.GetProperty("limitation").GetString();
        var coverage = item.GetProperty("coverageLimitation").GetString();
        var anchor = $"evidence-{item.GetProperty("evidenceId").GetGuid()}";
        var tone = readStatus == "Succeeded" ? "neutral" : "pending";
        return $"<section id='{anchor}' class='source'><div class='row'><h3><a href='#{anchor}'><bdi>{Encode(item.GetProperty("source").GetString()!)}</bdi></a></h3><span class='badge {tone}'>{state}</span></div>"
            + $"<p class='meta'>{FormatObservedAt(item.GetProperty("collectedAt").GetDateTime().ToUniversalTime())} · <bdi>{Encode(item.GetProperty("reference").GetString()!)}</bdi></p>"
            + (limit is null ? "" : $"<p>سبب التعذر · {ReadingLimitLabel(limit)}</p>")
            + (coverage is null ? "" : $"<p>حدود تغطية المصدر · {ReadingLimitLabel(coverage)}</p>")
            + $"<details><summary>ما سجّله المصدر</summary><p>{DescribeValue(item.GetProperty("fields"))}</p></details>"
            + $"<details><summary>الحقول المحفوظة (JSON)</summary><pre dir='ltr'>{Encode(JsonSerializer.Serialize(item, new JsonSerializerOptions { WriteIndented = true }))}</pre></details></section>";
    }

    private static string ReadingLimitLabel(string reason) => reason switch
    {
        "BypassActorsUnavailable" => "لم يعرض المصدر قائمة أصحاب الاستثناءات.",
        "SelectedRepositoryMembershipUnverified" or "SelectedRepositoryInventoryIncomplete" =>
            "تقتصر Actions على مستودعات مختارة. تعذّر إثبات عضوية هذا المستودع من القائمة المتاحة.",
        "TargetUnavailable" => "تعذرت قراءة الفرع المحدد في التقييم الأصلي.",
        "RulesetChangedDuringCollection" or "BranchProtectionChangedDuringCollection" =>
            "تغيّرت إعدادات الحماية أثناء جمع الأدلة.",
        "ConflictingEvidence" => "تعارضت القراءات المستخدمة لتقييم الإعداد.",
        "CatalogRequirementMet" => "تطابق الدليل مع شرط السياسة.",
        "CatalogRequirementViolated" => "أثبت الدليل مخالفة شرط السياسة.",
        "CatalogEvidenceIncomplete" => "قد تغيّر القراءة المفقودة الحكم.",
        "CatalogRequirementNotApplicable" => "ثبت غياب شرط انطباق الفحص على هذا النطاق.",
        "HttpError" => "تعذّر الحصول على البيانات المطلوبة من GitHub.",
        _ => $"<bdi>{Encode(reason)}</bdi>"
    };

    private static string FormatRestriction(JsonElement observed) => observed.ValueKind switch
    {
        JsonValueKind.True => "الشرط مفعّل",
        JsonValueKind.False => "الشرط غير مفعّل",
        _ => "تعذّر التحقق من الشرط"
    };

    private static string Token(AntiforgeryTokenSet token) =>
        $"<input type='hidden' name='{Encode(token.FormFieldName)}' value='{Encode(token.RequestToken!)}'>";

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
