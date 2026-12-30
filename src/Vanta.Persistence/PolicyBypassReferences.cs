using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed class PolicyBypassReferences(NpgsqlDataSource tenant, Sc02AccessStore access)
{
    public async Task<bool> AreVerifiedAsync(Guid organizationId, JsonElement approvedActors, CancellationToken token)
    {
        var count = approvedActors.GetArrayLength();
        if (count == 0)
            return true;

        // A visible observation binds the ruleset to the assessed repository and installation.
        await using var query = tenant.CreateCommand("""
            SELECT DISTINCT requested.position, c.connection_id, c.github_organization_id
            FROM jsonb_array_elements(@actors) WITH ORDINALITY AS requested(actor, position)
            JOIN evidence e ON e.source_kind = 'RulesetBypass'
            JOIN check_result_evidence edge ON edge.evidence_id = e.evidence_id AND edge.assessment_id = e.assessment_id
            JOIN check_result result ON result.check_result_id = edge.check_result_id AND result.check_code = 'SC-10'
            JOIN assessment a ON a.assessment_id = e.assessment_id
            JOIN work_job j ON j.job_id = a.job_id AND j.kind = 'Assessment' AND j.status IN ('Completed', 'Partial')
            JOIN github_connection c ON c.connection_id = j.connection_id AND c.status = 'Active'
            CROSS JOIN LATERAL (SELECT e.selected_fields -> 'values' AS fields) AS observed
            CROSS JOIN LATERAL jsonb_array_elements(CASE WHEN jsonb_typeof(observed.fields -> 'bypassActors') = 'array'
                THEN observed.fields -> 'bypassActors' ELSE '[]'::jsonb END) AS actors(actor)
            WHERE observed.fields ->> 'listState' = 'Visible'
              AND observed.fields ->> 'superseded' IS DISTINCT FROM 'true'
              AND observed.fields -> 'rulesetId' = requested.actor -> 'rulesetId'
              AND observed.fields ->> 'sourceType' = requested.actor ->> 'sourceType'
              AND lower(observed.fields ->> 'source') = lower(requested.actor ->> 'source')
              AND observed.fields #> '{detailIdentity,id}' = observed.fields -> 'rulesetId'
              AND observed.fields #>> '{detailIdentity,sourceType}' = observed.fields ->> 'sourceType'
              AND lower(observed.fields #>> '{detailIdentity,source}') = lower(observed.fields ->> 'source')
              AND observed.fields #>> '{detailIdentity,target}' = 'branch'
              AND observed.fields #>> '{detailIdentity,enforcement}' = 'active'
              AND actors.actor ->> 'actorType' = requested.actor ->> 'actorType'
              AND (actors.actor ->> 'actorType' IN ('OrganizationAdmin', 'EnterpriseOwner')
                   OR actors.actor ->> 'actorId' IS NOT DISTINCT FROM requested.actor ->> 'actorId')
              AND (requested.actor ->> 'bypassMode' IS NULL
                   OR actors.actor ->> 'bypassMode' = requested.actor ->> 'bypassMode')
              AND to_jsonb(c.installation_id) = j.input_snapshot -> 'installationId'
              AND to_jsonb(c.github_organization_id) = j.input_snapshot -> 'gitHubOrganizationId'
              AND a.effective_scope -> 'repositoryId' = j.input_snapshot #> '{target,repositoryId}'
              AND c.repository_access @> jsonb_build_array(a.effective_scope -> 'repositoryId')
            """);
        query.Parameters.AddWithValue("actors", NpgsqlDbType.Jsonb, approvedActors.GetRawText());
        var candidates = new List<(long Position, Guid Connection, long Owner)>();
        await using (var rows = await query.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
                candidates.Add((rows.GetInt64(0), rows.GetGuid(1), rows.GetInt64(2)));
        }

        var verified = new HashSet<long>();
        foreach (var connection in candidates.GroupBy(match => (match.Connection, match.Owner)))
        {
            if (await access.IsLinkedAsync(organizationId, connection.Key.Connection, connection.Key.Owner, token))
                verified.UnionWith(connection.Select(match => match.Position));
            if (verified.Count == count)
                return true;
        }
        return false;
    }
}
