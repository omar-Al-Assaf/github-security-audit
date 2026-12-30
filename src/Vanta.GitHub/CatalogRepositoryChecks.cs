using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Vanta.GitHub;

public sealed partial class GitHubRepositoryReader
{
    public async Task<RepositoryReadResult> RunCatalogRepositoryCheckAsync(GitHubRepositoryTarget target, string reference,
        string check, JsonElement requirement, GitHubReadSession session, CancellationToken token,
        IReadOnlyList<BranchRestrictionRead>? workflow = null)
    {
        var readings = new CatalogCollection(this, session, token);
        var uri = RepositoryUri(target);
        var metadata = await readings.Read(uri);
        if (VerifyRepository(metadata, target) is { } rejected)
            return rejected;
        var visibility = ReadString(Property(metadata.Data, "visibility"));
        var branchName = check == "SC-24" ? PinnedBranchName(reference) : null;
        if (branchName is not null)
        {
            if (!IsBranchName(ReadString(Property(metadata.Data, "default_branch"))))
                return new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse);
            var branch = await ReadBranchAtVerifiedRepositoryAsync(target, session, branchName, token);
            if (branch.Verification is not RepositoryReadResult.VerifiedBranch)
                return branch.Verification;
            readings.Evidence.Add(SourceRead("Branch", branch.Read!, new { Reference = reference }, null));
        }

        JsonElement? observed = null;
        CatalogVerdict judgment;
        var at = DateTimeOffset.UtcNow;
        switch (check)
        {
            case "SC-18":
            {
                var ids = requirement.GetProperty("approvedWriteKeyIds").EnumerateArray().Select(id => id.GetInt64()).ToHashSet();
                judgment = await readings.Inventory(uri, target.RepositoryId, "/keys", "DeployKeys", row =>
                {
                    var id = CatalogId(row, "id");
                    var readOnly = ReadBoolean(Property(row, "read_only"));
                    return new(id, id is null ? null : ids.Contains(id.Value) ? true : readOnly,
                        new { Id = id, ReadOnly = readOnly });
                });
                break;
            }
            case "SC-19":
                observed = visibility is null ? null : ToCatalogJson(visibility);
                judgment = visibility is "public" or "private" or "internal"
                    ? CatalogVerdict.Compare(visibility == requirement.GetProperty("visibility").GetString())
                    : CatalogVerdict.Unknown("RepositoryVisibilityUnavailable");
                break;
            case "SC-20":
                judgment = await readings.Inventory(uri, target.RepositoryId, "/hooks", "Webhooks", row =>
                {
                    var id = CatalogId(row, "id");
                    var active = ReadBoolean(Property(row, "active"));
                    var settings = Property(row, "config");
                    var url = ReadString(Property(settings, "url"));
                    var scheme = Uri.TryCreate(url, UriKind.Absolute, out var address) ? address.Scheme : null;
                    var ssl = Property(settings, "insecure_ssl");
                    bool? verifiesTls = (ReadString(ssl) ?? (ssl.ValueKind == JsonValueKind.Number ? ssl.GetRawText() : null)) switch
                    {
                        "0" => true, "1" => false, _ => null
                    };
                    bool? meets = active == false ? true : active is null ? null
                        : scheme is not null && scheme != "https" || verifiesTls == false ? false
                        : scheme == "https" && verifiesTls == true ? true : null;
                    return new(id, id.HasValue ? meets : null, new { Id = id, Active = active, Scheme = scheme, VerifiesTls = verifiesTls });
                });
                break;
            case "SC-21":
            case "SC-22":
            {
                var status = FeatureStatus(metadata.Data, check);
                observed = status is null ? null : ToCatalogJson(status);
                judgment = status is not null
                    ? CatalogVerdict.Compare(status == "enabled") : CatalogVerdict.Unknown("SecurityFeatureStateUnavailable");
                break;
            }
            case "SC-23":
            {
                var enabled = await readings.Read(new Uri(uri.AbsoluteUri + "/vulnerability-alerts"));
                var configured = enabled.Read.StatusCode == HttpStatusCode.NoContent
                    && enabled.Read.Failure?.Reason == RepositoryReadFailure.HttpError;
                if (configured)
                    enabled = enabled with { Read = enabled.Read with { Failure = null } };
                readings.Add("DependabotConfiguration", enabled, new { Enabled = configured ? (bool?)true : null },
                    configured ? null : "DependabotEnablementUnverified");
                if (!configured)
                {
                    judgment = CatalogVerdict.Unknown("DependabotEnablementUnverified");
                    break;
                }
                var deadlines = requirement.GetProperty("maxAgeDays");
                var states = requirement.GetProperty("states").EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
                judgment = await readings.Inventory(uri, target.RepositoryId, "/dependabot/alerts", "DependabotAlerts", row =>
                {
                    var id = CatalogId(row, "number");
                    var state = ReadString(Property(row, "state"));
                    var severity = ReadString(Property(Property(row, "security_advisory"), "severity"));
                    var created = CatalogTimestamp(row, "created_at");
                    var age = created is { } time && time <= at ? (at - time).TotalDays : (double?)null;
                    var knownState = state is "open" or "fixed" or "dismissed" or "auto_dismissed";
                    var knownSeverity = severity is "low" or "medium" or "high" or "critical";
                    var limit = knownSeverity && deadlines.TryGetProperty(severity!, out var deadline) ? deadline.GetInt32() : (int?)null;
                    bool? meets = id is null || !knownState ? null : !states.Contains(state!) ? true
                        : !knownSeverity ? null : limit is null ? true : age is { } days ? days <= limit : null;
                    return new(id, meets, new { Number = id, State = state, Severity = severity, CreatedAt = created,
                        AgeDays = age, DeadlineDays = limit, EvaluatedAt = at });
                });
                break;
            }
            case "SC-24":
                judgment = await ReadCodeScanningAsync(readings, uri, target.RepositoryId, reference, requirement, at);
                break;
            default:
                judgment = await ReadActionsAssessmentAsync(readings, uri, target, visibility, check, requirement, workflow);
                break;
        }

