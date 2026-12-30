# Vanta

**Security Controls Assessment and Evidence Management Platform for GitHub Repositories**

Graduation Project I · Syrian Private University · 2026–2027

[**Seminar II presentation** (PPTX, 22 slides)](docs/graduation-i/Vanta-Seminar-II.pptx) · [**Project report** (PDF, 79 pages)](docs/graduation-i/Vanta-Report.pdf) · [**Source code**](src) · [**Tests**](tests)

Vanta checks GitHub repository settings against a versioned security policy. For example, if a policy requires two approvals before merging, Vanta checks which rules apply to the branch and records the evidence behind its verdict. If missing evidence could change the verdict, the result is inconclusive.

Vanta proposes changes for an operator to review and apply in GitHub. A new assessment verifies whether the change resolved the finding.

## Where to start

The presentation follows the approval requirement from assessment to recheck. Slides 12–14 explain the two repair planners. Slides 20–22 contain the database and class diagrams. Chapter 5 of the report separates live GitHub observations from controlled experiments.

| Component | Implementation |
| --- | --- |
| [Web](src/Vanta.Web) | Sign-in, organisation membership, assessment requests and reports |
| [Worker](src/Vanta.Worker) | Background jobs, evidence collection and [planning for user permissions](src/Vanta.Worker/RepairPlanner.cs) |
| [GitHub](src/Vanta.GitHub) | GitHub API access, branch identification and [approval evaluation](src/Vanta.GitHub/PullRequestApprovalCheck.cs) |
| [Persistence](src/Vanta.Persistence) | PostgreSQL schemas, job leases, result history and [planning across policy controls](src/Vanta.Persistence/PolicyRepairPlanner.cs) |

Appendix C links to the [source revision evaluated in the report](https://github.com/omar-Al-Assaf/github-security-audit/tree/63a87d02b72d8f41006e7eb28c6748a4aa261002).

## Build and test

Run these commands from the repository root with the .NET 10 SDK.

```sh
dotnet build Vanta.slnx -c Release
dotnet test Vanta.slnx -c Release --no-build
```

Database tests require an isolated, disposable PostgreSQL cluster. Set `VANTA_POSTGRES_TEST_CONNECTION` in the test process. To include provisioning tests, set `VANTA_POSTGRES_PROVISION_TEST=1` and supply credentials that also work for child connections. These tests create databases and roles. Never run them against a shared or production cluster. Some tests are skipped without this configuration.

Running the application requires a GitHub App, authentication credentials, separate database roles and application secrets. The [deployment directory](deploy) contains PostgreSQL recovery scripts and an nginx logging configuration.

## Seminar I archive

The [first presentation](docs/seminar-1/GitHub_Security_Seminar_21_Slides.pdf) and [interim report](docs/seminar-1/GitHub_Security_Report_Part1.pdf) describe the initial design. The [archive](docs/seminar-1) also contains the editable files.
