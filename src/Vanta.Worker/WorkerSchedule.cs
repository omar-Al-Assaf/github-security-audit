using System.Diagnostics;
using Npgsql;
using Vanta.Persistence;

namespace Vanta.Worker;

internal static class WorkerSchedule
{
    private const int Capacity = 2;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FailedPollInterval = TimeSpan.FromSeconds(5);

    internal static async Task RunAsync(Func<CancellationToken, Task<IReadOnlyList<Guid>>> readReady,
        Func<Guid, CancellationToken, Task<bool>> runTenant, CancellationToken token)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = new Dictionary<Guid, Task<TimeSpan>>();
        var deferred = new Dictionary<Guid, (long Since, TimeSpan Delay)>();
        Guid? previous = null;
        try
        {
            while (!work.IsCancellationRequested)
            {
                foreach (var (organization, job) in running.Where(entry => entry.Value.IsCompleted).ToArray())
                {
                    running.Remove(organization);
                    var delay = await job;
                    if (delay > TimeSpan.Zero)
                        deferred[organization] = (Stopwatch.GetTimestamp(), delay);
                }

                if (running.Count < Capacity)
                {
                    foreach (var (organization, retry) in deferred.ToArray())
                        if (Stopwatch.GetElapsedTime(retry.Since) >= retry.Delay)
                            deferred.Remove(organization);

                    var ready = await readReady(work.Token);
                    foreach (var organization in ready.OrderBy(id => previous.HasValue && id.CompareTo(previous.Value) <= 0)
                                 .ThenBy(id => id))
                    {
                        if (running.ContainsKey(organization) || deferred.ContainsKey(organization))
                            continue;
                        running.Add(organization, PollTenantAsync(organization, runTenant, work.Token));
                        previous = organization;
                        if (running.Count == Capacity)
                            break;
                    }
                }

                var runningJobs = running.Values.Cast<Task>();
                var wakeups = running.Count == Capacity ? runningJobs : runningJobs.Append(Task.Delay(PollInterval, work.Token));
                await Task.WhenAny(wakeups).WaitAsync(work.Token);
            }
        }
        finally
        {
            await work.CancelAsync();
            try
            {
                await Task.WhenAll(running.Values);
            }
            catch (Exception)
            {
                // Preserve the initiating fault or shutdown after the other tenant has stopped.
            }
        }
    }

    internal static async Task<TimeSpan> PollTenantAsync(Guid organization,
        Func<Guid, CancellationToken, Task<bool>> runTenant, CancellationToken token)
    {
        try
        {
            return await runTenant(organization, token) ? TimeSpan.Zero : PollInterval;
        }
        catch (Exception ex) when (ex is NpgsqlException or TenantDatabaseUnavailableException)
        {
            token.ThrowIfCancellationRequested();
            Console.Error.WriteLine($"Assessment worker deferred organization {organization} after {ex.GetType().Name}.");
            return FailedPollInterval;
        }
    }
}
