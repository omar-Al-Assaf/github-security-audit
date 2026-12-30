using System.Threading.Channels;
using Npgsql;
using Vanta.Persistence;
using Vanta.Worker;

namespace Vanta.Worker.Tests;

public sealed class WorkerScheduleTests
{
    [Fact]
    public async Task TenantFailuresReleaseBothSlotsForHealthyWork()
    {
        var organizations = Enumerable.Range(1, 3).Select(number => new Guid(number, 0, 0, new byte[8])).ToArray();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var healthy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transientAttempts = 0;
        var unavailableAttempts = 0;
        var schedule = WorkerSchedule.RunAsync(_ => Task.FromResult<IReadOnlyList<Guid>>(organizations),
            async (organization, token) =>
            {
                if (organization == organizations[0])
                {
                    Interlocked.Increment(ref transientAttempts);
                    throw new NpgsqlException("Fixture database timeout", new TimeoutException());
                }
                if (organization == organizations[1])
                {
                    Interlocked.Increment(ref unavailableAttempts);
                    throw new TenantDatabaseUnavailableException("Fixture database identity mismatch");
                }

                healthy.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return true;
            }, stop.Token);
        try
        {
            await healthy.Task.WaitAsync(stop.Token);
            Assert.Equal(1, Volatile.Read(ref transientAttempts));
            Assert.Equal(1, Volatile.Read(ref unavailableAttempts));
        }
        finally
        {
            await stop.CancelAsync();
            try { await schedule; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    [Fact]
    public async Task FillsTwoSlotsAndKeepsAnOrganizationOccupiedUntilItsCallbackStops()
    {
        var organizations = Enumerable.Range(1, 3).Select(number => new Guid(number, 0, 0, new byte[8])).ToArray();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var starts = Channel.CreateUnbounded<Guid>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var schedule = WorkerSchedule.RunAsync(_ => Task.FromResult<IReadOnlyList<Guid>>(organizations),
            async (organization, cancel) =>
            {
                starts.Writer.TryWrite(organization);
                if (organization == organizations[0])
                    await release.Task.WaitAsync(cancel);
                else
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancel);
                return true;
            }, stop.Token);
        try
        {
            Assert.Equal(organizations[0], await starts.Reader.ReadAsync(stop.Token));
            Assert.Equal(organizations[1], await starts.Reader.ReadAsync(stop.Token));
            Assert.False(starts.Reader.TryRead(out _));
            release.SetResult();
            Assert.Equal(organizations[2], await starts.Reader.ReadAsync(stop.Token));
            Assert.False(starts.Reader.TryRead(out _));
        }
        finally
        {
            await stop.CancelAsync();
            try { await schedule; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
