using System.Text.Json.Serialization;
using FleetBench.Data;
using FleetBench.Services;

namespace FleetBench.Api;

public static class MachineEndpoints
{
    public static IEndpointRouteBuilder MapMachineEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/machines").RequireAuthorization();

        group.MapGet("", async (bool? includeProtected, MachineRepository repository) =>
        {
            var include = includeProtected ?? false;
            var machines = await repository.GetCardsAsync(include);
            var counts = await repository.GetCountsAsync();
            return Results.Ok(new { machines, counts, includingProtected = include });
        });

        group.MapPost("/{id}/enrol", async (
            string id,
            HttpContext context,
            MachineRepository repository,
            AgentSocketHub agents,
            UiEventHub events) =>
        {
            var actor = Actor(context);
            await repository.EnrolAsync(id, actor);
            await events.BroadcastAsync("machine_updated", new { machineId = id });

            if (agents.HasActiveSession(id))
            {
                try
                {
                    var runId = await repository.StartBenchRunAsync(id, "INVENTORY_ONLY", actor, 1);
                    var sent = await agents.TrySendAsync(id, new
                    {
                        type = "START_BENCH",
                        runId,
                        runType = "INVENTORY_ONLY",
                        durationSec = 1,
                        steadyWindowSec = 0,
                    });
                    if (!sent)
                    {
                        await repository.AbortBenchRunAsync(id, runId);
                    }
                }
                catch (ConflictException)
                {
                    // Machine is protected, offline, or already running a benchmark; enrol still succeeded.
                }
            }

            return Results.NoContent();
        }).AddEndpointFilter<AntiforgeryFilter>();

        group.MapPost("/{id}/unenrol", async (string id, HttpContext context, MachineRepository repository, UiEventHub events) =>
        {
            await repository.UnenrolAsync(id, Actor(context));
            await events.BroadcastAsync("machine_updated", new { machineId = id });
            return Results.NoContent();
        }).AddEndpointFilter<AntiforgeryFilter>();

        group.MapPost("/{id}/protect", async (string id, ProtectRequest request, HttpContext context, MachineRepository repository, UiEventHub events) =>
        {
            await repository.SetProtectedAsync(id, request.Protected, Actor(context));
            await events.BroadcastAsync("machine_updated", new { machineId = id });
            return Results.NoContent();
        }).AddEndpointFilter<AntiforgeryFilter>();

        group.MapPost("/{id}/sellable", async (string id, HttpContext context, MachineRepository repository, UiEventHub events) =>
        {
            await repository.MarkSellableAsync(id, Actor(context));
            await events.BroadcastAsync("machine_updated", new { machineId = id });
            return Results.NoContent();
        }).AddEndpointFilter<AntiforgeryFilter>();

        group.MapPost("/{id}/demote", async (string id, HttpContext context, MachineRepository repository, UiEventHub events) =>
        {
            await repository.DemoteAsync(id, Actor(context));
            await events.BroadcastAsync("machine_updated", new { machineId = id });
            return Results.NoContent();
        }).AddEndpointFilter<AntiforgeryFilter>();

        group.MapGet("/{id}/specs", async (string id, MachineRepository repository)
            => await repository.GetSpecsAsync(id) is { } specs ? Results.Ok(specs) : Results.NotFound());

        group.MapPut("/{id}/inventory", async (string id, InventoryRequest request, HttpContext context, MachineRepository repository, UiEventHub events) =>
        {
            await repository.SaveInventoryAsync(id, request.AssetTag, request.Notes, Actor(context));
            await events.BroadcastAsync("machine_updated", new { machineId = id });
            return Results.NoContent();
        }).AddEndpointFilter<AntiforgeryFilter>();

        group.MapPost("/{id}/bench", async (
            string id,
            BenchRequest request,
            HttpContext context,
            MachineRepository repository,
            AgentSocketHub agents,
            UiEventHub events,
            AmbientSensorService ambient,
            BenchDbContext db) =>
        {
            var runType = request.RunType == "INVENTORY_ONLY" ? "INVENTORY_ONLY" : "STRESS";
            if (request.DurationSec < 1 || request.DurationSec > 86400)
            {
                throw new ArgumentOutOfRangeException(nameof(request.DurationSec), "durationSec must be between 1 and 86400");
            }

            var policy = await repository.GetActivePolicyAsync();
            if (policy.SteadyWindowSec < 0 || policy.SteadyWindowSec > request.DurationSec)
            {
                throw new ArgumentOutOfRangeException(nameof(policy.SteadyWindowSec), "steadyWindowSec must be between 0 and durationSec.");
            }

            if (!agents.HasActiveSession(id))
            {
                throw new ConflictException("No active agent session for this machine.");
            }

            var actor = Actor(context);
            var runId = await repository.StartBenchRunAsync(id, runType, actor, request.DurationSec);

            using var connection = db.Open();
            var reading = ambient.Get(connection);
            var steadyWindowSec = policy.SteadyWindowSec;
            var command = new
            {
                type = "START_BENCH",
                runId,
                runType,
                durationSec = request.DurationSec,
                steadyWindowSec,
                ambientC = reading.TempC,
                ambientSource = reading.Source,
                capacityCeilingMarginC = policy.CapacityCeilingMarginC,
            };

            if (!await agents.TrySendAsync(id, command))
            {
                await repository.AbortBenchRunAsync(id, runId);
                return Results.Json(
                    new { error = "The agent session could not accept the benchmark." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            await events.BroadcastAsync("bench_started", new { machineId = id, runId });
            return Results.Accepted($"/api/runs/{runId}/series", new { runId });
        }).AddEndpointFilter<AntiforgeryFilter>();

        return app;
    }

    private static string Actor(HttpContext context) => context.User.Identity?.Name ?? "system";
}

public sealed record ProtectRequest([property: JsonPropertyName("protected")] bool Protected);

public sealed record InventoryRequest(string? AssetTag, string? Notes);

public sealed record BenchRequest(string? RunType, int DurationSec = 600);
