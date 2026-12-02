using System.Collections.Concurrent;
using FleetBench.Api;
using FleetBench.Data;

namespace FleetBench.Services;

public sealed class HeartbeatMonitorService(
    MachineRepository repository,
    AgentSocketHub agents,
    UiEventHub events,
    ILogger<HeartbeatMonitorService> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<string, int> _healthyIntervals = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var nextCheck = DateTime.UtcNow;

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (DateTime.UtcNow < nextCheck)
            {
                continue;
            }

            var policy = await repository.GetActivePolicyAsync();
            var interval = Math.Max(policy.PollIntervalSec, 10);
            nextCheck = DateTime.UtcNow.AddSeconds(interval);

            try
            {
                await EvaluateAsync(interval, stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Heartbeat evaluation failed.");
            }
        }
    }

    private async Task EvaluateAsync(int intervalSec, CancellationToken stoppingToken)
    {
        var staleIds = await repository.GetOfflineWatchIdsAsync(intervalSec);
        stoppingToken.ThrowIfCancellationRequested();

        foreach (var machineId in staleIds)
        {
            if (agents.TryGetActiveSessionLastFrameAt(machineId, TimeSpan.FromSeconds(intervalSec), out var lastFrameAt))
            {
                var healthy = _healthyIntervals.AddOrUpdate(machineId, 1, (_, count) => count + 1);
                if (healthy >= 2)
                {
                    await repository.MarkOnlineAsync(machineId, lastFrameAt);
                    _healthyIntervals.TryRemove(machineId, out _);
                    await events.BroadcastAsync("machine_online", new { machineId });
                }

                continue;
            }

            _healthyIntervals.TryRemove(machineId, out _);
            var card = await repository.GetCardAsync(machineId);
            if (card is null)
            {
                continue;
            }

            if (await repository.MarkNotAnsweringAsync(machineId, intervalSec))
            {
                await repository.AbortRunningRunsAsync(machineId);
                await events.BroadcastAsync("machine_not_answering", new
                {
                    machineId,
                    missedPolls = card.MissedPolls + 1,
                    lastSeenAt = card.LastSeenAt,
                });
            }
        }
    }
}
