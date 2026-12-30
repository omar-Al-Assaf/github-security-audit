using System.Text.Json;
using Vanta.Persistence;
using Vanta.Web;

namespace Vanta.Persistence.Tests;

public sealed class ConfigurationRemediationTests
{
    private static ReportItem Row(string check, string policy, string observed) => new(Guid.NewGuid(), 7, check,
        CatalogCheckSettings.IsRepositoryCheck(check) ? CatalogCheckSettings.RepositoryReference : "refs/heads/main",
        null, null, Guid.Empty, "Completed", "Violated", JsonSerializer.Deserialize<JsonElement>(policy),
        JsonSerializer.Deserialize<JsonElement>(observed), Guid.NewGuid(), DateTime.UtcNow, null, null, null);

    [Theory]
    [InlineData("SC-04", "{\"blockBranchDeletion\":true}", "false")]
    [InlineData("SC-05", "{\"contexts\":[\"build\"]}", "[]")]
    [InlineData("SC-06", "{\"checks\":[{\"context\":\"build\",\"appId\":7}]}", "[]")]
    [InlineData("SC-07", "{\"dismissStaleApprovals\":true}", "false")]
    [InlineData("SC-08", "{\"requireLastPushApproval\":true}", "false")]
    [InlineData("SC-09", "{\"requireSignedCommits\":true}", "false")]
    [InlineData("SC-11", "{\"permissions\":\"read\"}", "{\"permissions\":\"write\"}")]
    [InlineData("SC-12", "{\"allowApproval\":false}", "true")]
    [InlineData("SC-13", "{\"allowedActions\":\"local_only\"}", "{\"allowedActions\":\"all\"}")]
    [InlineData("SC-14", "{\"requireShaPinning\":true}", "false")]
    [InlineData("SC-15", "{\"allowSecrets\":false}", "true")]
    [InlineData("SC-16", "{\"allowWriteToken\":false}", "true")]
    [InlineData("SC-17", "{\"privateApproval\":true}", "false")]
    [InlineData("SC-17", "{\"publicApproval\":\"all_external_contributors\"}", "{\"approvalPolicy\":\"first_time_contributors\"}")]
    [InlineData("SC-21", "{\"enabled\":true}", "\"disabled\"")]
    [InlineData("SC-22", "{\"enabled\":true}", "\"disabled\"")]
    [InlineData("SC-10", "[]", "[{\"rulesetId\":9,\"listState\":\"Visible\",\"bypassActors\":[{\"actorType\":\"Team\",\"actorId\":2,\"outcome\":\"Violated\",\"reason\":\"UnapprovedActor\"}]}]")]
    [InlineData("SC-18", "{\"approvedWriteKeyIds\":[]}", "{\"summary\":{\"violatingIds\":[7]}}")]
    [InlineData("SC-19", "{\"visibility\":\"private\"}", "\"public\"")]
    [InlineData("SC-20", "{\"requireSecureTransport\":true}", "{\"summary\":{\"violatingIds\":[12]}}")]
    [InlineData("SC-23", "{\"maxAgeDays\":{\"high\":7},\"states\":[\"open\"]}", "{\"summary\":{\"violatingIds\":[14]}}")]
    [InlineData("SC-24", "{\"toolName\":\"CodeQL\",\"category\":\"app\",\"maxAgeDays\":7}", "{\"matchingAnalyses\":0}")]
    [InlineData("SC-24", "{\"toolName\":\"CodeQL\",\"category\":\"app\",\"maxAgeDays\":7}", "{\"failed\":true}")]
    [InlineData("SC-24", "{\"toolName\":\"CodeQL\",\"category\":\"app\",\"maxAgeDays\":7}", "{\"failed\":false,\"ageDays\":8}")]
    public void ProposalRequiresAttributedCompleteViolation(string check, string policy, string observed)
    {
        var row = Row(check, policy, observed);
        Assert.Equal(row.EvidenceId, Assert.Single(Assert.Single(ConfigurationRemediation.Build([row])).Steps).Basis.EvidenceId);
        Assert.Empty(ConfigurationRemediation.Build([row with { Status = "Partial" }]));
        Assert.Empty(ConfigurationRemediation.Build([row with { Verdict = "Inconclusive" }]));
        Assert.Empty(ConfigurationRemediation.Build([row with { EvidenceId = null }]));
    }

