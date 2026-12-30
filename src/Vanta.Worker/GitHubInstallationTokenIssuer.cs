using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Vanta.GitHub;

namespace Vanta.Worker;

internal sealed class GitHubInstallationTokenException(RepositoryReadResult.Rejected failure) : Exception
{
    public RepositoryReadResult.Rejected Failure { get; } = failure;
}

public sealed record GitHubLabEvidenceScope(string ClientId, long InstallationId, long RepositoryId);

public sealed class GitHubInstallationToken(string value, bool hasLabAdministration)
{
    public string Value { get; } = value;
    public bool HasLabAdministration { get; } = hasLabAdministration;
}

public sealed class GitHubInstallationTokenIssuer(HttpClient http, string clientId, RSA signingKey,
    GitHubLabEvidenceScope? labEvidence = null)
{
    public string AppIdentity => clientId;

    public async Task<GitHubInstallationToken> GetTokenAsync(long installationId, long repositoryId,
        CancellationToken cancellationToken, string? checkId = null, bool repairTeamMembership = false,
        bool allowLabAdministration = true)
    {
        var canReadLabEvidence = allowLabAdministration && labEvidence is { InstallationId: > 0, RepositoryId: > 0 }
            && string.Equals(labEvidence.ClientId, clientId, StringComparison.Ordinal)
            && labEvidence.InstallationId == installationId && labEvidence.RepositoryId == repositoryId
            && (checkId == "SC-10" || repairTeamMembership);
        var permissions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["metadata"] = "read",
            ["contents"] = "read",
            ["administration"] = canReadLabEvidence ? "write" : "read"
        };
        var capability = checkId switch
        {
            "SC-11" or "SC-12" or "SC-13" or "SC-14" or "SC-15" or "SC-16" or "SC-17" => "organization_administration",
            "SC-20" => "repository_hooks",
            "SC-23" => "vulnerability_alerts",
            "SC-24" => "security_events",
            _ => repairTeamMembership ? "members" : null
        };
        if (capability is not null)
            permissions.Add(capability, "read");
        try
        {
            return await IssueWithOptionalGrantAsync();
        }
        catch (GitHubInstallationTokenException ex) when (canReadLabEvidence
            && ex.Failure.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            permissions["administration"] = "read";
            if (capability is not null)
                permissions[capability] = "read";
            return await IssueWithOptionalGrantAsync();
        }

        async Task<GitHubInstallationToken> IssueWithOptionalGrantAsync()
        {
            try
            {
                return await IssueAsync();
            }
            catch (GitHubInstallationTokenException ex) when (capability is not null
                && ex.Failure.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
            {
                // A missing optional grant should be visible as an unavailable source in the assessment.
                permissions.Remove(capability);
                return await IssueAsync();
            }
        }

        async Task<GitHubInstallationToken> IssueAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.github.com/app/installations/{installationId}/access_tokens");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GitHubAppAuthentication.CreateJwt(clientId, signingKey));
            request.Headers.UserAgent.ParseAdd("Vanta");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            if (capability is not null || canReadLabEvidence)
                request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
            request.Content = JsonContent.Create(new
            {
                repository_ids = new[] { repositoryId },
                permissions
            });
            try
            {
                using var response = await http.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    throw new GitHubInstallationTokenException(
                        await GitHubRepositoryReader.ClassifyHttpFailureAsync(response, cancellationToken));

                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (body.RootElement.ValueKind == JsonValueKind.Object
                    && body.RootElement.TryGetProperty("token", out var value)
                    && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { Length: > 0 } token && token.All(c => c is > ' ' and < (char)127))
                {
                    var hasLabAdministration = permissions["administration"] == "write"
                        && body.RootElement.TryGetProperty("permissions", out var granted) && granted.ValueKind == JsonValueKind.Object
                        && granted.TryGetProperty("administration", out var administration)
                        && administration.ValueKind == JsonValueKind.String && administration.GetString() == "write";
                    return new(token, hasLabAdministration);
                }

                throw new GitHubInstallationTokenException(new(RepositoryReadFailure.InvalidResponse));
            }
            catch (JsonException)
            {
                throw new GitHubInstallationTokenException(new(RepositoryReadFailure.InvalidResponse));
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                throw new GitHubInstallationTokenException(new(RepositoryReadFailure.TransportError));
            }
        }
    }
}
