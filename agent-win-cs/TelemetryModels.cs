using System.Text.Json.Serialization;

namespace FleetBench.Agent;

public sealed class TelemetryPayload
{
    [JsonPropertyName("machine_id")]
    public string? MachineId { get; set; }

    [JsonPropertyName("run_id")]
    public long? RunId { get; set; }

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
    public string AgentOs { get; set; } = "windows";

    [JsonPropertyName("agent_runtime")]
    public string AgentRuntime { get; set; } = "agent-win-cs";

    [JsonPropertyName("run_type")]
    public string RunType { get; set; } = "STRESS";

    [JsonPropertyName("smbios")]
    public TelemetrySmbios Smbios { get; set; } = new();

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
    public bool PowerTelemetryAvailable { get; set; }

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
