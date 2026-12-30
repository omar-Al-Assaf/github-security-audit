using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed record Sc02AssessmentRequest(Guid RequestKey, Guid ScopeId, long ScopeRevision);
public sealed record ReverificationRequest(Guid RequestKey, Guid BaselineJobId, Guid? FindingId,
    Guid? PolicyVersionId = null, Guid? RepairPlanId = null);

public sealed record AssessmentRequester(Guid AccountId, Guid MembershipId, long AuthorizationVersion);

public abstract record AssessmentAdmission
{
    private AssessmentAdmission() { }

    public sealed record Accepted(Guid JobId, string Status, bool IsReplay) : AssessmentAdmission;
    public sealed record RequestConflict : AssessmentAdmission;
    public sealed record ScopeUnavailable : AssessmentAdmission;
}

// The caller routes to the authorized tenant database and authorizes the action or replay before calling this store.
public sealed partial class Sc02AssessmentJobStore(NpgsqlDataSource tenantDataSource)
{
    private readonly NpgsqlDataSource tenant = tenantDataSource;

    public async Task<AssessmentAdmission> AcceptAuthorizedAsync(AssessmentRequester requester, Sc02AssessmentRequest request,
        CancellationToken cancellationToken = default, Guid? authorizedConnectionId = null, long? authorizedOwnerId = null,
        bool group = false)
    {
        ArgumentNullException.ThrowIfNull(requester);
        ArgumentNullException.ThrowIfNull(request);
        if (requester.AccountId == Guid.Empty || requester.MembershipId == Guid.Empty
            || request.RequestKey == Guid.Empty || request.ScopeId == Guid.Empty)
            throw new ArgumentException("The requester and request must have valid IDs.");

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requester.AuthorizationVersion);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.ScopeRevision);

        var fingerprint = Fingerprint(request);
        await using var connection = await tenant.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        var existing = await FindExistingAsync(connection, transaction, requester.AccountId, request.RequestKey, fingerprint,
            cancellationToken);
        if (existing is not null)
            return existing;

        var scope = await ReadActiveScopeAsync(connection, transaction, request, authorizedConnectionId,
            authorizedOwnerId, cancellationToken);
        if (scope is null)
        {
            // The connection or scope can change while a competing acceptance commits.
            return await FindExistingAsync(connection, transaction, requester.AccountId, request.RequestKey, fingerprint,
                cancellationToken) ?? new AssessmentAdmission.ScopeUnavailable();
        }

        var jobId = Guid.NewGuid();
        Guid? runId = scope.Managed || group ? jobId : null;
        var entries = scope.Targets.Select((snapshot, index) => new
        {
            JobId = index == 0 ? jobId : Guid.NewGuid(),
            RequestKey = index == 0 ? request.RequestKey : Guid.NewGuid(),
            Snapshot = snapshot with { ScopeRunId = runId }
        });
        var runColumn = runId is null ? "" : ", scope_run_id";
        var runValue = runId is null ? "" : ", @run_id";
        var insertTarget = $$"""
            INSERT INTO work_job (job_id, kind, connection_id, scope_id, policy_version_id, requester_account_id,
                membership_id, operation, authorization_version, request_key, request_fingerprint, input_snapshot{{runColumn}})
            SELECT j."jobId", 'Assessment', @connection_id, @scope_id, @policy_version_id, @account_id,
                @membership_id, 'run_assessment', @authorization_version, j."requestKey", @fingerprint, j.snapshot{{runValue}}
            FROM targets j
            """;
        // Only the transaction that inserts the request receipt can insert its other jobs.
        await using var insert = new NpgsqlCommand($$"""
            WITH targets AS (
                SELECT * FROM jsonb_to_recordset(@jobs) AS j("jobId" uuid, "requestKey" uuid, snapshot jsonb)
            ), accepted AS (
                {{insertTarget}}
                WHERE j."jobId" = @root
                ON CONFLICT (requester_account_id, kind, request_key) DO NOTHING
                RETURNING job_id, status
            ), siblings AS (
                {{insertTarget}} CROSS JOIN accepted
                WHERE j."jobId" <> @root
                RETURNING work_job.job_id, work_job.status
            )
            SELECT job_id, status FROM accepted UNION ALL SELECT job_id, status FROM siblings
            """, connection, transaction);
        insert.Parameters.AddWithValue("root", jobId);
        var first = scope.Targets[0];
        insert.Parameters.AddWithValue("connection_id", first.ConnectionId);
        insert.Parameters.AddWithValue("scope_id", request.ScopeId);
        insert.Parameters.AddWithValue("policy_version_id", first.PolicyVersionId);
        insert.Parameters.AddWithValue("account_id", requester.AccountId);
        insert.Parameters.AddWithValue("membership_id", requester.MembershipId);
        insert.Parameters.AddWithValue("authorization_version", requester.AuthorizationVersion);
        insert.Parameters.AddWithValue("fingerprint", fingerprint);
        insert.Parameters.AddWithValue("jobs", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(entries, JsonSerializerOptions.Web));
        if (runId is { } run)
            insert.Parameters.AddWithValue("run_id", run);

        string? status = null;
        var inserted = 0;
        await using (var rows = await insert.ExecuteReaderAsync(cancellationToken))
        {
            while (await rows.ReadAsync(cancellationToken))
            {
                inserted++;
                if (rows.GetGuid(0) == jobId)
                    status = rows.GetString(1);
            }
        }
        if (status is null || inserted != scope.Targets.Length)
        {
            // A run is visible only if every target was accepted in the same transaction.
            await transaction.RollbackAsync(cancellationToken);
            return await FindExistingAsync(connection, null, requester.AccountId, request.RequestKey, fingerprint,
                cancellationToken) ?? throw new InvalidOperationException("The conflicting accepted request could not be read.");
        }

        await transaction.CommitAsync(cancellationToken);
        return new AssessmentAdmission.Accepted(jobId, status, IsReplay: false);
    }

    public async Task<AssessmentAdmission?> FindAuthorizedReplayAsync(Guid requesterAccountId, Sc02AssessmentRequest request,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await tenant.OpenConnectionAsync(cancellationToken);
        return await FindExistingAsync(connection, null, requesterAccountId, request.RequestKey, Fingerprint(request), cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, AssessmentAdmission>> FindAuthorizedReplaysAsync(Guid accountId,
        IEnumerable<Sc02AssessmentRequest> requests, CancellationToken token)
    {
        var fingerprints = requests.ToDictionary(request => request.RequestKey, Fingerprint);
        var replays = new Dictionary<Guid, AssessmentAdmission>();
        if (fingerprints.Count == 0)
            return replays;
        await using var query = tenant.CreateCommand("""
            SELECT job_id, status, request_fingerprint, request_key FROM work_job
            WHERE requester_account_id = @account AND kind = 'Assessment' AND request_key = ANY(@keys)
            """);
        query.Parameters.AddWithValue("account", accountId);
        query.Parameters.AddWithValue("keys", fingerprints.Keys.ToArray());
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            var key = rows.GetGuid(3);
            replays.Add(key, ReadReplay(rows, fingerprints[key]));
        }
        return replays;
    }

    private static byte[] Fingerprint(Sc02AssessmentRequest request)
    {
        var explicitInput = $"{request.ScopeId:D}:{request.ScopeRevision.ToString(CultureInfo.InvariantCulture)}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(explicitInput));
    }

    private static async Task<AssessmentAdmission?> FindExistingAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid accountId, Guid requestKey, byte[] fingerprint, CancellationToken cancellationToken, string kind = "Assessment")
    {
        await using var query = new NpgsqlCommand("""
            SELECT job_id, status, request_fingerprint FROM work_job
            WHERE requester_account_id = @account_id AND kind = @kind AND request_key = @request_key
            """, connection, transaction);
        query.Parameters.AddWithValue("account_id", accountId);
        query.Parameters.AddWithValue("kind", kind);
        query.Parameters.AddWithValue("request_key", requestKey);

        await using var row = await query.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken))
            return null;

        return ReadReplay(row, fingerprint);
    }

    private static AssessmentAdmission ReadReplay(NpgsqlDataReader row, byte[] fingerprint) =>
        row.GetFieldValue<byte[]>(2).AsSpan().SequenceEqual(fingerprint)
            ? new AssessmentAdmission.Accepted(row.GetGuid(0), row.GetString(1), IsReplay: true)
            : new AssessmentAdmission.RequestConflict();

    private static async Task<ScopeWork?> ReadActiveScopeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Sc02AssessmentRequest request, Guid? authorizedConnectionId, long? authorizedOwnerId, CancellationToken cancellationToken)
    {
        await using var query = new NpgsqlCommand("""
            SELECT c.connection_id, c.github_organization_id, c.installation_id, c.repository_access,
                p.policy_version_id, p.requirements, s.selection, s.name
            FROM assessment_scope s
            JOIN github_connection c ON c.connection_id = s.connection_id
            JOIN policy_version p ON p.policy_version_id = s.policy_version_id
            WHERE s.scope_id = @scope_id AND s.revision = @revision AND c.status = 'Active'
              AND (@authorized_connection IS NULL OR c.connection_id = @authorized_connection)
              AND (@authorized_owner IS NULL OR c.github_organization_id = @authorized_owner)
            FOR UPDATE OF c FOR SHARE OF s, p
            """, connection, transaction);
        query.Parameters.AddWithValue("scope_id", request.ScopeId);
        query.Parameters.AddWithValue("revision", request.ScopeRevision);
        query.Parameters.AddWithValue("authorized_connection", NpgsqlDbType.Uuid, (object?)authorizedConnectionId ?? DBNull.Value);
        query.Parameters.AddWithValue("authorized_owner", NpgsqlDbType.Bigint, (object?)authorizedOwnerId ?? DBNull.Value);

        await using var row = await query.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken))
            return null;

        try
        {
            var selection = row.GetFieldValue<JsonElement>(6);
            var requirements = row.GetFieldValue<JsonElement>(5);
            if (row.GetFieldValue<JsonElement>(3).Deserialize<long[]>() is not { } allowed || allowed.Any(id => id <= 0))
                return null;
            var allowedIds = allowed.ToHashSet();

            if (selection.TryGetProperty("repositoryIds", out _))
            {
                if (AssessmentScopeSelection.Read(selection) is not { } managed
                    || !managed.RepositoryIds.All(allowedIds.Contains))
                    return null;
                var repositories = managed.RepositoryIds.Order().ToArray();
                var targets = new List<Snapshot>();
                foreach (var check in managed.CheckIds.Order(StringComparer.Ordinal))
                {
                    if (ReadManagedCheckSettings(requirements, check) is not { } settings)
                        return null;
                    foreach (var repository in repositories)
                        targets.Add(CreateSnapshot(new Selection(check, "Default", repository, "", ""), settings));
                }
                return new(targets.ToArray(), Managed: true);
            }

            var legacy = selection.Deserialize<Selection>(JsonSerializerOptions.Web);
            if (legacy is not { BranchMode: "Default", RepositoryId: > 0 }
                || !IsRepositoryPathSegment(legacy.Owner) || !IsRepositoryPathSegment(legacy.Repository)
                || !allowedIds.Contains(legacy.RepositoryId) || ReadCheckSettings(requirements, legacy.CheckId) is not { } legacySettings)
                return null;
            return new([CreateSnapshot(legacy, legacySettings)], Managed: false);

            Snapshot CreateSnapshot(Selection target, CheckSettings settings) =>
                new(row.GetGuid(0), row.GetInt64(1), row.GetInt64(2), row.GetGuid(4), request.ScopeId,
                    request.ScopeRevision, target, settings.RequiredApprovals, settings.RequirePullRequest,
                    settings.BlockForcePush, settings.ApprovedBypassActors, row.GetString(7), CatalogRequirement: settings.CatalogRequirement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static bool SupportsScopeCheck(JsonElement requirements, string check) =>
        ReadManagedCheckSettings(requirements, check) is not null;

    private static CheckSettings? ReadManagedCheckSettings(JsonElement requirements, string check)
    {
        var settings = ReadCheckSettings(requirements, check);
        return check == "SC-10" && settings?.ApprovedBypassActors?.ValueKind != JsonValueKind.Array ? null : settings;
    }

    private static CheckSettings? ReadCheckSettings(string requirements, string check)
    {
        try
        {
            using var policy = JsonDocument.Parse(requirements);
            return ReadCheckSettings(policy.RootElement, check);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static CheckSettings? ReadCheckSettings(JsonElement policy, string check)
    {
        if (!AssessmentScopeSelection.SupportedChecks.Contains(check) || policy.ValueKind != JsonValueKind.Object
            || !policy.TryGetProperty(check, out var requirement) || requirement.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return check switch
            {
                "SC-02" when requirement.Deserialize<ApprovalRequirement>(JsonSerializerOptions.Web)?.RequiredApprovals is >= 0 and int approvals
                    => new(RequiredApprovals: approvals),
                "SC-01" when requirement.TryGetProperty("requirePullRequest", out var pr) && pr.ValueKind == JsonValueKind.True
                    => new(RequirePullRequest: true),
                "SC-03" when requirement.TryGetProperty("blockForcePush", out var nff) && nff.ValueKind == JsonValueKind.True
                    => new(BlockForcePush: true),
                "SC-10" => new(ApprovedBypassActors: requirement.TryGetProperty("approvedBypassActors", out var entries)
                    ? entries.Clone() : JsonSerializer.SerializeToElement<object?>(null)),
                _ when CatalogCheckSettings.IsValid(check, requirement) => new(CatalogRequirement: requirement.Clone()),
                _ => null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsRepositoryPathSegment(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value is not ("." or "..")
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private sealed record Selection(string CheckId, string BranchMode, long RepositoryId, string Owner, string Repository);
    private sealed record ApprovalRequirement(int? RequiredApprovals);
    private sealed record CheckSettings(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RequiredApprovals = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? RequirePullRequest = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? BlockForcePush = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? ApprovedBypassActors = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? CatalogRequirement = null);
    private sealed record ScopeWork(Snapshot[] Targets, bool Managed);
    private sealed record Snapshot(Guid ConnectionId, long GitHubOrganizationId, long InstallationId, Guid PolicyVersionId,
        Guid ScopeId, long ScopeRevision, Selection Target,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RequiredApprovals,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? RequirePullRequest,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? BlockForcePush,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? ApprovedBypassActors,
        string ScopeName,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? CatalogRequirement = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ScopeRunId = null);
}
