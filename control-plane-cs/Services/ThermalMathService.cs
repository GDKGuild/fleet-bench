using System.Text.Json;
using FleetBench.Data;

namespace FleetBench.Services;

public sealed record PolicyEvaluation(bool Passed, bool Gate1Passed, bool Gate2Passed, bool Gate2Applicable, string? Reason);

public sealed class ThermalMathService
{
    private readonly Dictionary<string, double> _tdpCatalog;

    public ThermalMathService(IWebHostEnvironment environment)
    {
        var catalogPath = Path.Combine(environment.ContentRootPath, "Data", "cpu_tdp_catalog.json");
        _tdpCatalog = File.Exists(catalogPath)
            ? JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(catalogPath)) ?? []
            : [];
    }

    public double? LookupTdp(string? cpuModel)
    {
        if (string.IsNullOrWhiteSpace(cpuModel))
        {
            return null;
        }

        if (_tdpCatalog.TryGetValue(cpuModel, out var exact))
        {
            return exact;
        }

        var match = _tdpCatalog.FirstOrDefault(entry =>
            cpuModel.Contains(entry.Key, StringComparison.OrdinalIgnoreCase));
        return match.Value == 0 ? null : match.Value;
    }

    public double? Resistance(double? steadyTempC, double? ambientC, double? sustainedPowerW)
    {
        if (steadyTempC is null || ambientC is null || sustainedPowerW is null || sustainedPowerW <= 0)
        {
            return null;
        }

        var resistance = (steadyTempC.Value - ambientC.Value) / sustainedPowerW.Value;
        return resistance > 0 ? resistance : null;
    }

    public double? Capacity(double? tjMaxC, double capacityMarginC, double? ambientC, double? resistance)
    {
        if (tjMaxC is null || ambientC is null || resistance is null || resistance <= 0)
        {
            return null;
        }

        var headroom = tjMaxC.Value - capacityMarginC - ambientC.Value;
        return headroom > 0 ? headroom / resistance.Value : null;
    }

    public PolicyEvaluation Evaluate(
        Policy policy,
        double? peakTempC,
        double? tjMaxC,
        double? coolerCapacityW,
        double? cpuTdpW,
        bool powerTelemetryAvailable)
    {
        var gate1 = peakTempC is not null && tjMaxC is not null
            && peakTempC <= tjMaxC - policy.MaxTempMarginC;

        var gate2Applicable = powerTelemetryAvailable && cpuTdpW is not null && cpuTdpW > 0;
        var gate2 = !gate2Applicable
            || (coolerCapacityW is not null && coolerCapacityW >= cpuTdpW * policy.MinCoolerTdpRatio);

        var missingPowerFallback = !powerTelemetryAvailable && !policy.AllowSellableWithoutRapl;
        var passed = gate1 && gate2 && !missingPowerFallback;

        var reason = !gate1 ? "Thermal headroom exceeded"
            : missingPowerFallback ? "Power telemetry unavailable and policy forbids fallback"
            : !gate2 ? "Cooler capacity below CPU TDP requirement"
            : null;

        return new PolicyEvaluation(passed, gate1, gate2, gate2Applicable, reason);
    }
}
