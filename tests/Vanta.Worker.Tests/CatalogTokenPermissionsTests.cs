using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Vanta.Worker;

namespace Vanta.Worker.Tests;

public sealed class CatalogTokenPermissionsTests
{
    [Theory]
    [InlineData("GET", "https://api.github.com/repos/lab/repo/rulesets/30", true)]
    [InlineData("PATCH", "https://api.github.com/repos/lab/repo/rulesets/30", false)]
    [InlineData("GET", "https://other.example/repos/lab/repo/rulesets/30", false)]
    public async Task EvidenceTransportOnlySendsReadsToGitHub(string method, string address, bool allowed)
    {
        using var handler = new EvidenceTransport();
        using var http = new HttpClient(new GitHubEvidenceReadHandler(handler));
        using var request = new HttpRequestMessage(new HttpMethod(method), address);
        if (allowed)
        {
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => http.SendAsync(request));

        Assert.Equal(allowed, handler.Sent);
    }

    [Theory]
    [InlineData(true, "lab-app", 97, 45, "SC-10", false, "write")]
    [InlineData(true, "lab-app", 97, 45, "SC-03", true, "write")]
    [InlineData(false, "lab-app", 97, 45, "SC-10", false, "read")]
    [InlineData(true, "main-app", 97, 45, "SC-10", false, "read")]
    [InlineData(true, "lab-app", 98, 45, "SC-10", false, "read")]
    [InlineData(true, "lab-app", 97, 46, "SC-10", false, "read")]
    [InlineData(true, "lab-app", 97, 45, "SC-03", false, "read")]
    public async Task OnlyConfiguredLabEvidenceRequestsUseAdministrativeWrite(bool configured, string client,
        long installation, long repository, string check, bool repair, string expectedGrant)
    {
        var scope = configured ? new GitHubLabEvidenceScope("lab-app", 97, 45) : null;
        using var key = RSA.Create(2048);
        using var http = new HttpClient(new TokenRequests(installation, repository, (_, permissions) =>
        {
            Assert.Equal(expectedGrant, permissions.GetProperty("administration").GetString());
            Assert.All(permissions.EnumerateObject().Where(grant => grant.Name != "administration"),
                grant => Assert.Equal("read", grant.Value.GetString()));
            return HttpStatusCode.Created;
        }));
        var issuer = new GitHubInstallationTokenIssuer(http, client, key, scope);

        var token = await issuer.GetTokenAsync(installation, repository, default, check, repair);
        Assert.Equal("test-token", token.Value);
        Assert.Equal(expectedGrant == "write", token.HasLabAdministration);
    }

    [Theory]
    [InlineData("SC-10", false, "write", "read")]
    [InlineData("SC-03", true, "write,members", "write")]
    [InlineData("SC-03", true, "write,members", "write", "read,members")]
    [InlineData("SC-03", true, "write,members", "write", "read,members", "read")]
    public async Task RejectedLabGrantsRetryWithinTheSameScope(string check, bool repair, params string[] expected)
    {
        using var key = RSA.Create(2048);
        using var handler = new TokenRequests(97, 45, (attempt, permissions) =>
        {
            var grant = permissions.GetProperty("administration").GetString();
            if (permissions.TryGetProperty("members", out _))
                grant += ",members";
            Assert.Equal(expected[attempt - 1], grant);
            return attempt == expected.Length ? HttpStatusCode.Created : HttpStatusCode.UnprocessableEntity;
        });
        using var http = new HttpClient(handler);
        var issuer = new GitHubInstallationTokenIssuer(http, "lab-app", key, new GitHubLabEvidenceScope("lab-app", 97, 45));

        var token = await issuer.GetTokenAsync(97, 45, default, check, repair);
        Assert.Equal("test-token", token.Value);
        Assert.Equal(expected[^1] == "write", token.HasLabAdministration);
        Assert.Equal(expected.Length, handler.Requests);
    }

    [Theory]
    [InlineData("SC-11", "organization_administration", false)]
    [InlineData("SC-20", "repository_hooks", false)]
    [InlineData("SC-23", "vulnerability_alerts", false)]
    [InlineData("SC-24", "security_events", false)]
    [InlineData("SC-02", "members", true)]
    public async Task MissingOptionalReadGrantFallsBackToTheSameRepository(string check, string capability, bool repair)
    {
        using var key = RSA.Create(2048);
        using var handler = new GrantFixture(capability);
        using var http = new HttpClient(handler);
        var issuer = new GitHubInstallationTokenIssuer(http, "fixture", key);
        Assert.Equal("test-token", (await issuer.GetTokenAsync(97, 45, default, check, repairTeamMembership: repair)).Value);
        Assert.Equal(2, handler.Requests);
    }

    private sealed class GrantFixture(string capability) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/app/installations/97/access_tokens", request.RequestUri!.AbsolutePath);
            Assert.Equal("2026-03-10", Assert.Single(request.Headers.GetValues("X-GitHub-Api-Version")));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal(45L, Assert.Single(body.RootElement.GetProperty("repository_ids").EnumerateArray()).GetInt64());
            var permissions = body.RootElement.GetProperty("permissions");
            Assert.All(permissions.EnumerateObject(), grant => Assert.Equal("read", grant.Value.GetString()));
            if (++Requests == 1)
            {
                Assert.True(permissions.TryGetProperty(capability, out _));
                return new(HttpStatusCode.UnprocessableEntity);
            }
            Assert.False(permissions.TryGetProperty(capability, out _));
            return new(HttpStatusCode.Created) { Content = new StringContent("""{"token":"test-token"}""") };
        }
    }

    private sealed class TokenRequests(long installation, long repository,
        Func<int, JsonElement, HttpStatusCode> reply) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"https://api.github.com/app/installations/{installation}/access_tokens", request.RequestUri!.AbsoluteUri);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal(repository, Assert.Single(body.RootElement.GetProperty("repository_ids").EnumerateArray()).GetInt64());
            var permissions = body.RootElement.GetProperty("permissions");
            var status = reply(++Requests, permissions);
            return new(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { token = "test-token", permissions }))
            };
        }
    }

    private sealed class EvidenceTransport : HttpMessageHandler
    {
        public bool Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Sent = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
