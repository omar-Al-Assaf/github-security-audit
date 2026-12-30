using System.Net.Http.Headers;
using System.Text.Json;

namespace Vanta.GitHub;

public sealed record GitHubAccount(long Id, string Login);

public sealed partial class GitHubDirectory(HttpClient http)
{
    private static readonly Uri Api = new("https://api.github.com/");

    public async Task<GitHubAccount?> FindAccountAsync(string login, CancellationToken token)
    {
        if (!IsLogin(login))
            return null;
        var response = await ReadAsync(new Uri(Api, "users/" + login), null, token);
        return response is { } page ? ReadAccount(page.Body) : null;
    }

    private async Task<(JsonElement Body, string[] Links)?> ReadAsync(Uri address, string? accessToken, CancellationToken token)
    {
        if (!Api.IsBaseOf(address))
            return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.UserAgent.ParseAdd("Vanta");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        if (accessToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri is { } actual && actual != address)
                return null;
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            return (document.RootElement.Clone(), response.Headers.TryGetValues("Link", out var links) ? links.ToArray() : []);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
    }

    private static GitHubAccount? ReadAccount(JsonElement value) =>
        GetId(value, "id") is > 0 and var id && GetText(value, "login") is { } name && IsLogin(name) ? new(id, name) : null;
    private static bool IsLogin(string value) => value.Length > 0 && value.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');
    private static JsonElement Field(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property) ? property : default;
    private static string? GetText(JsonElement value, string key) => Field(value, key) is { ValueKind: JsonValueKind.String } property
        ? property.GetString() : null;
    private static long? GetId(JsonElement value, string key) => Field(value, key) is { ValueKind: JsonValueKind.Number } property
        && property.TryGetInt64(out var id) ? id : null;
}