        if (session.RateLimit is null)
        {
            var confirmation = await readings.Read(uri);
            if (VerifyRepository(confirmation, target) is { } identityChanged)
            {
                if (identityChanged.Reason != RepositoryReadFailure.RateLimited)
                    return identityChanged;
                readings.Add("RepositoryIdentity", confirmation, new { target.RepositoryId, target.OwnerId },
                    "RepositoryConfirmationRateLimited");
            }
            else
            {
                var confirmedVisibility = ReadString(Property(confirmation.Data, "visibility"));
                if (branchName is not null && (!IsBranchName(ReadString(Property(confirmation.Data, "default_branch")))
                    || (await ReadBranchAtVerifiedRepositoryAsync(target, session, branchName, token)).Verification
                        is not RepositoryReadResult.VerifiedBranch))
                    return session.RateLimit ?? new RepositoryReadResult.Rejected(RepositoryReadFailure.ConflictingEvidence);
                var featureCheck = check is "SC-21" or "SC-22";
                var latest = featureCheck ? FeatureStatus(confirmation.Data, check) : null;
                if (confirmedVisibility != visibility || featureCheck && latest != (observed is { } initial ? ReadString(initial) : null))
                {
                    judgment = CatalogVerdict.Unknown(confirmedVisibility != visibility
                        ? "RepositoryVisibilityChangedDuringCollection" : "SecurityFeatureStateChangedDuringCollection");
                    readings.Add("RepositoryConfirmation", confirmation, new
                    {
                        target.RepositoryId, target.OwnerId, Visibility = confirmedVisibility,
                        Observed = check == "SC-19" ? confirmedVisibility : latest
                    });
                }
            }
        }
        if (session.RateLimit is { } rateLimit)
        {
            // These inventories can prove a violation from a row already read from the verified repository.
            if (judgment.Verdict != ApprovalCheckVerdict.Violated || check is not ("SC-18" or "SC-20" or "SC-23"))
                return rateLimit;
            judgment = judgment with { Complete = false, Limitation = judgment.Limitation ?? "RepositoryConfirmationRateLimited" };
        }
        readings.Add("RepositoryIdentity", metadata, new { target.RepositoryId, target.OwnerId, Visibility = visibility, Observed = observed },
            judgment.Limitation);
        if (judgment.Observed is { } collected)
            observed = collected;
        if (observed is null && judgment.Verdict != ApprovalCheckVerdict.Inconclusive)
            observed = ToCatalogJson(new { Outcome = judgment.Verdict.ToString() });
        var scope = new GitHubBranchScope(target.RepositoryId, target.OwnerId, reference);
        return new RepositoryReadResult.CatalogRun(check, scope, judgment.Verdict, judgment.Complete, requirement, observed,
            readings.Evidence, judgment.Verdict == ApprovalCheckVerdict.Inconclusive ? readings.Retry : null, judgment.Limitation);
    }

    private static string? FeatureStatus(JsonElement metadata, string check)
    {
        var feature = check == "SC-21" ? "secret_scanning" : "secret_scanning_push_protection";
        var status = ReadString(Property(Property(Property(metadata, "security_and_analysis"), feature), "status"));
        return status is "enabled" or "disabled" ? status : null;
    }

    private static async Task<CatalogVerdict> ReadCodeScanningAsync(CatalogCollection readings, Uri repository, long repositoryId,
        string reference, JsonElement requirement, DateTimeOffset now)
    {
        var category = requirement.GetProperty("category").GetString();
        var toolName = ReadString(Property(requirement, "toolName"));
        var toolGuid = ReadString(Property(requirement, "toolGuid"));
        var maximumDays = requirement.GetProperty("maxAgeDays").GetInt32();
        CodeScanAnalysis? mostRecent = null, latestSuccess = null;
        var conflictingLatest = false;
        var inventory = await readings.Inventory(repository, repositoryId, "/code-scanning/analyses", "CodeScanningAnalyses", row =>
        {
            var id = CatalogId(row, "id");
            var readRef = ReadString(Property(row, "ref"));
            var readCategory = ReadString(Property(row, "category"));
            var tool = Property(row, "tool");
            var readTool = ReadString(Property(tool, toolGuid is null ? "name" : "guid"));
            var differentTool = readTool is not null && !string.Equals(readTool, toolGuid ?? toolName,
                toolGuid is null ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            if (readRef is not null && readRef != reference || readCategory is not null && readCategory != category || differentTool)
                return new(id, true, new { Id = id, Matched = false }, OutsidePolicy: true);
            if (readRef is null || readCategory is null || readTool is null)
                return new(id, null, new { Id = id, Matched = (bool?)null });
            var created = CatalogTimestamp(row, "created_at");
            var rawCommit = ReadString(Property(row, "commit_sha"));
            var commit = rawCommit is { Length: 40 or 64 } && rawCommit.All(char.IsAsciiHexDigit) ? rawCommit : null;
            var error = ReadString(Property(row, "error"));
            var warningPresent = ReadString(Property(row, "warning")) is { } warning ? warning.Length != 0 : (bool?)null;
            var errorPresent = error is null ? (bool?)null : error.Length != 0;
            var valid = id.HasValue && created is { } at && at <= now && errorPresent.HasValue && commit is not null;
            if (valid)
            {
                var analysis = new CodeScanAnalysis(id!.Value, created!.Value, errorPresent!.Value, warningPresent);
                if (mostRecent is null || analysis.Created > mostRecent.Created)
                    conflictingLatest = false;
                else if (analysis.Created == mostRecent.Created && analysis.Failed != mostRecent.Failed)
                    conflictingLatest = true;
                if (analysis.PreferredTo(mostRecent)) mostRecent = analysis;
                if (!analysis.Failed && analysis.PreferredTo(latestSuccess)) latestSuccess = analysis;
            }
            return new(id, valid ? true : null, new { Id = id, Matched = true, CreatedAt = created, ErrorPresent = errorPresent,
                WarningPresent = warningPresent, CommitSha = commit });
        }, "ref=" + Uri.EscapeDataString(reference));
        if (!inventory.Complete)
            return CatalogVerdict.Unknown("CodeScanningInventoryIncomplete");
        if (conflictingLatest)
            return CatalogVerdict.Unknown("ConflictingLatestAnalyses");
        if (mostRecent is null)
            return CatalogVerdict.Compare(false, ToCatalogJson(new { MatchingAnalyses = 0 }));
        var days = (now - mostRecent.Created).TotalDays;
        return CatalogVerdict.Compare(!mostRecent.Failed && days <= maximumDays,
            ToCatalogJson(new { mostRecent.Id, mostRecent.Created, mostRecent.Failed, mostRecent.WarningPresent, AgeDays = days,
                LatestSuccess = latestSuccess is null ? null : new { latestSuccess.Id, latestSuccess.Created } }));
    }

    private static RepositoryReadResult.Rejected? VerifyRepository(CatalogRead response, GitHubRepositoryTarget target)
    {
        if (response.Read.Failure is { } failure)
            return failure;
        return (CatalogId(response.Data, "id"), CatalogId(Property(response.Data, "owner"), "id")) switch
        {
            (null, _) or (_, null) => new(RepositoryReadFailure.InvalidResponse),
            (var repository, _) when repository != target.RepositoryId => new(RepositoryReadFailure.RepositoryIdMismatch),
            (_, var owner) when owner != target.OwnerId => new(RepositoryReadFailure.OwnerIdMismatch),
            _ => null
        };
    }

    private static long? CatalogId(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var id) && id > 0 ? id : null;

    private static DateTimeOffset? CatalogTimestamp(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } text && text.TryGetDateTimeOffset(out var time) ? time : null;

    private static JsonElement ToCatalogJson<T>(T value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    private sealed record CodeScanAnalysis(long Id, DateTimeOffset Created, bool Failed, bool? WarningPresent)
    {
        // Id selects a stable representative, never the verdict between conflicting outcomes.
        public bool PreferredTo(CodeScanAnalysis? other) =>
            other is null || Created > other.Created || Created == other.Created && Id > other.Id;
    }
    private sealed record CatalogRead(JsonElement Data, GitHubEvidenceRead Read, IReadOnlyList<string> Links);
    private sealed record CatalogItem(long? Id, bool? Meets, object Fields, bool OutsidePolicy = false);
    private sealed record CatalogVerdict(ApprovalCheckVerdict Verdict, bool Complete, string? Limitation, JsonElement? Observed)
    {
        public static CatalogVerdict Compare(bool meets, JsonElement? observed = null) =>
            new(RequirementVerdict(meets), true, null, observed);
        public static CatalogVerdict Unknown(string reason) => new(ApprovalCheckVerdict.Inconclusive, false, reason, null);
        public static CatalogVerdict NotApplicable(string reason) => new(ApprovalCheckVerdict.NotApplicable, true, null,
            ToCatalogJson(new { Reason = reason }));
    }

    private sealed class CatalogCollection(GitHubRepositoryReader reader, GitHubReadSession session, CancellationToken token)
    {
        public List<BranchRestrictionRead> Evidence { get; } = [];
        public RepositoryReadResult.Rejected? Retry { get; private set; }

        public async Task<CatalogRead> Read(Uri uri)
        {
            var (payload, error, links, at, status) = await reader.ReadJsonAsync<JsonDocument>(uri, session, token, apiVersion: "2026-03-10");
            using (payload)
            {
                if (Retry?.Reason != RepositoryReadFailure.RateLimited
                    && (error?.Reason == RepositoryReadFailure.RateLimited || IsTransportOrServerError(error)))
                    Retry = error;
                var reference = GitHubPagination.EvidenceReference(uri);
                return new(payload?.RootElement.Clone() ?? default, new(reference, at, [], status, error), links);
            }
        }

        public void Add(string source, CatalogRead reading, object fields, string? limitation = null) =>
            Evidence.Add(SourceRead(source, reading.Read, fields, limitation ?? reading.Read.Failure?.Reason.ToString(), limitation));

        public async Task<CatalogVerdict> Inventory(Uri repository, long repositoryId, string suffix,
            string source, Func<JsonElement, CatalogItem> select, string? query = null)
        {
            var first = new Uri(repository.AbsoluteUri + suffix + "?per_page=100" + (query is null ? "" : "&" + query));
            var numeric = "/repositories/" + repositoryId.ToString(CultureInfo.InvariantCulture) + suffix;
            var cursors = suffix == "/dependabot/alerts" ? new HashSet<string>(StringComparer.Ordinal) : null;
            var pageNumber = 0;
            var items = new Dictionary<long, (bool? Meets, string Fields)>();
            var conflicts = new HashSet<long>();
            var complete = true;
            for (Uri? page = first; page is not null;)
            {
                var read = await Read(page);
                if (read.Data.ValueKind != JsonValueKind.Array)
                {
                    Add(source, read, new { Items = Array.Empty<object>() }, "InventoryPageUnavailable");
                    complete = false;
                    break;
                }
                var rows = read.Data.EnumerateArray().Select(select).ToArray();
                var pageComplete = true;
                foreach (var row in rows)
                {
                    if (row.Id is not long id)
                    {
                        pageComplete &= row.OutsidePolicy;
                        continue;
                    }
                    var entry = (row.Meets, ToCatalogJson(row.Fields).GetRawText());
                    if (!items.TryAdd(id, entry) && items[id] != entry)
                        conflicts.Add(id);
                    pageComplete &= row.Meets.HasValue;
                }
                var validLink = TryReadNextPage(read.Links, first.AbsolutePath, numeric, ++pageNumber, out page, query, cursors);
                complete &= pageComplete && validLink;
                Add(source, read, new { Items = rows.Select(row => row.Fields).ToArray() },
                    !validLink ? "InvalidInventoryContinuation" : pageComplete ? null : "InventoryEntryUnavailable");
            }
            complete &= conflicts.Count == 0;
            var failures = items.Where(pair => !conflicts.Contains(pair.Key) && pair.Value.Meets == false).Select(pair => pair.Key).Order().ToArray();
            var summary = ToCatalogJson(new { ObservedCount = items.Count, ViolatingIds = failures });
            return failures.Length > 0 ? new(ApprovalCheckVerdict.Violated, complete,
                complete ? null : "InventoryIncomplete", summary)
                : complete ? CatalogVerdict.Compare(true, summary) : CatalogVerdict.Unknown("InventoryIncomplete");
        }
    }
}
