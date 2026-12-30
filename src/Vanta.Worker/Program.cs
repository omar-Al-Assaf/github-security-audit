using System.Globalization;
using System.Security.Cryptography;
using Npgsql;
using Vanta.GitHub;
using Vanta.Persistence;

namespace Vanta.Worker;

public static class Program
{
    public static async Task Main(string[] args)
    {
        if (args.Contains("--provision", StringComparer.Ordinal))
        {
            await RunProvisionerAsync(args.Contains("--once", StringComparer.Ordinal));
            return;
        }
        var fixedOrganization = Environment.GetEnvironmentVariable("Vanta__OrganizationId") is { Length: > 0 } configured
            ? Guid.Parse(configured) : (Guid?)null;
        await using var management = DatabaseConnections.OpenManagement(Required("ConnectionStrings__Management"), IsDevelopment,
            Environment.GetEnvironmentVariable("Vanta__RecoveryGeneration"));
        var access = new Sc02AccessStore(management);
        var organizations = new OrganizationStore(management);
        var links = new GitHubLinkStore(management);
        var directory = new TenantDirectory(organizations, access, Environment.GetEnvironmentVariable("Vanta__TenantCredentialsDirectory"), IsDevelopment);
        await using var legacy = fixedOrganization is { } legacyId
            ? access.CreateBoundTenantDataSource(legacyId, Required("ConnectionStrings__Tenant"), IsDevelopment) : null;
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var evidenceHttp = new HttpClient(new GitHubEvidenceReadHandler(new HttpClientHandler { AllowAutoRedirect = false }));
        using var signingKey = RSA.Create();
        signingKey.ImportFromPem(await File.ReadAllTextAsync(Required("GitHubApp__PrivateKeyPath")));
        var tokens = new GitHubInstallationTokenIssuer(http, Required("GitHubApp__ClientId"), signingKey, ReadLabEvidenceScope());
        using var githubReads = new SemaphoreSlim(1);
        Sc02QueueProcessor Processor(Guid id, NpgsqlDataSource tenant) => new(id, access,
            new Sc02AssessmentLeaseStore(tenant), new Sc02AssessmentResultStore(tenant),
            new Sc02JobRunner(new GitHubRepositoryReader(evidenceHttp)), tokens, githubReads);
        var fixedProcessor = fixedOrganization is { } fixedId ? Processor(fixedId, legacy!) : null;

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        if (args.Contains("--import-github-cooldowns", StringComparer.Ordinal) && fixedProcessor is not null)
        {
            await fixedProcessor.ImportLegacyGitHubCooldownsAsync(stop.Token);
            return;
        }
        async Task<bool> ProcessTenantAsync(Guid id, NpgsqlDataSource tenant, Sc02QueueProcessor processor, CancellationToken token)
        {
            if (await links.FindSettlementAsync(id, token) is { } pending)
                await new TenantGitHubConnections(tenant, links).SettleAsync(pending, token);
            return await processor.RunNextAsync(token);
        }

        async Task<bool> ProcessManagedTenantAsync(Guid id, CancellationToken token)
        {
            await using var tenant = await directory.OpenAsync(id, worker: true, token);
            return tenant is not null && await ProcessTenantAsync(id, tenant, Processor(id, tenant), token);
        }

        async Task<bool> ProcessOnceAsync(CancellationToken token)
        {
            if (fixedOrganization is { } configuredId)
            {
                var database = new NpgsqlConnectionStringBuilder(legacy!.ConnectionString).Database!;
                return await access.IsTenantReadyAsync(configuredId, database, token)
                    && await ProcessTenantAsync(configuredId, legacy, fixedProcessor!, token);
            }
            foreach (var id in await organizations.ReadReadyIdsAsync(token))
                if (await WorkerSchedule.PollTenantAsync(id, ProcessManagedTenantAsync, token) == TimeSpan.Zero)
                    return true;
            return false;
        }

        try
        {
            if (args.Contains("--once", StringComparer.Ordinal))
            {
                Environment.ExitCode = await ProcessOnceAsync(stop.Token) ? 0 : 1;
                return;
            }
            if (fixedOrganization is null)
            {
                await WorkerSchedule.RunAsync(
                    token => RetryDatabaseAsync(organizations.ReadReadyIdsAsync, token),
                    ProcessManagedTenantAsync, stop.Token);
                return;
            }
            while (!stop.IsCancellationRequested)
                if (!await RetryDatabaseAsync(ProcessOnceAsync, stop.Token))
                    await Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Assessment worker stopped after {ex.GetType().Name}.");
            Environment.ExitCode = 1;
        }
    }

    private static async Task<T> RetryDatabaseAsync<T>(Func<CancellationToken, Task<T>> attempt, CancellationToken token)
    {
        var backoffSeconds = 1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await attempt(token);
            }
            catch (NpgsqlException ex) when (ex.IsTransient)
            {
                Console.Error.WriteLine($"Assessment worker will retry the database in {backoffSeconds}s.");
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), token);
                backoffSeconds = Math.Min(backoffSeconds * 2, 30);
            }
        }
    }

    private static async Task RunProvisionerAsync(bool once)
    {
        await using var management = DatabaseConnections.OpenManagement(Required("ConnectionStrings__Management"), IsDevelopment,
            Environment.GetEnvironmentVariable("Vanta__RecoveryGeneration"));
        var limitSetting = Environment.GetEnvironmentVariable("Vanta__Provisioning__PendingJobLimit");
        int? pendingJobLimit = int.TryParse(limitSetting, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit > 0
            ? limit : null;
        if (pendingJobLimit is null && (!IsDevelopment || limitSetting is not null))
            throw new InvalidOperationException("Vanta__Provisioning__PendingJobLimit must be a positive integer.");
        var provisioner = new OrganizationProvisioner(management, Required("ConnectionStrings__Maintenance"),
            Required("Vanta__Provisioning__WebCredentialsDirectory"), Required("Vanta__Provisioning__WorkerCredentialsDirectory"),
            IsDevelopment, pendingJobLimit);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            do
            {
                var work = once ? await provisioner.RunNextAsync(stop.Token)
                    : await RetryDatabaseAsync(provisioner.RunNextAsync, stop.Token);
                if (once)
                    return;
                if (!work)
                    await Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
            } while (!stop.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static GitHubLabEvidenceScope? ReadLabEvidenceScope()
    {
        var client = Environment.GetEnvironmentVariable("GitHubApp__LabEvidenceClientId");
        var installation = Environment.GetEnvironmentVariable("GitHubApp__LabEvidenceInstallationId");
        var repository = Environment.GetEnvironmentVariable("GitHubApp__LabEvidenceRepositoryId");
        if (client is null && installation is null && repository is null)
            return null;
        if (string.IsNullOrWhiteSpace(client)
            || !long.TryParse(installation, NumberStyles.None, CultureInfo.InvariantCulture, out var installationId)
            || !long.TryParse(repository, NumberStyles.None, CultureInfo.InvariantCulture, out var repositoryId)
            || installationId <= 0 || repositoryId <= 0)
            throw new InvalidOperationException("Lab evidence configuration requires a client ID and positive installation and repository IDs.");
        return new(client, installationId, repositoryId);
    }

    private static bool IsDevelopment => string.Equals(Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"),
        "Development", StringComparison.OrdinalIgnoreCase);

    private static string Required(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Missing configuration: {key}.");
}
