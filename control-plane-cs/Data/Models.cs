using System.Text.Json.Serialization;

namespace FleetBench.Data;

public sealed record MachineCard(
    string Id,
    string DisplayId,
    string? AssetTag,
    string Hostname,
    string Stage,
    bool IsProtected,
    bool IsWatch,
    string AgentOs,
    string? IpAddress,
    string? Vendor,
    string? Model,
    string? CpuModel,
    double? CpuTdpW,
    double? RamTotalGb,
    string OnlineStatus,
    DateTime? LastSeenAt,
    DateTime? LastRunAt,
    int MissedPolls,
    DateTime DiscoveredAt,
    RunSummary? LatestRun);

public sealed record RunSummary(
    long Id,
    string RunType,
    string Status,
    DateTime? FinishedAt,
    double? PeakTempC,
    double? SteadyTempC,
    double? TjMaxC,
    double? ThermalResistanceKw,
    double? CoolerCapacityW,
    bool PowerTelemetryAvailable);

public sealed record MachineSpecs(
    string MachineId,
    string? BiosVersion,
    string? Motherboard,
    string? RamSlotsJson,
    string? StorageJson,
    string? NicsJson,
    string? OsLicenseInfo,
    string? InventoryNotes,
    DateTime CollectedAt);

public sealed record Policy(
    int Id,
    string Name,
    double MaxTempMarginC,
    double CapacityCeilingMarginC,
    double MinCoolerTdpRatio,
    bool AllowSellableWithoutRapl,
    int PollIntervalSec,
    int BenchDurationSec,
    int SteadyWindowSec,
    bool AutoProtectOnSellable,
    bool IsActive);

public sealed record FleetCounts(int Total, int Protected, int Online, int NotAnswering);

public sealed class TelemetryPayload
{
    [JsonPropertyName("machine_id")]
    public string? MachineId { get; set; }

    [JsonPropertyName("serial_number")]
    public string? SerialNumber { get; set; }

    [JsonPropertyName("board_serial")]
    public string? BoardSerial { get; set; }

    [JsonPropertyName("hardware_fingerprint")]
    public string? HardwareFingerprint { get; set; }

    [JsonPropertyName("product_uuid")]
    public string? ProductUuid { get; set; }

    [JsonPropertyName("mac_address")]
    public string? MacAddress { get; set; }

    [JsonPropertyName("hostname")]
    public string? Hostname { get; set; }

    [JsonPropertyName("ip_address")]
    public string? IpAddress { get; set; }

    [JsonPropertyName("agent_os")]
    public string AgentOs { get; set; } = "unknown";

    [JsonPropertyName("agent_runtime")]
    public string AgentRuntime { get; set; } = "unknown";

    [JsonPropertyName("run_type")]
    public string RunType { get; set; } = "STRESS";

    [JsonPropertyName("run_id")]
    public long? RunId { get; set; }

    [JsonPropertyName("smbios")]
    public TelemetrySmbios? Smbios { get; set; }

    [JsonPropertyName("bench_metrics")]
    public TelemetryMetrics? BenchMetrics { get; set; }

    [JsonPropertyName("telemetry_series")]
    public List<TelemetrySample>? TelemetrySeries { get; set; }
}

public sealed class TelemetrySmbios
{
    [JsonPropertyName("manufacturer")]
    public string? Manufacturer { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("cpu_model")]
    public string? CpuModel { get; set; }

    [JsonPropertyName("ram_total_gb")]
    public double? RamTotalGb { get; set; }

    [JsonPropertyName("bios_version")]
    public string? BiosVersion { get; set; }

    [JsonPropertyName("motherboard")]
    public string? Motherboard { get; set; }

    [JsonPropertyName("ram_slots_json")]
    public string? RamSlotsJson { get; set; }

    [JsonPropertyName("storage_json")]
    public string? StorageJson { get; set; }

    [JsonPropertyName("nics_json")]
    public string? NicsJson { get; set; }

    [JsonPropertyName("os_license_info")]
    public string? OsLicenseInfo { get; set; }
}

public sealed class TelemetryMetrics
{
    [JsonPropertyName("workload_isa")]
    public string? WorkloadIsa { get; set; }

    [JsonPropertyName("duration_sec")]
    public int DurationSec { get; set; }

    [JsonPropertyName("steady_window_sec")]
    public int SteadyWindowSec { get; set; }

    [JsonPropertyName("peak_temp_c")]
    public double? PeakTempC { get; set; }

    [JsonPropertyName("steady_temp_c")]
    public double? SteadyTempC { get; set; }

    [JsonPropertyName("tj_max_c")]
    public double? TjMaxC { get; set; }

    [JsonPropertyName("ambient_c")]
    public double? AmbientC { get; set; }

    [JsonPropertyName("ambient_source")]
    public string? AmbientSource { get; set; }

    [JsonPropertyName("power_telemetry_available")]
    public bool PowerTelemetryAvailable { get; set; } = true;

    [JsonPropertyName("sustained_power_w")]
    public double? SustainedPowerW { get; set; }

    [JsonPropertyName("pl1_power_limit_w")]
    public double? Pl1PowerLimitW { get; set; }

    [JsonPropertyName("thermal_resistance_kw")]
    public double? ThermalResistanceKw { get; set; }

    [JsonPropertyName("cooler_capacity_w")]
    public double? CoolerCapacityW { get; set; }
}

public sealed class TelemetrySample
{
    [JsonPropertyName("t_sec")]
    public int TSec { get; set; }

    [JsonPropertyName("temp_c")]
    public double TempC { get; set; }

    [JsonPropertyName("power_w")]
    public double? PowerW { get; set; }
}

public sealed class ConflictException(string message) : Exception(message);

public enum TelemetryIngestResult
{
    Ingested,
    AlreadyCompleted,
    IgnoredOrStale,
}

public sealed record TelemetryIngestOutcome(string MachineId, TelemetryIngestResult Result);
