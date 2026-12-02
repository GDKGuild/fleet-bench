using System.Globalization;
using System.Text.Json;
using FleetBench.Services;
using Microsoft.Data.Sqlite;

namespace FleetBench.Data;

public sealed class MachineRepository(
    BenchDbContext db,
    HardwareIdentityService identity,
    ThermalMathService thermal,
    AmbientSensorService ambient)
{
    private const string CardQuery = """
        SELECT m.id, m.display_id, m.asset_tag, m.hostname, m.stage, m.is_protected, m.is_watch,
               m.agent_os, m.ip_address, m.vendor, m.model, m.cpu_model, m.cpu_tdp_w,
               m.ram_total_gb, m.online_status, m.last_seen_at, m.last_run_at, m.missed_polls,
               m.discovered_at,
               r.id AS run_id, r.run_type AS run_type, r.status AS run_status,
               r.finished_at AS run_finished_at, r.peak_temp_c AS run_peak_temp_c,
               r.steady_temp_c AS run_steady_temp_c, r.tj_max_c AS run_tj_max_c,
               r.thermal_resistance_kw AS run_rtheta, r.cooler_capacity_w AS run_wcap,
               r.power_telemetry_available AS run_power_available
        FROM machines m
        LEFT JOIN benchmark_runs r ON r.id = (
            SELECT id FROM benchmark_runs
            WHERE machine_id = m.id
            ORDER BY COALESCE(finished_at, started_at) DESC, id DESC
            LIMIT 1
        )
        """;

    public async Task<List<MachineCard>> GetCardsAsync(bool includeProtected)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            {CardQuery}
            WHERE ($include = 1 OR m.is_protected = 0)
            ORDER BY m.discovered_at DESC
            """;
        AddParameter(command, "$include", includeProtected ? 1 : 0);

        var cards = new List<MachineCard>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            cards.Add(ReadCard(reader));
        }

        return cards;
    }

    public async Task<MachineCard?> GetCardAsync(string machineId)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = $"{CardQuery} WHERE m.id = $id LIMIT 1";
        AddParameter(command, "$id", machineId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadCard(reader) : null;
    }

    public async Task<bool> MachineExistsAsync(string machineId)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM machines WHERE id = $id";
        AddParameter(command, "$id", machineId);
        return await command.ExecuteScalarAsync() is not null;
    }

    public async Task<FleetCounts> GetCountsAsync()
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(is_protected), 0),
                   COALESCE(SUM(CASE WHEN online_status = 'ONLINE' THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN online_status = 'NOT_ANSWERING' THEN 1 ELSE 0 END), 0)
            FROM machines
            """;
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new FleetCounts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
    }

    public async Task<string> InsertDiscoveredAsync(string ip, string? mac, string? vendor, string? model)
    {
        var normalizedMac = identity.NormalizeMac(mac);
        var fingerprint = identity.ComputeFingerprint(normalizedMac, null);
        if (normalizedMac.Length == 0 && fingerprint is null)
        {
            throw new ArgumentException("Discovery event needs a MAC address.", nameof(mac));
        }

        await using var connection = db.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();

        var existing = await FindDiscoveredIdAsync(connection, transaction, normalizedMac, fingerprint);
        if (existing is not null)
        {
            await ExecuteAsync(connection, transaction, "UPDATE machines SET ip_address = $ip WHERE id = $id",
                ("$ip", ip), ("$id", existing));
            await transaction.CommitAsync();
            return existing;
        }

        var machineId = Guid.CreateVersion7().ToString();
        var displayId = identity.ResolveDisplayId(null, null, normalizedMac, machineId);
        await ExecuteAsync(connection, transaction, """
            INSERT INTO machines (id, display_id, hostname, agent_os, ip_address, mac_address,
                hardware_fingerprint, vendor, model, online_status, discovered_at, updated_at)
            VALUES ($id, $display, $hostname, 'unknown', $ip, $mac, $fingerprint, $vendor, $model,
                'NEVER_CONTACTED', CURRENT_TIMESTAMP, CURRENT_TIMESTAMP)
            """,
            ("$id", machineId), ("$display", displayId), ("$hostname", ip), ("$ip", ip),
            ("$mac", normalizedMac.Length > 0 ? normalizedMac : null), ("$fingerprint", fingerprint),
            ("$vendor", vendor), ("$model", model));
        await AuditAsync(connection, transaction, machineId, "system", "DISCOVERED", $"ip={ip}");
        await transaction.CommitAsync();
        return machineId;
    }

    public async Task<MachineSpecs?> GetSpecsAsync(string machineId)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM machine_specs WHERE machine_id = $id";
        AddParameter(command, "$id", machineId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new MachineSpecs(
            machineId,
            Str(reader, "bios_version"),
            Str(reader, "motherboard"),
            Str(reader, "ram_slots_json"),
            Str(reader, "storage_json"),
            Str(reader, "nics_json"),
            Str(reader, "os_license_info"),
            Str(reader, "inventory_notes"),
            Date(reader, "collected_at") ?? DateTime.MinValue);
    }

    public async Task<Policy> GetActivePolicyAsync()
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM policies WHERE is_active = 1 ORDER BY id LIMIT 1";
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return new Policy(0, "default", 10, 15, 1.0, true, 90, 600, 120, true, true);
        }

        return new Policy(
            reader.GetInt32(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("name")),
            Num(reader, "max_temp_margin_c") ?? 10,
            Num(reader, "capacity_ceiling_margin_c") ?? 15,
            Num(reader, "min_cooler_tdp_ratio") ?? 1.0,
            Bool(reader, "allow_sellable_without_rapl"),
            reader.GetInt32(reader.GetOrdinal("poll_interval_sec")),
            reader.GetInt32(reader.GetOrdinal("bench_duration_sec")),
            reader.GetInt32(reader.GetOrdinal("steady_window_sec")),
            Bool(reader, "auto_protect_on_sellable"),
            Bool(reader, "is_active"));
    }

    public async Task<Policy> UpdatePolicyAsync(Policy policy)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE policies SET
                max_temp_margin_c = $margin,
                capacity_ceiling_margin_c = $capMargin,
                min_cooler_tdp_ratio = $ratio,
                allow_sellable_without_rapl = $allowFallback,
                poll_interval_sec = $poll,
                bench_duration_sec = $duration,
                steady_window_sec = $steady,
                auto_protect_on_sellable = $autoProtect
            WHERE id = $id
            """;
        AddParameter(command, "$margin", policy.MaxTempMarginC);
        AddParameter(command, "$capMargin", policy.CapacityCeilingMarginC);
        AddParameter(command, "$ratio", policy.MinCoolerTdpRatio);
        AddParameter(command, "$allowFallback", policy.AllowSellableWithoutRapl ? 1 : 0);
        AddParameter(command, "$poll", policy.PollIntervalSec);
        AddParameter(command, "$duration", policy.BenchDurationSec);
        AddParameter(command, "$steady", policy.SteadyWindowSec);
        AddParameter(command, "$autoProtect", policy.AutoProtectOnSellable ? 1 : 0);
        AddParameter(command, "$id", policy.Id);
        await command.ExecuteNonQueryAsync();
        return policy;
    }

    public async Task EnrolAsync(string machineId, string actor)
    {
        await using var connection = db.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        var card = await GetCardInTransactionAsync(connection, transaction, machineId)
            ?? throw new KeyNotFoundException($"Machine {machineId} not found.");

        if (card.Stage != "DISCOVERED")
        {
            throw new ConflictException("Only discovered machines can be enrolled.");
        }

        await ExecuteAsync(connection, transaction, """
            UPDATE machines SET stage = 'BENCHED', is_watch = 1, updated_at = CURRENT_TIMESTAMP
            WHERE id = $id
            """, ("$id", machineId));
        await AuditAsync(connection, transaction, machineId, actor, "ENROL", null);
        await transaction.CommitAsync();
    }

    public async Task UnenrolAsync(string machineId, string actor)
    {
        await using var connection = db.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        var card = await GetCardInTransactionAsync(connection, transaction, machineId)
            ?? throw new KeyNotFoundException($"Machine {machineId} not found.");
        ThrowIfProtected(card);

        await ExecuteAsync(connection, transaction, """
            UPDATE machines SET stage = 'DISCOVERED', is_watch = 0, updated_at = CURRENT_TIMESTAMP
            WHERE id = $id
            """, ("$id", machineId));
        await AuditAsync(connection, transaction, machineId, actor, "UNENROL", null);
        await transaction.CommitAsync();
    }

    public async Task SetProtectedAsync(string machineId, bool isProtected, string actor)
    {
        await using var connection = db.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        var card = await GetCardInTransactionAsync(connection, transaction, machineId)
            ?? throw new KeyNotFoundException($"Machine {machineId} not found.");

        await ExecuteAsync(connection, transaction, """
            UPDATE machines SET is_protected = $value, updated_at = CURRENT_TIMESTAMP WHERE id = $id
            """, ("$value", isProtected ? 1 : 0), ("$id", machineId));
        await AuditAsync(connection, transaction, machineId, actor, isProtected ? "PROTECT" : "UNPROTECT", null);
        await transaction.CommitAsync();
    }

    public async Task MarkSellableAsync(string machineId, string actor)
    {
        await using var connection = db.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        var card = await GetCardInTransactionAsync(connection, transaction, machineId)
            ?? throw new KeyNotFoundException($"Machine {machineId} not found.");
        ThrowIfProtected(card);

        if (card.Stage != "BENCHED")
        {
            throw new ConflictException("Only benched machines can be marked sellable.");
        }

        var run = card.LatestRun ?? throw new ConflictException("No benchmark run exists for this machine.");
        var policy = await GetActivePolicyInTransactionAsync(connection, transaction);
        var evaluation = thermal.Evaluate(
            policy,
            run.PeakTempC,
            run.TjMaxC,
            run.CoolerCapacityW,
            card.CpuTdpW,
            run.PowerTelemetryAvailable);

        if (!evaluation.Passed)
        {
            throw new ConflictException(evaluation.Reason ?? "Policy gate failed.");
        }

        await ExecuteAsync(connection, transaction, """
            UPDATE machines SET stage = 'SELLABLE', is_watch = 1,
                is_protected = CASE WHEN $autoProtect = 1 THEN 1 ELSE is_protected END,
                updated_at = CURRENT_TIMESTAMP
            WHERE id = $id
            """, ("$autoProtect", policy.AutoProtectOnSellable ? 1 : 0), ("$id", machineId));
        await AuditAsync(connection, transaction, machineId, actor, "MARK_SELLABLE", evaluation.Reason);
        await transaction.CommitAsync();
    }

    public async Task DemoteAsync(string machineId, string actor)
    {
        await using var connection = db.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        var card = await GetCardInTransactionAsync(connection, transaction, machineId)
            ?? throw new KeyNotFoundException($"Machine {machineId} not found.");
        ThrowIfProtected(card);

        if (card.Stage != "SELLABLE")
        {
            throw new ConflictException("Only sellable machines can be demoted.");
        }

        await ExecuteAsync(connection, transaction, """
            UPDATE machines SET stage = 'BENCHED', updated_at = CURRENT_TIMESTAMP WHERE id = $id
            """, ("$id", machineId));
        await AuditAsync(connection, transaction, machineId, actor, "DEMOTE", null);
        await transaction.CommitAsync();
    }

    public async Task SaveInventoryAsync(string machineId, string? assetTag, string? notes, string actor)
    {
        await using var connection = db.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();

        await ExecuteAsync(connection, transaction, """
            UPDATE machines SET asset_tag = $tag, updated_at = CURRENT_TIMESTAMP WHERE id = $id
            """, ("$tag", assetTag), ("$id", machineId));

        await ExecuteAsync(connection, transaction, """
            INSERT INTO machine_specs (machine_id, inventory_notes, collected_at)
            VALUES ($id, $notes, CURRENT_TIMESTAMP)
            ON CONFLICT(machine_id) DO UPDATE SET inventory_notes = $notes, collected_at = CURRENT_TIMESTAMP
            """, ("$id", machineId), ("$notes", notes));

        await AuditAsync(connection, transaction, machineId, actor, "INVENTORY_SAVE", null);
        await transaction.CommitAsync();
    }

    public async Task<long> StartBenchRunAsync(string machineId, string runType, string actor, int durationSec)
    {
        await using var connection = db.Open();
        await using var transaction = connection.BeginTransaction(deferred: false);
        var card = await GetCardInTransactionAsync(connection, transaction, machineId)
            ?? throw new KeyNotFoundException($"Machine {machineId} not found.");
        ThrowIfProtected(card);

        if (card.OnlineStatus != "ONLINE")
        {
            throw new ConflictException("Machine is not online.");
        }

        await using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = "SELECT COUNT(*) FROM benchmark_runs WHERE machine_id = $id AND status = 'RUNNING'";
        AddParameter(check, "$id", machineId);
        if (Convert.ToInt32(await check.ExecuteScalarAsync()) > 0)
        {
            throw new ConflictException($"Machine {machineId} already has a running benchmark.");
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO benchmark_runs (machine_id, run_type, agent_runtime, started_at, status, power_telemetry_available)
            VALUES ($id, $runType, 'pending', CURRENT_TIMESTAMP, 'RUNNING', 1);
            SELECT last_insert_rowid();
            """;
        AddParameter(command, "$id", machineId);
        AddParameter(command, "$runType", runType);
        var runId = Convert.ToInt64(await command.ExecuteScalarAsync());

        await AuditAsync(connection, transaction, machineId, actor, "BENCH_START", $"duration_sec={durationSec}");
        await transaction.CommitAsync();
        return runId;
    }

    public async Task AbortBenchRunAsync(long runId)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE benchmark_runs SET status = 'ABORTED', finished_at = CURRENT_TIMESTAMP
            WHERE id = $id AND status = 'RUNNING'
            """;
        AddParameter(command, "$id", runId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task AbortBenchRunAsync(string machineId, long runId)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE benchmark_runs SET status = 'ABORTED', finished_at = CURRENT_TIMESTAMP
            WHERE id = $id AND machine_id = $machine AND status = 'RUNNING'
            """;
        AddParameter(command, "$id", runId);
        AddParameter(command, "$machine", machineId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task AbortRunningRunsAsync(string machineId)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE benchmark_runs SET status = 'ABORTED', finished_at = CURRENT_TIMESTAMP
            WHERE machine_id = $id AND status = 'RUNNING'
            """;
        AddParameter(command, "$id", machineId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<TelemetryIngestOutcome> IngestTelemetryAsync(TelemetryPayload payload)
    {
        await using var connection = db.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();

        var machineId = await ResolveMachineIdAsync(connection, transaction, payload);
        var isNew = machineId is null;
        if (isNew)
        {
            machineId = string.IsNullOrWhiteSpace(payload.MachineId)
                ? Guid.CreateVersion7().ToString()
                : payload.MachineId;
        }

        var serial = identity.Sanitize(payload.SerialNumber);
        var board = identity.Sanitize(payload.BoardSerial);
        var mac = identity.NormalizeMac(payload.MacAddress);
        var fingerprint = payload.HardwareFingerprint is { Length: > 0 } supplied
            ? supplied
            : identity.ComputeFingerprint(payload.MacAddress, payload.ProductUuid);
        var smbios = payload.Smbios;
        var cpuTdp = thermal.LookupTdp(smbios?.CpuModel);
        var displayId = identity.ResolveDisplayId(serial, board, payload.MacAddress, machineId!);
        var ipAddress = payload.IpAddress;

        if (isNew)
        {
            await ExecuteAsync(connection, transaction, """
                INSERT INTO machines (id, display_id, serial_number, board_serial, hardware_fingerprint,
                    hostname, agent_os, ip_address, mac_address, vendor, model, cpu_model, cpu_tdp_w,
                    ram_total_gb, online_status, last_seen_at, discovered_at, updated_at)
                VALUES ($id, $display, $serial, $board, $fingerprint, $hostname, $agentOs, $ip, $mac,
                    $vendor, $model, $cpu, $tdp, $ram, 'ONLINE', CURRENT_TIMESTAMP, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP)
                """,
                ("$id", machineId), ("$display", displayId), ("$serial", serial), ("$board", board),
                ("$fingerprint", fingerprint), ("$hostname", payload.Hostname ?? displayId),
                ("$agentOs", payload.AgentOs), ("$ip", ipAddress), ("$mac", mac.Length > 0 ? mac : null),
                ("$vendor", smbios?.Manufacturer), ("$model", smbios?.Model), ("$cpu", smbios?.CpuModel),
                ("$tdp", cpuTdp), ("$ram", smbios?.RamTotalGb));
        }
        else
        {
            await ExecuteAsync(connection, transaction, """
                UPDATE machines SET hostname = COALESCE($hostname, hostname), agent_os = COALESCE($agentOs, agent_os), ip_address = COALESCE($ip, ip_address),
                    vendor = COALESCE($vendor, vendor), model = COALESCE($model, model),
                    cpu_model = COALESCE($cpu, cpu_model), cpu_tdp_w = COALESCE($tdp, cpu_tdp_w),
                    ram_total_gb = COALESCE($ram, ram_total_gb), online_status = 'ONLINE',
                    last_seen_at = CURRENT_TIMESTAMP, missed_polls = 0, updated_at = CURRENT_TIMESTAMP
                WHERE id = $id
                """,
                ("$hostname", payload.Hostname), ("$agentOs", payload.AgentOs), ("$ip", ipAddress),
                ("$vendor", smbios?.Manufacturer), ("$model", smbios?.Model), ("$cpu", smbios?.CpuModel),
                ("$tdp", cpuTdp), ("$ram", smbios?.RamTotalGb), ("$id", machineId));
        }

        await ExecuteAsync(connection, transaction, """
            INSERT INTO machine_specs (machine_id, bios_version, motherboard, ram_slots_json, storage_json, nics_json, os_license_info, collected_at)
            VALUES ($id, $bios, $boardName, $ramSlots, $storage, $nics, $osLicense, CURRENT_TIMESTAMP)
            ON CONFLICT(machine_id) DO UPDATE SET
                bios_version = COALESCE(excluded.bios_version, machine_specs.bios_version),
                motherboard = COALESCE(excluded.motherboard, machine_specs.motherboard),
                ram_slots_json = COALESCE(excluded.ram_slots_json, machine_specs.ram_slots_json),
                storage_json = COALESCE(excluded.storage_json, machine_specs.storage_json),
                nics_json = COALESCE(excluded.nics_json, machine_specs.nics_json),
                os_license_info = COALESCE(excluded.os_license_info, machine_specs.os_license_info),
                collected_at = CURRENT_TIMESTAMP
            """,
            ("$id", machineId), ("$bios", smbios?.BiosVersion), ("$boardName", smbios?.Motherboard),
            ("$ramSlots", smbios?.RamSlotsJson), ("$storage", smbios?.StorageJson),
            ("$nics", smbios?.NicsJson), ("$osLicense", smbios?.OsLicenseInfo));

        var result = TelemetryIngestResult.Ingested;
        if (payload.RunId is not null || payload.RunType != "INVENTORY_ONLY")
        {
            result = await WriteRunAsync(connection, transaction, machineId!, payload, payload.RunId);
        }

        await transaction.CommitAsync();
        return new TelemetryIngestOutcome(machineId!, result);
    }

    public async Task<List<string>> GetOfflineWatchIdsAsync(int intervalSec)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id FROM machines
            WHERE is_watch = 1 AND online_status IN ('ONLINE', 'NOT_ANSWERING')
              AND (last_seen_at IS NULL OR datetime(last_seen_at) < datetime('now', $offset))
            """;
        AddParameter(command, "$offset", $"-{Math.Max(intervalSec, 1)} seconds");
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    public async Task<bool> MarkNotAnsweringAsync(string machineId, int intervalSec)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE machines SET online_status = 'NOT_ANSWERING', missed_polls = missed_polls + 1,
                updated_at = CURRENT_TIMESTAMP
            WHERE id = $id AND online_status IN ('ONLINE', 'NOT_ANSWERING')
              AND (last_seen_at IS NULL OR datetime(last_seen_at) < datetime('now', $offset))
            """;
        AddParameter(command, "$id", machineId);
        AddParameter(command, "$offset", $"-{Math.Max(intervalSec, 1)} seconds");
        return await command.ExecuteNonQueryAsync() > 0;
    }

    public async Task MarkOnlineAsync(string machineId, DateTime? lastSeenAt = null)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = lastSeenAt is null
            ? """
                UPDATE machines SET online_status = 'ONLINE', missed_polls = 0,
                    updated_at = CURRENT_TIMESTAMP
                WHERE id = $id
                """
            : """
                UPDATE machines SET online_status = 'ONLINE', missed_polls = 0,
                    last_seen_at = $lastSeen, updated_at = CURRENT_TIMESTAMP
                WHERE id = $id
                """;
        AddParameter(command, "$id", machineId);
        if (lastSeenAt is { } seenAt)
        {
            AddParameter(command, "$lastSeen", seenAt);
        }

        await command.ExecuteNonQueryAsync();
    }

    public async Task<string?> GetSeriesAsync(long runId)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT telemetry_series_json FROM benchmark_telemetry_series WHERE run_id = $id";
        AddParameter(command, "$id", runId);
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task<TelemetryIngestResult> WriteRunAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string machineId,
        TelemetryPayload payload,
        long? runId)
    {
        var metrics = payload.BenchMetrics;
        var reading = ambient.Get(connection);
        var ambientC = metrics?.AmbientC ?? reading.TempC;
        var ambientSource = metrics?.AmbientSource is "usb_sensor" or "manual_override" or "default_fallback"
            ? metrics.AmbientSource
            : reading.Source;
        var policy = await GetActivePolicyInTransactionAsync(connection, transaction);
        var powerAvailable = metrics?.PowerTelemetryAvailable ?? false;
        var resistance = thermal.Resistance(metrics?.SteadyTempC, ambientC, metrics?.SustainedPowerW)
            ?? metrics?.ThermalResistanceKw;
        var capacity = thermal.Capacity(metrics?.TjMaxC, policy.CapacityCeilingMarginC, ambientC, resistance)
            ?? metrics?.CoolerCapacityW;

        var values = new (string Name, object? Value)[]
        {
            ("$id", machineId),
            ("$runType", payload.RunType == "INVENTORY_ONLY" ? "INVENTORY_ONLY" : "STRESS"),
            ("$runtime", payload.AgentRuntime),
            ("$isa", metrics?.WorkloadIsa),
            ("$peak", metrics?.PeakTempC),
            ("$steady", metrics?.SteadyTempC),
            ("$tjmax", metrics?.TjMaxC),
            ("$ambient", ambientC),
            ("$ambientSource", ambientSource),
            ("$powerAvailable", powerAvailable ? 1 : 0),
            ("$power", metrics?.SustainedPowerW),
            ("$pl1", metrics?.Pl1PowerLimitW),
            ("$resistance", resistance),
            ("$capacity", capacity),
        };

        if (runId is { } existingRunId)
        {
            var updated = await ExecuteAsync(connection, transaction, """
                UPDATE benchmark_runs SET run_type = $runType, agent_runtime = $runtime,
                    workload_isa = $isa, finished_at = CURRENT_TIMESTAMP, status = 'COMPLETED',
                    peak_temp_c = $peak, steady_temp_c = $steady, tj_max_c = $tjmax,
                    ambient_temp_c = $ambient, ambient_source = $ambientSource,
                    power_telemetry_available = $powerAvailable, sustained_power_w = $power,
                    pl1_power_limit_w = $pl1, thermal_resistance_kw = $resistance, cooler_capacity_w = $capacity
                WHERE id = $existingRun AND machine_id = $id
                  AND status IN ('RUNNING', 'COMPLETED')
                """, [.. values, ("$existingRun", existingRunId)]);
            if (updated > 0)
            {
                await FinishRunAsync(connection, transaction, machineId, payload, existingRunId);
                return TelemetryIngestResult.Ingested;
            }

            await using var statusCommand = connection.CreateCommand();
            statusCommand.Transaction = transaction;
            statusCommand.CommandText = "SELECT status FROM benchmark_runs WHERE id = $existingRun";
            AddParameter(statusCommand, "$existingRun", existingRunId);
            var status = await statusCommand.ExecuteScalarAsync() as string;
            return status == "COMPLETED"
                ? TelemetryIngestResult.AlreadyCompleted
                : TelemetryIngestResult.IgnoredOrStale;
        }

        await ExecuteAsync(connection, transaction, """
            UPDATE benchmark_runs SET status = 'ABORTED', finished_at = CURRENT_TIMESTAMP
            WHERE machine_id = $id AND status = 'RUNNING'
            """, ("$id", machineId));

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO benchmark_runs (machine_id, run_type, agent_runtime, workload_isa, started_at, finished_at,
                status, peak_temp_c, steady_temp_c, tj_max_c, ambient_temp_c, ambient_source,
                power_telemetry_available, sustained_power_w, pl1_power_limit_w,
                thermal_resistance_kw, cooler_capacity_w)
            VALUES ($id, $runType, $runtime, $isa, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP, 'COMPLETED',
                $peak, $steady, $tjmax, $ambient, $ambientSource, $powerAvailable,
                $power, $pl1, $resistance, $capacity);
            SELECT last_insert_rowid();
            """;
        foreach (var (name, value) in values)
        {
            AddParameter(command, name, value);
        }

        var newRunId = Convert.ToInt64(await command.ExecuteScalarAsync());
        await FinishRunAsync(connection, transaction, machineId, payload, newRunId);
        return TelemetryIngestResult.Ingested;
    }

    private async Task FinishRunAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string machineId,
        TelemetryPayload payload,
        long runId)
    {
        await ExecuteAsync(connection, transaction, """
            UPDATE machines SET last_run_at = CURRENT_TIMESTAMP WHERE id = $id
            """, ("$id", machineId));

        if (payload.TelemetrySeries is { Count: > 0 })
        {
            var json = JsonSerializer.Serialize(payload.TelemetrySeries);
            await ExecuteAsync(connection, transaction, """
                INSERT OR REPLACE INTO benchmark_telemetry_series (run_id, sample_interval_ms, telemetry_series_json)
                VALUES ($runId, 1000, $json)
                """, ("$runId", runId), ("$json", json));
        }
    }

    private async Task<string?> FindDiscoveredIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string mac,
        string? fingerprint)
    {
        if (mac.Length > 0)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT id FROM machines WHERE mac_address = $mac LIMIT 1";
            AddParameter(command, "$mac", mac);
            if (await command.ExecuteScalarAsync() is string byMac)
            {
                return byMac;
            }
        }

        if (fingerprint is not null)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT id FROM machines WHERE hardware_fingerprint = $fingerprint LIMIT 1";
            AddParameter(command, "$fingerprint", fingerprint);
            return await command.ExecuteScalarAsync() as string;
        }

        return null;
    }

    private async Task<string?> ResolveMachineIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TelemetryPayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.MachineId))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT id FROM machines WHERE id = $id";
            AddParameter(command, "$id", payload.MachineId);
            return await command.ExecuteScalarAsync() as string;
        }

        return identity.FindMachineId(connection, payload);
    }

    private async Task<MachineCard?> GetCardInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string machineId)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"{CardQuery} WHERE m.id = $id LIMIT 1";
        AddParameter(command, "$id", machineId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadCard(reader) : null;
    }

    private async Task<Policy> GetActivePolicyInTransactionAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM policies WHERE is_active = 1 ORDER BY id LIMIT 1";
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return new Policy(0, "default", 10, 15, 1.0, true, 90, 600, 120, true, true);
        }

        return new Policy(
            reader.GetInt32(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("name")),
            Num(reader, "max_temp_margin_c") ?? 10,
            Num(reader, "capacity_ceiling_margin_c") ?? 15,
            Num(reader, "min_cooler_tdp_ratio") ?? 1.0,
            Bool(reader, "allow_sellable_without_rapl"),
            reader.GetInt32(reader.GetOrdinal("poll_interval_sec")),
            reader.GetInt32(reader.GetOrdinal("bench_duration_sec")),
            reader.GetInt32(reader.GetOrdinal("steady_window_sec")),
            Bool(reader, "auto_protect_on_sellable"),
            Bool(reader, "is_active"));
    }

    private static void AddParameter(SqliteCommand command, string name, object? value)
        => command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static async Task<int> ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            AddParameter(command, name, value ?? DBNull.Value);
        }

        return await command.ExecuteNonQueryAsync();
    }

    private static async Task AuditAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string machineId,
        string actor,
        string action,
        string? details)
    {
        await ExecuteAsync(connection, transaction, """
            INSERT INTO audit_logs (machine_id, actor, action, details, created_at)
            VALUES ($machine, $actor, $action, $details, CURRENT_TIMESTAMP)
            """, ("$machine", machineId), ("$actor", actor), ("$action", action), ("$details", details));
    }

    private static void ThrowIfProtected(MachineCard card)
    {
        if (card.IsProtected)
        {
            throw new ConflictException("Machine is protected. Unprotect it first.");
        }
    }

    private static MachineCard ReadCard(SqliteDataReader reader)
    {
        RunSummary? run = null;
        if (reader["run_id"] is not DBNull)
        {
            run = new RunSummary(
                Convert.ToInt64(reader["run_id"]),
                Str(reader, "run_type") ?? "STRESS",
                Str(reader, "run_status") ?? "UNKNOWN",
                Date(reader, "run_finished_at"),
                Num(reader, "run_peak_temp_c"),
                Num(reader, "run_steady_temp_c"),
                Num(reader, "run_tj_max_c"),
                Num(reader, "run_rtheta"),
                Num(reader, "run_wcap"),
                reader["run_power_available"] is not DBNull && Convert.ToInt32(reader["run_power_available"]) == 1);
        }

        return new MachineCard(
            reader.GetString(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("display_id")),
            Str(reader, "asset_tag"),
            reader.GetString(reader.GetOrdinal("hostname")),
            reader.GetString(reader.GetOrdinal("stage")),
            Bool(reader, "is_protected"),
            Bool(reader, "is_watch"),
            Str(reader, "agent_os") ?? "unknown",
            Str(reader, "ip_address"),
            Str(reader, "vendor"),
            Str(reader, "model"),
            Str(reader, "cpu_model"),
            Num(reader, "cpu_tdp_w"),
            Num(reader, "ram_total_gb"),
            reader.GetString(reader.GetOrdinal("online_status")),
            Date(reader, "last_seen_at"),
            Date(reader, "last_run_at"),
            reader.GetInt32(reader.GetOrdinal("missed_polls")),
            Date(reader, "discovered_at") ?? DateTime.MinValue,
            run);
    }

    private static string? Str(SqliteDataReader reader, string name)
        => reader[name] is DBNull ? null : Convert.ToString(reader[name]);

    private static double? Num(SqliteDataReader reader, string name)
        => reader[name] is DBNull ? null : Convert.ToDouble(reader[name], CultureInfo.InvariantCulture);

    private static bool Bool(SqliteDataReader reader, string name)
        => reader[name] is not DBNull && Convert.ToInt32(reader[name], CultureInfo.InvariantCulture) == 1;

    private static DateTime? Date(SqliteDataReader reader, string name)
        => reader[name] is DBNull
            ? null
            : DateTime.TryParse(Convert.ToString(reader[name]), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var value) ? value : null;
}
