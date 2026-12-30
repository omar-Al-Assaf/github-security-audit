using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vanta.GitHub;

public sealed record GitHubRepositoryTarget(string Owner, string Repository, long RepositoryId, long OwnerId);

public sealed record GitHubBranchScope(long RepositoryId, long OwnerId, string Reference);

public sealed record AppliedBranchRule(
    string Type, long RulesetId, string SourceType, string Source, int? RequiredApprovingReviewCount)
{
    internal string? CatalogParameterKey { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RepairLimitation { get; init; }
}

public sealed record GitHubEvidenceRead(string Reference, DateTime CollectedAt, IReadOnlyList<AppliedBranchRule> Rules,
    HttpStatusCode? StatusCode = null, RepositoryReadResult.Rejected? Failure = null, bool? Protected = null,
    int? ObservedApprovalCount = null, bool? ClassicProtectionEnabled = null)
{
    public string ReadStatus => Failure is null ? "Succeeded"
        : StatusCode == HttpStatusCode.OK ? "Incomplete"
        : StatusCode is null && Failure.StatusCode == HttpStatusCode.Unauthorized ? "NotRead" : "Failed";
}

public sealed class GitHubReadSession(string token, Func<CancellationToken, Task<string?>>? refresh = null)
{
    public RepositoryReadResult.Rejected? RateLimit { get; internal set; }
    internal bool RefreshDenied { get; private set; }
    internal string Token { get; private set; } = !string.IsNullOrWhiteSpace(token)
        ? token : throw new ArgumentException("Expected an installation token.", nameof(token));

    internal async Task<bool> TryRefreshAsync(CancellationToken cancellationToken)
    {
        var renew = Interlocked.Exchange(ref refresh, null);
        if (renew is null)
            return false;
        if (await renew(cancellationToken) is not { } replacement)
        {
            RefreshDenied = true;
            return false;
        }
        Token = replacement;
        return true;
    }
}

public enum RepositoryReadFailure
{
    HttpError,
    TransportError,
    InvalidResponse,
    RepositoryIdMismatch,
    OwnerIdMismatch,
    ConflictingEvidence,
    RateLimited
}

public abstract record RepositoryReadResult
{
    private RepositoryReadResult() { }

    public sealed record Located(GitHubRepositoryTarget Target) : RepositoryReadResult;

    public sealed record Verified(string DefaultBranch) : RepositoryReadResult;

    public sealed record VerifiedBranch(string Reference) : RepositoryReadResult;

    public sealed record BranchRules(GitHubBranchScope Scope, IReadOnlyList<AppliedBranchRule> Rules,
        Rejected? CoverageFailure) : RepositoryReadResult;

    // An absent count without a coverage failure represents a confirmed absence of a count requirement.
    public sealed record ClassicProtection(GitHubBranchScope Scope, int? RequiredApprovingReviewCount,
        Rejected? CoverageFailure) : RepositoryReadResult;

    public sealed record ApprovalCheckRun(ApprovalCheckResult Judgment, BranchRules Rulesets,
        ClassicProtection ClassicEvidence) : RepositoryReadResult
    {
        public IReadOnlyList<GitHubEvidenceRead> RulesetReads { get; init; } = [];
        public GitHubEvidenceRead? ClassicRead { get; init; }
        public IReadOnlyList<GitHubEvidenceRead> BranchReads { get; init; } = [];
        public Rejected? RetryableCoverageFailure { get; init; }
    }

    public sealed record BranchRestrictionRun(BranchRestriction Restriction, BranchRestrictionResult Judgment,
        IReadOnlyList<BranchRestrictionRead> Evidence) : RepositoryReadResult
    {
        public Rejected? RetryableCoverageFailure { get; init; }
    }

    public sealed record RulesetBypassRun(GitHubBranchScope Scope, ApprovalCheckVerdict Verdict, bool Complete,
        int ConfirmedViolations, IReadOnlyList<BranchRestrictionRead> Evidence, Rejected? RetryableCoverageFailure)
        : RepositoryReadResult;

    public sealed record CatalogRun(string CheckId, GitHubBranchScope Scope, ApprovalCheckVerdict Verdict, bool Complete,
        JsonElement Expected, JsonElement? Observed, IReadOnlyList<BranchRestrictionRead> Evidence,
        Rejected? RetryableCoverageFailure = null, string? Limitation = null) : RepositoryReadResult;

    public sealed record Rejected(RepositoryReadFailure Reason, HttpStatusCode? StatusCode = null,
        DateTimeOffset? RetryNotBefore = null, bool UsesFallbackDelay = false)
        : RepositoryReadResult;
}

public sealed partial class GitHubRepositoryReader(HttpClient httpClient)
{
    private static readonly Uri GitHubApi = new("https://api.github.com/");
    private const string BranchReferencePrefix = "refs/heads/";

    public Task<RepositoryReadResult> RunApprovalCheckAsync(GitHubRepositoryTarget target, string installationToken,
        string pinnedReference, int requiredApprovals, CancellationToken cancellationToken = default) =>
        RunApprovalCheckAsync(target, new GitHubReadSession(installationToken), pinnedReference, requiredApprovals, cancellationToken);

    public Task<RepositoryReadResult> ReadBranchAsync(GitHubRepositoryTarget target, string installationToken,
        string? pinnedReference = null, CancellationToken cancellationToken = default) =>
        ReadBranchAsync(target, new GitHubReadSession(installationToken), pinnedReference, cancellationToken);

    public async Task<RepositoryReadResult> ReadAsync(GitHubRepositoryTarget target, string installationToken,
        CancellationToken cancellationToken = default) =>
        (await ReadRepositoryObservationAsync(target, new GitHubReadSession(installationToken), cancellationToken)).Result;

    public async Task<RepositoryReadResult> RunApprovalCheckAsync(
        GitHubRepositoryTarget target,
        GitHubReadSession session,
        string pinnedReference,
        int requiredApprovals,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pinnedReference);
        ArgumentOutOfRangeException.ThrowIfNegative(requiredApprovals);

        var before = await ReadBranchObservationAsync(target, session, pinnedReference, cancellationToken);
        if (before.Verification is not RepositoryReadResult.VerifiedBranch verified)
            return before.Verification;

        var scope = new GitHubBranchScope(target.RepositoryId, target.OwnerId, verified.Reference);
        var (rulesets, rulesetReads) = await ReadRulesForVerifiedBranchAsync(target, scope, session, cancellationToken);
        if (rulesets.CoverageFailure is { Reason: RepositoryReadFailure.RateLimited } rulesRateLimit)
            return rulesRateLimit;

        var (classic, classicRead) = await ReadClassicProtectionForVerifiedBranchAsync(target, scope, session, cancellationToken);
        if (classic.CoverageFailure is { Reason: RepositoryReadFailure.RateLimited } classicRateLimit)
            return classicRateLimit;
        var after = await ReadBranchObservationAsync(target, session, scope.Reference, cancellationToken);
        if (after.Verification is not RepositoryReadResult.VerifiedBranch)
            return after.Verification;

        IReadOnlyList<GitHubEvidenceRead> branchReads = [];
        if (ProtectionChanged(before, after))
        {
            classic = new RepositoryReadResult.ClassicProtection(scope, null,
                new RepositoryReadResult.Rejected(RepositoryReadFailure.ConflictingEvidence));
            branchReads = [before.Read!, after.Read!];
        }
        else if (ConfirmsClassicAbsence(classic.CoverageFailure, before, after, rulesets))
        {
            classic = new RepositoryReadResult.ClassicProtection(scope, null, null);
            branchReads = [before.Read!, after.Read!];
        }

        var judgment = PullRequestApprovalCheck.Evaluate(scope, requiredApprovals, rulesets, classic);
        return new RepositoryReadResult.ApprovalCheckRun(judgment, rulesets, classic)
        {
            RulesetReads = rulesetReads,
            ClassicRead = classicRead,
            BranchReads = branchReads,
            RetryableCoverageFailure = RetryableFailure(judgment.Verdict, rulesets.CoverageFailure,
                classicRead.Failure, rulesetReads)
        };
    }

    private static RepositoryReadResult.Rejected? RetryableFailure(ApprovalCheckVerdict verdict,
        RepositoryReadResult.Rejected? rulesFailure, RepositoryReadResult.Rejected? classicFailure,
        IReadOnlyList<GitHubEvidenceRead> rulesReads)
    {
        if (verdict != ApprovalCheckVerdict.Inconclusive)
            return null;

        return rulesReads.Select(read => read.Failure).Append(rulesFailure).Append(classicFailure)
            .FirstOrDefault(IsTransportOrServerError);
    }

    private static bool IsTransportOrServerError(RepositoryReadResult.Rejected? failure) =>
        failure?.Reason == RepositoryReadFailure.TransportError || (int?)failure?.StatusCode >= 500;

    private static ApprovalCheckVerdict RequirementVerdict(bool? satisfied) => satisfied switch
    {
        true => ApprovalCheckVerdict.Satisfied,
        false => ApprovalCheckVerdict.Violated,
        null => ApprovalCheckVerdict.Inconclusive
    };

    private static bool ConfirmsClassicAbsence(RepositoryReadResult.Rejected? failure, BranchObservation before,
        BranchObservation after, RepositoryReadResult.BranchRules rulesets) =>
        failure?.StatusCode == HttpStatusCode.NotFound && before.Protected == false && after.Protected == false
        && rulesets.CoverageFailure is null && rulesets.Rules.Count == 0;

    private static bool ProtectionChanged(BranchObservation before, BranchObservation after) =>
        before.Protected is { } first && after.Protected is { } last && first != last
        || before.ClassicProtectionEnabled is { } initial && after.ClassicProtectionEnabled is { } final && initial != final;

    public async Task<RepositoryReadResult> ReadClassicProtectionAsync(GitHubRepositoryTarget target, string installationToken,
        string? pinnedReference = null, CancellationToken cancellationToken = default)
    {
        var session = new GitHubReadSession(installationToken);
        var branch = await ReadBranchAsync(target, session, pinnedReference, cancellationToken);
        if (branch is not RepositoryReadResult.VerifiedBranch verified)
            return branch;

        var scope = new GitHubBranchScope(target.RepositoryId, target.OwnerId, verified.Reference);
        var (evidence, _) = await ReadClassicProtectionForVerifiedBranchAsync(target, scope, session, cancellationToken);
        var failure = await VerifyEvidenceScopeAsync(target, scope, session, evidence.CoverageFailure, cancellationToken);
        return failure is null ? evidence : failure;
    }

    private async Task<(RepositoryReadResult.ClassicProtection Evidence, GitHubEvidenceRead Read)> ReadClassicProtectionForVerifiedBranchAsync(
        GitHubRepositoryTarget target, GitHubBranchScope scope, GitHubReadSession session, CancellationToken cancellationToken)
    {
        var (protection, failure, read) = await ReadClassicAsync(target, scope, session, cancellationToken);
        var count = protection is null ? null : ReadApprovalCount(protection.PullRequestReviews);
        if (count is null && protection?.PullRequestReviews.ValueKind != JsonValueKind.Null)
            failure ??= new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse);
        return (new RepositoryReadResult.ClassicProtection(scope, count, failure),
            read with { Failure = failure, ObservedApprovalCount = count });
    }

    private async Task<(ClassicProtectionPayload? Payload, RepositoryReadResult.Rejected? Failure, GitHubEvidenceRead Read)>
        ReadClassicAsync(GitHubRepositoryTarget target, GitHubBranchScope scope, GitHubReadSession session,
            CancellationToken cancellationToken)
    {
        var branchName = scope.Reference[BranchReferencePrefix.Length..];
        var uri = new Uri(BranchUri(target, branchName).AbsoluteUri + "/protection");
        var (protection, failure, _, collected, status) = await ReadJsonAsync<ClassicProtectionPayload>(uri, session,
            cancellationToken);
        return (protection, failure, new GitHubEvidenceRead(uri.AbsolutePath, collected, [], status, failure));
    }

    public async Task<RepositoryReadResult> ReadBranchRulesAsync(GitHubRepositoryTarget target, string installationToken,
        string? pinnedReference = null, CancellationToken cancellationToken = default)
    {
        var session = new GitHubReadSession(installationToken);
        var branch = await ReadBranchAsync(target, session, pinnedReference, cancellationToken);
        if (branch is not RepositoryReadResult.VerifiedBranch verified)
            return branch;

        var scope = new GitHubBranchScope(target.RepositoryId, target.OwnerId, verified.Reference);
        var (evidence, _) = await ReadRulesForVerifiedBranchAsync(target, scope, session, cancellationToken);
        var failure = await VerifyEvidenceScopeAsync(target, scope, session, evidence.CoverageFailure, cancellationToken);
        return failure is null ? evidence : failure;
    }

    private async Task<RepositoryReadResult.Rejected?> VerifyEvidenceScopeAsync(
        GitHubRepositoryTarget target, GitHubBranchScope scope, GitHubReadSession session,
        RepositoryReadResult.Rejected? coverageFailure, CancellationToken cancellationToken)
    {
        if (coverageFailure is { Reason: RepositoryReadFailure.RateLimited })
            return coverageFailure;

        var result = await ReadBranchAsync(target, session, scope.Reference, cancellationToken);
        return result as RepositoryReadResult.Rejected;
    }

    private enum ReviewProjection { None, Count, Repair }

    private async Task<(RepositoryReadResult.BranchRules Evidence, IReadOnlyList<GitHubEvidenceRead> Reads)> ReadRulesForVerifiedBranchAsync(
        GitHubRepositoryTarget target, GitHubBranchScope scope, GitHubReadSession session, CancellationToken cancellationToken,
        ReviewProjection reviews = ReviewProjection.Count, string? catalogCheck = null, HashSet<string>? policyContexts = null)
    {
        var (rules, failure, conflicts, reads) = await ReadRulesPagesAsync(target, scope, session, cancellationToken, reviews, catalogCheck, policyContexts);
        if (conflicts.Count == 0 || failure is { Reason: RepositoryReadFailure.RateLimited })
            return (new RepositoryReadResult.BranchRules(scope, rules.Values.ToList().AsReadOnly(), failure), reads);

        var (retryRules, retryFailure, retryConflicts, retryReads) =
            await ReadRulesPagesAsync(target, scope, session, cancellationToken, reviews, catalogCheck, policyContexts);
        reads.AddRange(retryReads);
        foreach (var (key, rule) in retryRules)
            if (rules.TryGetValue(key, out var earlier) && earlier != rule)
                retryConflicts.Add(key);

        IEnumerable<AppliedBranchRule> candidates = retryRules.Values;
        if (retryFailure is not null)
        {
            // A partial retry can add independent evidence but cannot resolve an earlier conflict.
            retryConflicts.UnionWith(conflicts);
            candidates = rules.Values.Union(retryRules.Values);
        }
        else if (retryConflicts.Count != 0)
            retryFailure = new RepositoryReadResult.Rejected(RepositoryReadFailure.ConflictingEvidence);

        var confirmed = candidates.Where(rule => !retryConflicts.Contains((rule.RulesetId, rule.Type)));
        return (new RepositoryReadResult.BranchRules(scope, confirmed.ToList().AsReadOnly(), retryFailure), reads);
    }

    private async Task<(Dictionary<(long Id, string Type), AppliedBranchRule> Rules, RepositoryReadResult.Rejected? Failure,
        HashSet<(long Id, string Type)> Conflicts, List<GitHubEvidenceRead> Reads)> ReadRulesPagesAsync(
        GitHubRepositoryTarget target, GitHubBranchScope scope, GitHubReadSession session, CancellationToken cancellationToken,
        ReviewProjection reviews, string? catalogCheck, HashSet<string>? policyContexts)
    {
        var branchName = scope.Reference[BranchReferencePrefix.Length..];
        var rulesPath = "/rules/branches/" + Uri.EscapeDataString(branchName);
        var firstPage = new Uri(RepositoryUri(target).AbsoluteUri + rulesPath + "?per_page=100");
        // Pagination can use a repository-ID path even when the initial request used the repository name.
        var numericPath = "/repositories/" + target.RepositoryId.ToString(CultureInfo.InvariantCulture) + rulesPath;
        var reads = new List<GitHubEvidenceRead>();
        var rules = new Dictionary<(long Id, string Type), AppliedBranchRule>();
        var conflicts = new HashSet<(long Id, string Type)>();
        RepositoryReadResult.Rejected? coverageFailure = null;

        for (Uri? page = firstPage; page is not null;)
        {
            var (payload, failure, links, collected, status) = await ReadJsonAsync<RulePayload?[]>(page, session,
                cancellationToken);
            var observed = new List<AppliedBranchRule>();
            var reference = GitHubPagination.EvidenceReference(page);
            if (payload is null)
            {
                coverageFailure = failure ?? new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse);
                reads.Add(new GitHubEvidenceRead(reference, collected, observed, status, coverageFailure));
                break;
            }

            RepositoryReadResult.Rejected? pageFailure = null;
            foreach (var rule in payload)
            {
                if (rule?.RulesetId is not > 0 || string.IsNullOrWhiteSpace(rule.Type)
                    || string.IsNullOrWhiteSpace(rule.SourceType) || string.IsNullOrWhiteSpace(rule.Source))
                {
                    pageFailure ??= new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse);
                    continue;
                }

                var needsCount = reviews != ReviewProjection.None && rule.Type == "pull_request";
                var count = needsCount ? ReadApprovalCount(rule.Parameters) : null;
                if (needsCount && count is null)
                    pageFailure ??= new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse);

                var key = (rule.RulesetId.Value, rule.Type);
                var observation = new AppliedBranchRule(rule.Type, rule.RulesetId.Value, rule.SourceType, rule.Source, count)
                {
                    RepairLimitation = reviews == ReviewProjection.Repair && needsCount ? ReviewLimitation(rule.Parameters, count) : null,
                    CatalogParameterKey = catalogCheck is not null && rule.Type == CatalogBranchRuleType(catalogCheck)
                        ? CatalogParameterKey(catalogCheck, ReadCatalogRuleParameters(catalogCheck, rule.Parameters), policyContexts) : null
                };
                observed.Add(observation);
                if (conflicts.Contains(key))
                    continue;

                if (rules.TryAdd(key, observation) || rules[key] == observation)
                    continue;

                rules.Remove(key);
                conflicts.Add(key);
            }

            var validLink = TryReadNextPage(links, firstPage.AbsolutePath, numericPath, reads.Count + 1, out page);
            if (!validLink)
                pageFailure ??= new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse);
            reads.Add(new GitHubEvidenceRead(reference, collected, observed, status, pageFailure));
            coverageFailure ??= pageFailure;
            if (!validLink)
                break;
        }

        return (rules, coverageFailure, conflicts, reads);
    }

    public async Task<RepositoryReadResult> ReadBranchAsync(GitHubRepositoryTarget target, GitHubReadSession session,
        string? pinnedReference = null, CancellationToken cancellationToken = default) =>
        (await ReadBranchObservationAsync(target, session, pinnedReference, cancellationToken)).Verification;

    private sealed record BranchObservation(RepositoryReadResult Verification, bool? Protected = null,
        GitHubEvidenceRead? Read = null, string? DefaultBranch = null, GitHubEvidenceRead? RepositoryRead = null)
    {
        public bool? ClassicProtectionEnabled => Read?.ClassicProtectionEnabled;
    }

    private async Task<BranchObservation> ReadBranchObservationAsync(
        GitHubRepositoryTarget target,
        GitHubReadSession session,
        string? pinnedReference = null,
        CancellationToken cancellationToken = default)
    {
        var pinnedName = pinnedReference is null ? null : PinnedBranchName(pinnedReference);
        var (repository, metadata) = await ReadRepositoryObservationAsync(target, session, cancellationToken);
        if (repository is not RepositoryReadResult.Verified verified)
            return new(repository, RepositoryRead: metadata);

        var branch = await ReadBranchAtVerifiedRepositoryAsync(target, session, pinnedName ?? verified.DefaultBranch, cancellationToken);
        return branch with { DefaultBranch = verified.DefaultBranch, RepositoryRead = metadata };
    }

    private static string PinnedBranchName(string pinnedReference) =>
        pinnedReference.StartsWith(BranchReferencePrefix, StringComparison.Ordinal)
            && IsBranchName(pinnedReference[BranchReferencePrefix.Length..])
            ? pinnedReference[BranchReferencePrefix.Length..]
            : throw new ArgumentException("Expected a full branch reference under refs/heads/.", nameof(pinnedReference));

    private async Task<BranchObservation> ReadBranchAtVerifiedRepositoryAsync(GitHubRepositoryTarget target,
        GitHubReadSession session, string branchName, CancellationToken cancellationToken)
    {
        var branchUri = BranchUri(target, branchName);
        var (branch, failure, _, collected, status) = await ReadJsonAsync<BranchPayload>(branchUri, session, cancellationToken);
        if (failure is not null)
            return new(failure);

        if (!string.Equals(branch?.Name, branchName, StringComparison.Ordinal))
            return new(new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse));

        return new(new RepositoryReadResult.VerifiedBranch(BranchReferencePrefix + branchName), branch!.Protected,
            new GitHubEvidenceRead(branchUri.AbsolutePath, collected, [], status, Protected: branch.Protected,
                ClassicProtectionEnabled: ReadBoolean(Property(branch.Protection, "enabled"))));
    }

    public async Task<RepositoryReadResult> LocateRepositoryAsync(long repositoryId, long ownerId,
        GitHubReadSession session, CancellationToken token)
    {
        var uri = new Uri(GitHubApi, "repositories/" + repositoryId.ToString(CultureInfo.InvariantCulture));
        var (repository, failure, _, _, _) = await ReadJsonAsync<RepositoryIdentity>(uri, session, token);
        if (failure is not null)
            return failure;
        if (repository?.Id is not > 0 || repository.Owner?.Id is not > 0
            || repository.Name is not { } name || repository.Owner.Login is not { } login
            || !IsRepositoryPathName(name) || !IsRepositoryPathName(login))
            return new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse);
        if (repository.Id != repositoryId)
            return new RepositoryReadResult.Rejected(RepositoryReadFailure.RepositoryIdMismatch);
        if (repository.Owner.Id != ownerId)
            return new RepositoryReadResult.Rejected(RepositoryReadFailure.OwnerIdMismatch);
        return new RepositoryReadResult.Located(new(login, name, repositoryId, ownerId));
    }

    private static bool IsRepositoryPathName(string name) => name.Length > 0 && name is not ("." or "..")
        && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private sealed record RepositoryIdentity(long? Id, string? Name, OwnerPayload? Owner);

    private async Task<(RepositoryReadResult Result, GitHubEvidenceRead Evidence)> ReadRepositoryObservationAsync(
        GitHubRepositoryTarget target,
        GitHubReadSession session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(target.RepositoryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(target.OwnerId);

        var uri = RepositoryUri(target);
        var (repository, failure, _, collected, status) = await ReadJsonAsync<RepositoryPayload>(uri, session, cancellationToken,
            requireExactAddress: false); // Only this read accepts a renamed path and verifies both numeric identities.
        if (failure is null)
        {
            if (repository?.Id is not > 0 || repository.Owner?.Id is not > 0 || !IsBranchName(repository.DefaultBranch))
                failure = new(RepositoryReadFailure.InvalidResponse);
            else if (repository.Id != target.RepositoryId)
                failure = new(RepositoryReadFailure.RepositoryIdMismatch);
            else if (repository.Owner.Id != target.OwnerId)
                failure = new(RepositoryReadFailure.OwnerIdMismatch);
        }
        var evidence = new GitHubEvidenceRead(uri.AbsolutePath, collected, [], status, failure);
        return failure is null ? (new RepositoryReadResult.Verified(repository!.DefaultBranch!), evidence) : (failure, evidence);
    }

    private async Task<(T? Payload, RepositoryReadResult.Rejected? Failure, IReadOnlyList<string> Links, DateTime CollectedAt, HttpStatusCode? Status)>
        ReadJsonAsync<T>(Uri requestUri, GitHubReadSession session, CancellationToken cancellationToken,
            bool requireExactAddress = true, string? apiVersion = null) where T : class
    {
        if (session.RateLimit is { } limit)
            return (null, limit, [], DateTime.UtcNow, null);
        if (session.RefreshDenied)
            return (null, new(RepositoryReadFailure.HttpError, HttpStatusCode.Unauthorized), [], DateTime.UtcNow, null);

        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.UserAgent.ParseAdd("Vanta");
            if (apiVersion is not null)
                request.Headers.Add("X-GitHub-Api-Version", apiVersion);

            HttpStatusCode? status = null;
            try
            {
                using var response = await httpClient.SendAsync(request, cancellationToken);
                status = response.StatusCode;
                var responseUri = response.RequestMessage?.RequestUri ?? requestUri;
                if (!GitHubApi.IsBaseOf(responseUri) || (requireExactAddress && responseUri != requestUri))
                    return (null, new(RepositoryReadFailure.InvalidResponse), [], DateTime.UtcNow, status);

                if (status == HttpStatusCode.OK)
                {
                    var payload = await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken);
                    var links = response.Headers.TryGetValues("Link", out var values) ? values.ToArray() : [];
                    return (payload, null, links, DateTime.UtcNow, status);
                }
                if (status != HttpStatusCode.Unauthorized)
                {
                    var failure = await ClassifyHttpFailureAsync(response, cancellationToken);
                    if (failure.Reason == RepositoryReadFailure.RateLimited)
                        session.RateLimit = failure;
                    return (null, failure, [], DateTime.UtcNow, status);
                }
            }
            catch (JsonException)
            {
                return (null, new(RepositoryReadFailure.InvalidResponse), [], DateTime.UtcNow, status);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException
                || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return (null, new(RepositoryReadFailure.TransportError), [], DateTime.UtcNow, status);
            }

            if (!await session.TryRefreshAsync(cancellationToken))
                return (null, new(RepositoryReadFailure.HttpError, status), [], DateTime.UtcNow, status);
        }
    }

    public static async Task<RepositoryReadResult.Rejected> ClassifyHttpFailureAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = response.StatusCode;
        var error = new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, status);
        if (status is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
            return error;

        var retryAfter = response.Headers.RetryAfter;
        var quotaExhausted = response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
            && remaining.FirstOrDefault() == "0";
        if (status == HttpStatusCode.Forbidden && retryAfter is null && !quotaExhausted)
        {
            try
            {
                var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
                if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("message", out var message)
                    || message.ValueKind != JsonValueKind.String
                    || !message.GetString()!.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase))
                    return error;
            }
            catch (JsonException)
            {
                return error;
            }
        }

        var now = DateTimeOffset.UtcNow;
        var retryAt = retryAfter?.Date ?? (retryAfter?.Delta is { } delay ? now + delay : null);
        if (quotaExhausted && response.Headers.TryGetValues("X-RateLimit-Reset", out var resets)
            && long.TryParse(resets.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            var quotaReset = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (retryAt is null || quotaReset > retryAt)
                retryAt = quotaReset;
        }

        var fallback = retryAt is null || retryAt < now;
        return new RepositoryReadResult.Rejected(RepositoryReadFailure.RateLimited, status,
            fallback ? now.AddMinutes(1) : retryAt, fallback);
    }

    private static bool TryReadNextPage(IReadOnlyList<string> links, string namedPath, string numericPath,
        int currentPage, out Uri? next, string? filter = null, HashSet<string>? cursors = null)
    {
        next = null;
        if (!GitHubPagination.TryGetNextTarget(links, out var target))
            return false;
        if (target is null)
            return true;
        if (!Uri.TryCreate(target, UriKind.Absolute, out var candidate)
            || !GitHubApi.IsBaseOf(candidate) || candidate.UserInfo.Length != 0 || candidate.Fragment.Length != 0
            || candidate.Query.Length == 0 || (candidate.AbsolutePath != namedPath && candidate.AbsolutePath != numericPath))
            return false;

        // The first request always pins per_page=100. An omitted size restores GitHub's
        // default and changes the offsets, even if the next page number looks right.
        var fields = candidate.Query[1..].Split('&').ToList();
        if (!fields.Remove("per_page=100"))
            return false;
        if (filter is not null && fields.RemoveAll(field => field.StartsWith("ref=", StringComparison.Ordinal)
            && WebUtility.UrlDecode(field) == WebUtility.UrlDecode(filter)) != 1)
            return false;
        if (fields.Count != 1)
            return false;
        var selector = fields[0];
        if (cursors is not null && selector.StartsWith("after=", StringComparison.Ordinal))
        {
            var cursor = Uri.UnescapeDataString(selector[6..]);
            if (cursors.Count != currentPage - 1 || string.IsNullOrWhiteSpace(cursor) || !cursors.Add(cursor))
                return false;
        }
        else if (cursors is { Count: > 0 } || selector != "page=" + (currentPage + 1).ToString(CultureInfo.InvariantCulture))
            return false;

        next = candidate;
        return true;
    }

    private static int? ReadApprovalCount(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty("required_approving_review_count", out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0
            ? count
            : null;

    private static Uri RepositoryUri(GitHubRepositoryTarget target) =>
        new(GitHubApi, $"repos/{EncodePathSegment(target.Owner)}/{EncodePathSegment(target.Repository)}");

    private static Uri BranchUri(GitHubRepositoryTarget target, string branchName) =>
        new(RepositoryUri(target).AbsoluteUri + "/branches/" + Uri.EscapeDataString(branchName));

    private static bool IsBranchName([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..");

    private static string EncodePathSegment(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name is "." or ".." || name.Contains('/') || name.Contains('\\'))
            throw new ArgumentException("Expected a single GitHub path segment.", nameof(name));

        return Uri.EscapeDataString(name);
    }

    private sealed record RepositoryPayload(
        long? Id,
        OwnerPayload? Owner,
        [property: JsonPropertyName("default_branch")] string? DefaultBranch);

    private sealed record OwnerPayload(long? Id, string? Login);

    private sealed record BranchPayload(string? Name)
    {
        public JsonElement Protection { get; init; }
        [JsonPropertyName("protected")]
        public JsonElement ProtectedValue { get; init; }
        [JsonIgnore]
        public bool? Protected => ReadBoolean(ProtectedValue);
    }

    private sealed record ClassicProtectionPayload(
        [property: JsonPropertyName("required_pull_request_reviews")] JsonElement PullRequestReviews,
        [property: JsonPropertyName("enforce_admins")] JsonElement EnforceAdmins,
        [property: JsonPropertyName("allow_force_pushes")] JsonElement AllowForcePushes,
        [property: JsonPropertyName("allow_deletions")] JsonElement AllowDeletions,
        [property: JsonPropertyName("required_status_checks")] JsonElement RequiredStatusChecks);

    private sealed record RulePayload(
        string? Type,
        [property: JsonPropertyName("ruleset_id")] long? RulesetId,
        [property: JsonPropertyName("ruleset_source_type")] string? SourceType,
        [property: JsonPropertyName("ruleset_source")] string? Source,
        JsonElement Parameters);
}