    [Fact]
    public void SharedSettingsKeepIndependentControlsAndOrderPrerequisites()
    {
        var scan = Row("SC-21", """{"enabled":true}""", "\"disabled\"");
        var push = scan with { JobId = Guid.NewGuid(), Check = "SC-22", EvidenceId = Guid.NewGuid() };
        var plan = Assert.Single(ConfigurationRemediation.Build([push, scan]));
        Assert.Equal(new[] { scan.EvidenceId, push.EvidenceId }, plan.Steps.Select(step => step.Basis.EvidenceId));
        Assert.Equal(2, ConfigurationRemediation.Build([scan, push with { RepositoryId = 9 }]).Count);
        var approval = Row("SC-12", """{"allowApproval":false}""", "true");
        var token = Row("SC-11", """{"permissions":"read"}""", """{"permissions":"write"}""");
        Assert.Equal(2, Assert.Single(ConfigurationRemediation.Build([approval, token])).Steps.Count);
    }

    [Theory]
    [InlineData("""{"context":"other"}""", false)]
    [InlineData("""{"context":"other","appId":"17"}""", false)]
    [InlineData("""{"context":"other","appId":0}""", false)]
    [InlineData("""{"context":"other","appId":-2}""", false)]
    [InlineData("""{"context":" ","appId":17}""", false)]
    [InlineData("""{"context":"other","appId":null}""", true)]
    [InlineData("""{"context":"other","appId":-1}""", true)]
    [InlineData("""{"context":"other","appId":17}""", true)]
    public void ReportAndPlannerRequireInterpretableMatchingPublisherEvidence(string entry, bool valid)
    {
        const string known = """{"context":"existing","appId":23}""";
        var checks = Row("SC-05", """{"contexts":["ci"]}""", $"[{known},{entry}]") with
            { Complete = true, Question = "ci", Evaluator = "v1" };
        var publisher = Row("SC-06", """{"checks":[{"context":"ci","appId":17}]}""", $"[{entry},{known}]") with
            { Complete = true, Question = "ci", Evaluator = "v1" };
        var report = ConfigurationRemediation.Build([checks, publisher]);
        var plan = PolicyRepairPlanner.Plan(new(checks.JobId, [new(checks.JobId, true, false, false)], [checks, publisher]));
        if (valid)
        {
            Assert.Equal(checks.JobId, Assert.Single(Assert.Single(report).Steps).Related!.JobId);
            Assert.Equal("Repaired", plan.Status);
        }
        else
        {
            Assert.Empty(report);
            Assert.Equal("Incomplete", plan.Status);
            Assert.Empty(plan.Steps);
        }
    }

    [Fact]
    public void UnknownPublisherAndUnrestrictedPublisherAreDifferentEvidence()
    {
        var checks = Row("SC-05", """{"contexts":["ci"]}""", """[{"context":"other","appId":null}]""") with
            { Complete = true, Question = "ci", Evaluator = "v1" };
        var publisher = Row("SC-06", """{"checks":[{"context":"ci","appId":17}]}""", """[{"context":"other","appId":-1}]""") with
            { Complete = true, Question = "ci", Evaluator = "v1" };
        Assert.Empty(ConfigurationRemediation.Build([checks, publisher]));
        var plan = PolicyRepairPlanner.Plan(new(checks.JobId, [new(checks.JobId, true, false, false)], [checks, publisher]));
        Assert.Equal("Incomplete", plan.Status);
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public void PlannerRejectsTwoChoicesForTheSameJob()
    {
        var row = Row("SC-05", """{"contexts":["ci"]}""", "[]");
        var first = new PolicyRepairChoice(row.JobId, true, false, false);
        var plan = PolicyRepairPlanner.Plan(new(row.JobId, [first, first with { Primary = false }], [row]));
        Assert.Equal("InvalidEvidenceScope", plan.Reason);
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public void TrustedCheckUsesOneActionWithBothSourcesOnlyWhenTheirViewsAgree()
    {
        var context = Row("SC-05", """{"contexts":["ci"]}""", "[]");
        var publisher = Row("SC-06", """{"checks":[{"context":"ci","appId":17}]}""", "[]");
        var step = Assert.Single(Assert.Single(ConfigurationRemediation.Build([publisher, context])).Steps);
        Assert.Equal(publisher.EvidenceId, step.Basis.EvidenceId);
        Assert.Equal(context.EvidenceId, step.Related!.EvidenceId);
        Assert.Equal("اشترط الفحص «ci» وقيّده بالتطبيق المعتمد 17.", step.Action);
        Assert.Equal(2, ConfigurationRemediation.Build([publisher, context with { PolicyVersionId = Guid.NewGuid() }]).Count);
        Assert.Empty(ConfigurationRemediation.Build([context, publisher with {
            Observed = JsonSerializer.Deserialize<JsonElement>("""[{"context":"other","appId":18}]""") }]));
        Assert.Empty(ConfigurationRemediation.Build([publisher with {
            Observed = JsonSerializer.Deserialize<JsonElement>("""[{"context":"ci","appId":18}]""") }]));
    }
}
