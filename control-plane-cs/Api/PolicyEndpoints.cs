using FleetBench.Data;
using FleetBench.Services;

namespace FleetBench.Api;

public static class PolicyEndpoints
{
    public static IEndpointRouteBuilder MapPolicyEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").RequireAuthorization();

        group.MapGet("/policy", async (MachineRepository repository) => Results.Ok(await repository.GetActivePolicyAsync()));

        group.MapPut("/policy", async (Policy policy, MachineRepository repository) =>
        {
            var active = await repository.GetActivePolicyAsync();
            var updated = policy with { Id = active.Id, Name = active.Name, IsActive = true };
            Validate(updated);
            return Results.Ok(await repository.UpdatePolicyAsync(updated));
        }).AddEndpointFilter<AntiforgeryFilter>();

        group.MapGet("/settings/ambient", async (BenchDbContext db, AmbientSensorService ambient) =>
        {
            using var connection = db.Open();
            return Results.Ok(ambient.Get(connection));
        });

        group.MapPut("/settings/ambient", async (AmbientRequest request, BenchDbContext db, AmbientSensorService ambient) =>
        {
            using var connection = db.Open();
            ambient.SetOverride(connection, request.TempC);
            return Results.Ok(ambient.Get(connection));
        }).AddEndpointFilter<AntiforgeryFilter>();

        return app;
    }

    private static void Validate(Policy policy)
    {
        if (policy.MaxTempMarginC is < 0 or > 60)
        {
            throw new ArgumentOutOfRangeException(nameof(policy.MaxTempMarginC), "Margin must be between 0 and 60 C.");
        }

        if (policy.CapacityCeilingMarginC is < 0 or > 60)
        {
            throw new ArgumentOutOfRangeException(nameof(policy.CapacityCeilingMarginC), "Margin must be between 0 and 60 C.");
        }

        if (policy.MinCoolerTdpRatio is < 0.5 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(policy.MinCoolerTdpRatio), "Ratio must be between 0.5 and 3.");
        }

        if (policy.PollIntervalSec is < 10 or > 86400)
        {
            throw new ArgumentOutOfRangeException(nameof(policy.PollIntervalSec), "Poll interval must be between 10 and 86400 seconds.");
        }

        if (policy.BenchDurationSec is < 30 or > 7200)
        {
            throw new ArgumentOutOfRangeException(nameof(policy.BenchDurationSec), "Duration must be between 30 and 7200 seconds.");
        }

        if (policy.SteadyWindowSec < 10 || policy.SteadyWindowSec > policy.BenchDurationSec)
        {
            throw new ArgumentOutOfRangeException(nameof(policy.SteadyWindowSec), "Steady window must fit inside the bench duration.");
        }
    }
}

public sealed record AmbientRequest(double? TempC);
