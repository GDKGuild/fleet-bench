using System.Text.Json;

namespace FleetBench.Agent;

public static class TelemetryMath
{
    private const double CapMarginC = 15.0;

    public static TelemetryMetrics Derive(
        IReadOnlyList<TelemetrySample> samples,
        StartBenchFrame command,
        string workloadIsa,
        double? tjMaxC,
        bool powerAvailable)
    {
        var steadyStart = command.DurationSec - command.SteadyWindowSec;
        var steadySamples = samples.Where(sample => sample.TSec >= steadyStart).ToList();
        var peakTempC = samples.Count == 0 ? (double?)null : samples.Max(sample => sample.TempC);
        var steadyTempC = Mean(steadySamples.Select(sample => sample.TempC));
        var sustainedPowerW = Mean(steadySamples.Select(sample => sample.PowerW).Where(value => value.HasValue).Select(value => value!.Value));
        var thermalResistanceKw = steadyTempC is double temperature &&
            command.AmbientC is double ambient &&
            sustainedPowerW is double power && power > 0.0
                ? (temperature - ambient) / power
                : (double?)null;
        var capMarginC = command.CapacityCeilingMarginC ?? CapMarginC;
        var coolerCapacityW = thermalResistanceKw is double resistance &&
            command.AmbientC is double ambientForCapacity &&
            tjMaxC is double ceiling && resistance > 0.0
                ? (ceiling - capMarginC - ambientForCapacity) / resistance
                : (double?)null;

        return new TelemetryMetrics
        {
            WorkloadIsa = workloadIsa,
            DurationSec = command.DurationSec,
            SteadyWindowSec = command.SteadyWindowSec,
            PeakTempC = peakTempC,
            SteadyTempC = steadyTempC,
            TjMaxC = tjMaxC,
            AmbientC = command.AmbientC,
            AmbientSource = command.AmbientSource,
            PowerTelemetryAvailable = powerAvailable,
            SustainedPowerW = sustainedPowerW,
            Pl1PowerLimitW = null,
            ThermalResistanceKw = thermalResistanceKw,
            CoolerCapacityW = coolerCapacityW,
        };
    }

    public static TelemetryPayload BuildPayload(
        AgentConfig config,
        HardwareIdentity identity,
        string runType,
        long? runId,
        TelemetryMetrics? metrics,
        IReadOnlyList<TelemetrySample>? series)
    {
        return new TelemetryPayload
        {
            MachineId = config.MachineId,
            RunId = runId,
            SerialNumber = identity.SerialNumber,
            BoardSerial = identity.BoardSerial,
            HardwareFingerprint = null,
            ProductUuid = identity.ProductUuid,
            MacAddress = identity.MacAddress,
            Hostname = identity.Hostname,
            IpAddress = identity.IpAddress,
            AgentOs = "windows",
            AgentRuntime = "agent-win-cs",
            RunType = runType,
            Smbios = new TelemetrySmbios
            {
                Manufacturer = identity.Manufacturer,
                Model = identity.Model,
                CpuModel = identity.CpuModel,
                RamTotalGb = identity.RamTotalGb,
                BiosVersion = identity.BiosVersion,
                Motherboard = identity.Motherboard,
                RamSlotsJson = identity.RamSlotsJson,
                StorageJson = identity.StorageJson,
                NicsJson = identity.NicsJson,
                OsLicenseInfo = identity.OsLicenseInfo,
            },
            BenchMetrics = metrics,
            TelemetrySeries = series is null ? null : series.ToList(),
        };
    }

    public static string Serialize(TelemetryPayload payload) => JsonSerializer.Serialize(payload);

    private static double? Mean(IEnumerable<double> values)
    {
        var total = 0.0;
        var count = 0;
        foreach (var value in values)
        {
            total += value;
            count++;
        }

        return count == 0 ? null : total / count;
    }
}
