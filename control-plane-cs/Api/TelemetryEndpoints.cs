using FleetBench.Data;
using FleetBench.Services;

namespace FleetBench.Api;

public static class TelemetryEndpoints
{
    public static IEndpointRouteBuilder MapTelemetryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/telemetry", async (
            TelemetryPayload payload,
            HttpContext context,
            MachineRepository repository,
            AgentTokenValidator validator,
            UiEventHub events) =>
        {
            if (!validator.TryGetMachineId(context, out var machineId))
            {
                return Results.Unauthorized();
            }

            payload.MachineId = machineId;
            payload.IpAddress ??= context.Connection.RemoteIpAddress?.ToString();
            var outcome = await repository.IngestTelemetryAsync(payload);
            if (outcome.Result == TelemetryIngestResult.IgnoredOrStale)
            {
                return Results.Conflict(new { error = "The run is no longer active.", machineId = outcome.MachineId });
            }

            await events.BroadcastAsync("machine_updated", new { machineId = outcome.MachineId });
            return Results.Ok(new { machineId = outcome.MachineId });
        });

        app.MapGet("/api/runs/{runId:long}/series", async (long runId, MachineRepository repository)
            => await repository.GetSeriesAsync(runId) is { } json
                ? Results.Text(json, "application/json")
                : Results.NotFound())
            .RequireAuthorization();

        return app;
    }
}
