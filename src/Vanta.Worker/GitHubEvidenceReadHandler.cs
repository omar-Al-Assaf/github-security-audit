namespace Vanta.Worker;

internal sealed class GitHubEvidenceReadHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method != HttpMethod.Get
            || request.RequestUri is not { IsAbsoluteUri: true, Scheme: "https", Host: "api.github.com",
                IsDefaultPort: true, UserInfo.Length: 0 })
            throw new InvalidOperationException("GitHub evidence requests must be GET requests to the GitHub API.");

        return base.SendAsync(request, token);
    }
}
