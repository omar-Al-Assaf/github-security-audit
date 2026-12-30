using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vanta.GitHub;

public sealed record GitHubRepositoryEntry(long Id, string Name, string? DefaultBranch);
public sealed record GitHubInstallationCatalog(long InstallationId, long OwnerId, string Owner,
    IReadOnlyList<GitHubRepositoryEntry> Repositories, bool Complete, DateTime VerifiedAt);

public sealed partial class GitHubDirectory
{
    public async Task<IReadOnlyList<GitHubInstallationCatalog>?> ReadOwnerInstallationsAsync(string accessToken,
        long expectedUser, long appId, CancellationToken token)
    {
        var identity = await ReadAsync(new Uri(Api, "user"), accessToken, token);
        if (identity is null || ReadAccount(identity.Value.Body) is not { } actor || actor.Id != expectedUser)
            return null;
        var (installations, complete) = await ReadPagesAsync("user/installations", "installations", accessToken, token);
        if (!complete)
            return null;

        var result = new List<GitHubInstallationCatalog>();
        var seen = new HashSet<long>();
        foreach (var installation in installations)
        {
            if (!IsInstallation(installation, appId, out var id, out var owner))
                continue;
            if (!seen.Add(id))
                return null;
            var membership = await ReadAsync(new Uri(Api, $"orgs/{owner.Login}/memberships/{actor.Login}"), accessToken, token);
            if (membership is not { } permission || GetText(permission.Body, "role") != "admin"
                || GetText(permission.Body, "state") != "active" || GetId(Field(permission.Body, "user"), "id") != actor.Id)
                continue;
            result.Add(await ReadCatalogAsync($"user/installations/{id}/repositories", id, owner, accessToken, token));
        }
        return result;
    }

    public async Task<GitHubInstallationCatalog?> RefreshAsync(long installationId, long ownerId, long appId, string clientId,
        RSA signingKey, CancellationToken token)
    {
        var jwt = GitHubAppAuthentication.CreateJwt(clientId, signingKey);
        var verified = await ReadAsync(new Uri(Api, $"app/installations/{installationId}"), jwt, token);
        if (verified is not { } installation || !IsInstallation(installation.Body, appId, out var id, out var owner)
            || id != installationId || owner.Id != ownerId)
            return null;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Api, $"app/installations/{installationId}/access_tokens"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.UserAgent.ParseAdd("Vanta");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Content = JsonContent.Create(new { permissions = new { metadata = "read" } });
        try
        {
            using var response = await http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri is { } actual && actual != request.RequestUri)
                return null;
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            return GetText(body.RootElement, "token") is { Length: > 0 } installationToken
                && installationToken.All(character => character is > ' ' and < (char)127)
                ? await ReadCatalogAsync("installation/repositories", installationId, owner, installationToken, token) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<GitHubInstallationCatalog> ReadCatalogAsync(string path, long installation, GitHubAccount owner,
        string accessToken, CancellationToken token)
    {
        var (items, complete) = await ReadPagesAsync(path, "repositories", accessToken, token);
        var repositories = new Dictionary<long, GitHubRepositoryEntry>();
        foreach (var repository in items)
        {
            if (GetId(repository, "id") is not (> 0 and var id) || GetId(Field(repository, "owner"), "id") != owner.Id
                || GetText(repository, "name") is not { Length: > 0 } name)
            {
                complete = false;
                continue;
            }
            if (!repositories.TryAdd(id, new(id, name, GetText(repository, "default_branch"))))
                complete = false;
        }
        return new(installation, owner.Id, owner.Login, repositories.Values.OrderBy(repo => repo.Id).ToArray(), complete, DateTime.UtcNow);
    }

    private async Task<(List<JsonElement> Items, bool Complete)> ReadPagesAsync(string path, string key, string accessToken, CancellationToken token)
    {
        var first = new Uri(Api, path + "?per_page=100");
        var items = new List<JsonElement>();
        var visited = new HashSet<Uri>();
        long? count = null;
        for (Uri? address = first; address is not null;)
        {
            if (!Api.IsBaseOf(address) || address.AbsolutePath != first.AbsolutePath || !visited.Add(address))
                return (items, false);
            var page = await ReadAsync(address, accessToken, token);
            if (page is null || Field(page.Value.Body, key) is not { ValueKind: JsonValueKind.Array } rows)
                return (items, false);
            var reported = GetId(page.Value.Body, "total_count");
            if (reported is not null && count is not null && reported != count)
                return (items, false);
            count ??= reported;
            items.AddRange(rows.EnumerateArray());
            if (!GitHubPagination.TryGetNextTarget(page.Value.Links, out var next))
                return (items, false);
            if (next is null)
                break;
            if (!Uri.TryCreate(address, next, out address) || address.UserInfo.Length != 0 || address.Fragment.Length != 0)
                return (items, false);
        }
        return (items, count is null || items.Count == count);
    }

    private static bool IsInstallation(JsonElement installation, long appId, out long id, out GitHubAccount owner)
    {
        id = GetId(installation, "id") ?? 0;
        var account = Field(installation, "account");
        owner = ReadAccount(account)!;
        return id > 0 && GetId(installation, "app_id") == appId && owner is not null && GetText(account, "type") == "Organization"
            && Field(installation, "suspended_at").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
    }
}

public static class GitHubAppAuthentication
{
    public static string CreateJwt(string clientId, RSA key)
    {
        var now = DateTimeOffset.UtcNow;
        var header = Base64Url.EncodeToString("""{"alg":"RS256","typ":"JWT"}"""u8);
        var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = clientId, iat = now.AddSeconds(-60).ToUnixTimeSeconds(), exp = now.AddMinutes(5).ToUnixTimeSeconds()
        }));
        var unsigned = $"{header}.{payload}";
        var signature = key.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{unsigned}.{Base64Url.EncodeToString(signature)}";
    }
}
