using System.Text.RegularExpressions;

namespace Vanta.GitHub;

internal static class GitHubPagination
{
    // Keep only numeric selectors in evidence. Opaque cursor values are request-only.
    internal static string EvidenceReference(Uri uri)
    {
        var pagination = string.Join("&", uri.Query.TrimStart('?').Split('&')
            .Where(parameter => Regex.IsMatch(parameter, @"\A(?:page|per_page)=[0-9]+\z")));
        return uri.AbsolutePath + (pagination.Length > 0 ? "?" + pagination : "");
    }

    // Null on success denotes the last page. Callers validate the target against their own endpoint.
    internal static bool TryGetNextTarget(IEnumerable<string> links, out string? next)
    {
        next = null;
        foreach (var header in links)
        {
            foreach (var link in Regex.Split(header, @",\s*(?=<)"))
            {
                var match = Regex.Match(link, """^\s*<([^<>]+)>\s*;\s*(?i:rel)="([^"]+)"\s*$""");
                if (!match.Success)
                    return false;

                var relations = match.Groups[2].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!relations.Contains("next", StringComparer.OrdinalIgnoreCase))
                    continue;

                if (next is not null)
                    return false;
                next = match.Groups[1].Value;
            }
        }
        return true;
    }
}
