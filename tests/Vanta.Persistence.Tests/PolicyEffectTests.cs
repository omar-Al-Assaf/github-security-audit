using System.Text.Json;
using Vanta.Persistence;

namespace Vanta.Persistence.Tests;

public sealed class PolicyEffectTests
{
    [Theory]
    [InlineData("SC-18", "retire-key", "7", """{"items":[{"id":7,"readOnly":true}]}""", "Inconsistent")]
    [InlineData("SC-20", "secure-hook", "12", """{"items":[{"id":12,"active":false}]}""", "Different")]
    [InlineData("SC-20", "secure-hook", "12", """{"items":[]}""", "Different")]
    [InlineData("SC-20", "secure-hook", "12", """{"items":[{"id":12,"active":true,"scheme":"https","verifiesTls":true}]}""", "Observed")]
    [InlineData("SC-23", "repair-dependency", "14", """{"items":[{"number":14,"state":"fixed"}]}""", "ExternalProof")]
    [InlineData("SC-24", "produce-analysis", "CodeQL · app", """{"id":2,"failed":false,"created":"2025-12-31T23:59:59Z"}""", "Unverified")]
    [InlineData("SC-24", "produce-analysis", "CodeQL · app", """{"id":2,"failed":false,"created":"2026-01-01T00:01:00Z"}""", "Observed")]
    [InlineData("SC-10", "exception-removed", "9/Team/2", """[{"rulesetId":9,"sourceType":"Repository","listState":"Visible","bypassActors":[{"actorType":"Team","actorId":2,"outcome":"Satisfied"}]}]""", "Different")]
    public void FreshPolicyComplianceAndAPlannedEffectHaveSeparateProof(string check, string property, string subject,
        string observation, string expected)
    {
        var published = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string scope = CatalogCheckSettings.IsRepositoryCheck(check) ? "repository" : "refs/heads/main";
        var goal = new PolicyGoal(Guid.NewGuid(), check, scope, Guid.NewGuid(), published.AddHours(-1), 17, Guid.NewGuid(),
            check, "v1", [new(scope, property, subject, "enabled")]);
        var started = published.AddMinutes(2);
        var reading = new ReportItem(Guid.NewGuid(), goal.RepositoryId, check, scope, goal.Question, goal.Evaluator, goal.PolicyVersionId,
            "Completed", "Satisfied", null, JsonSerializer.Deserialize<JsonElement>(observation), Guid.NewGuid(), started.AddMinutes(1), started,
            null, "CatalogDecision", true);
        Assert.Equal(expected, PolicyRepairPlanner.VerifyEffect(goal, reading, published));
        Assert.Equal("Unverified", PolicyRepairPlanner.VerifyEffect(goal, reading with { CollectionStartedAt = published }, published));
        Assert.Equal("Unverified", PolicyRepairPlanner.VerifyEffect(goal, reading with { Complete = false }, published));
        Assert.Equal("Unverified", PolicyRepairPlanner.VerifyEffect(goal, reading with { RepositoryId = 18 }, published));
        Assert.Equal("Unverified", PolicyRepairPlanner.VerifyEffect(goal, reading with { PolicyVersionId = Guid.NewGuid() }, published));
    }
}
