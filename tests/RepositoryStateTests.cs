using FleetBench.Data;
using FleetBench.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FleetBench.Tests;

public sealed class RepositoryStateTests
{
    [Fact]
    public async Task Lifecycle_EnforcesStageAndProtectionGuards()
    {
        var repository = CreateRepository(out var db, out var machineId);

        Assert.Equal("DISCOVERED", (await repository.GetCardAsync(machineId))!.Stage);

        await repository.EnrolAsync(machineId, "test");
        Assert.Equal("BENCHED", (await repository.GetCardAsync(machineId))!.Stage);
        await Assert.ThrowsAsync<ConflictException>(() => repository.EnrolAsync(machineId, "test"));

        await repository.MarkSellableAsync(machineId, "test");
        var sellable = (await repository.GetCardAsync(machineId))!;
        Assert.Equal("SELLABLE", sellable.Stage);
        Assert.True(sellable.IsProtected);
        await Assert.ThrowsAsync<ConflictException>(() => repository.DemoteAsync(machineId, "test"));

        await repository.SetProtectedAsync(machineId, false, "test");
        await repository.DemoteAsync(machineId, "test");
        Assert.Equal("BENCHED", (await repository.GetCardAsync(machineId))!.Stage);

        await repository.UnenrolAsync(machineId, "test");
        Assert.Equal("DISCOVERED", (await repository.GetCardAsync(machineId))!.Stage);
        await Assert.ThrowsAsync<ConflictException>(() => repository.MarkSellableAsync(machineId, "test"));
    }

    [Fact]
    public async Task IngestTelemetry_FallsBackWhenAgentReportsUnknownAmbientSource()
    {
        var repository = CreateRepository(out var db, out var machineId);

        await repository.IngestTelemetryAsync(new TelemetryPayload
        {
            MachineId = machineId,
            BenchMetrics = new TelemetryMetrics { AmbientSource = "bogus" },
        });

        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ambient_source FROM benchmark_runs
            WHERE machine_id = $id ORDER BY id DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$id", machineId);
        Assert.Equal("default_fallback", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task IngestTelemetry_UsesAgentSuppliedMachineIdForNewMachines()
    {
        var repository = CreateRepository(out _, out _);
        var suppliedId = "01936a4e-8b20-7c4d-a120-9f8e1c4b2a10";

        var outcome = await repository.IngestTelemetryAsync(new TelemetryPayload
        {
            MachineId = suppliedId,
        });

        Assert.Equal(suppliedId, outcome.MachineId);
        Assert.NotNull(await repository.GetCardAsync(suppliedId));
    }

    [Fact]
    public async Task IngestTelemetry_DoesNotFallBackToHardwareWhenAgentIdIsUnknown()
    {
        var repository = CreateRepository(out _, out var existingId);
        var suppliedId = "01936a4e-8b20-7c4d-a120-9f8e1c4b2a10";
        var original = (await repository.GetCardAsync(existingId))!;

        var outcome = await repository.IngestTelemetryAsync(new TelemetryPayload
        {
            MachineId = suppliedId,
            SerialNumber = original.DisplayId,
            Hostname = "intruder",
        });

        Assert.Equal(suppliedId, outcome.MachineId);
        Assert.NotNull(await repository.GetCardAsync(suppliedId));
        var unchanged = (await repository.GetCardAsync(existingId))!;
        Assert.Equal(original.DisplayId, unchanged.DisplayId);
        Assert.Equal(original.Hostname, unchanged.Hostname);
    }

    [Fact]
    public async Task InsertDiscovered_ReusesMachineWithSameMac()
    {
        var repository = CreateRepository(out _, out _);

        var firstId = await repository.InsertDiscoveredAsync("192.168.1.42", "a0:d3:c1:14:8e:22", null, null);
        var secondId = await repository.InsertDiscoveredAsync("192.168.1.43", "A0-D3-C1-14-8E-22", null, null);
        var card = await repository.GetCardAsync(firstId);

        Assert.Equal(firstId, secondId);
        Assert.Equal("192.168.1.43", card!.IpAddress);
        Assert.Equal("MAC-A0D3C1148E22", card.DisplayId);
        Assert.Equal("DISCOVERED", card.Stage);
        Assert.Single(await repository.GetCardsAsync(true), c => c.DisplayId == "MAC-A0D3C1148E22");
    }

    [Fact]
    public async Task IngestTelemetry_InventoryOnlyWithoutRunIdDoesNotInsertRun()
    {
        var repository = CreateRepository(out var db, out var machineId);
        var before = await CountRunsAsync(db, machineId);

        await repository.IngestTelemetryAsync(new TelemetryPayload
        {
            MachineId = machineId,
            RunType = "INVENTORY_ONLY",
        });

        Assert.Equal(before, await CountRunsAsync(db, machineId));
    }

    [Fact]
    public async Task StartBenchRun_RejectsSecondRunningRun()
    {
        var repository = CreateRepository(out var db, out var machineId);
        var runId = await repository.StartBenchRunAsync(machineId, "STRESS", "test", 600);

        await Assert.ThrowsAsync<ConflictException>(
            () => repository.StartBenchRunAsync(machineId, "STRESS", "test", 600));

        var (status, _, _) = await ReadRunAsync(db, runId);
        Assert.Equal("RUNNING", status);
    }

    [Fact]
    public async Task AbortRunningRuns_ClosesRunsForMachine()
    {
        var repository = CreateRepository(out var db, out var machineId);
        var runId = await repository.StartBenchRunAsync(machineId, "STRESS", "test", 600);

        await repository.AbortRunningRunsAsync(machineId);
        var (status, _, finishedAt) = await ReadRunAsync(db, runId);

        Assert.Equal("ABORTED", status);
        Assert.NotNull(finishedAt);
    }

    [Fact]
    public async Task IngestTelemetry_RunIdClosesMatchingRunAndRetriesDoNotDuplicateSeries()
    {
        var repository = CreateRepository(out var db, out var machineId);
        var runId = await repository.StartBenchRunAsync(machineId, "STRESS", "test", 600);
        var payload = new TelemetryPayload
        {
            MachineId = machineId,
            RunId = runId,
            BenchMetrics = new TelemetryMetrics { PeakTempC = 91, AmbientSource = "manual_override" },
            TelemetrySeries = [new TelemetrySample { TSec = 1, TempC = 80 }],
        };

        var outcome = await repository.IngestTelemetryAsync(payload);
        var (status, peak, finishedAt) = await ReadRunAsync(db, runId);

        Assert.Equal(TelemetryIngestResult.Ingested, outcome.Result);
        Assert.Equal("COMPLETED", status);
        Assert.Equal(91d, peak);
        Assert.NotNull(finishedAt);
        Assert.Equal(2L, await CountRunsAsync(db, machineId));

        for (var replay = 0; replay < 3; replay++)
        {
            await repository.IngestTelemetryAsync(payload);
            Assert.Equal(2L, await CountRunsAsync(db, machineId));
        }

        Assert.Equal(1L, await CountSeriesAsync(db, runId));
    }

    [Fact]
    public async Task IngestTelemetry_UnknownRunIdDoesNotInsertFallback()
    {
        var repository = CreateRepository(out var db, out var machineId);
        var before = await CountRunsAsync(db, machineId);

        var outcome = await repository.IngestTelemetryAsync(new TelemetryPayload
        {
            MachineId = machineId,
            RunId = 999999,
            BenchMetrics = new TelemetryMetrics { PeakTempC = 77 },
        });

        Assert.Equal(TelemetryIngestResult.IgnoredOrStale, outcome.Result);
        Assert.Equal(before, await CountRunsAsync(db, machineId));
        var (status, _, _) = await ReadRunAsync(db, 999999);
        Assert.Null(status);
    }

    [Fact]
    public async Task IngestTelemetry_DoesNotResurrectAbortedRun()
    {
        var repository = CreateRepository(out var db, out var machineId);
        var runId = await repository.StartBenchRunAsync(machineId, "STRESS", "test", 600);
        await repository.AbortRunningRunsAsync(machineId);

        var before = await CountRunsAsync(db, machineId);
        var outcome = await repository.IngestTelemetryAsync(new TelemetryPayload
        {
            MachineId = machineId,
            RunId = runId,
            BenchMetrics = new TelemetryMetrics { PeakTempC = 91 },
        });

        Assert.Equal(TelemetryIngestResult.IgnoredOrStale, outcome.Result);
        Assert.Equal(before, await CountRunsAsync(db, machineId));
        var (status, _, _) = await ReadRunAsync(db, runId);
        Assert.Equal("ABORTED", status);
    }

    [Fact]
    public async Task IngestTelemetry_UnsolicitedTelemetryAbortsStaleRunAndInsertsCompletedRun()
    {
        var repository = CreateRepository(out var db, out var machineId);
        var staleRunId = await repository.StartBenchRunAsync(machineId, "STRESS", "test", 600);
        var before = await CountRunsAsync(db, machineId);

        var outcome = await repository.IngestTelemetryAsync(new TelemetryPayload
        {
            MachineId = machineId,
            BenchMetrics = new TelemetryMetrics { PeakTempC = 77 },
        });

        Assert.Equal(TelemetryIngestResult.Ingested, outcome.Result);
        Assert.Equal(before + 1, await CountRunsAsync(db, machineId));
        var (status, _, _) = await ReadRunAsync(db, staleRunId);
        Assert.Equal("ABORTED", status);
    }

    [Fact]
    public async Task MarkNotAnswering_IncrementsMissedPollsCumulativelyForStaleRows()
    {
        var repository = CreateRepository(out var db, out var machineId);
        await using (var connection = db.Open())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE machines SET last_seen_at = '2020-01-01 00:00:00', missed_polls = 3 WHERE id = $id";
            command.Parameters.AddWithValue("$id", machineId);
            await command.ExecuteNonQueryAsync();
        }

        Assert.True(await repository.MarkNotAnsweringAsync(machineId, 90));
        Assert.True(await repository.MarkNotAnsweringAsync(machineId, 90));

        await using var check = db.Open();
        await using var checkCommand = check.CreateCommand();
        checkCommand.CommandText = "SELECT online_status, missed_polls FROM machines WHERE id = $id";
        checkCommand.Parameters.AddWithValue("$id", machineId);
        await using var checkReader = await checkCommand.ExecuteReaderAsync();
        Assert.True(await checkReader.ReadAsync());
        Assert.Equal("NOT_ANSWERING", checkReader.GetString(0));
        Assert.Equal(5, checkReader.GetInt32(1));

        await repository.MarkOnlineAsync(machineId, DateTime.UtcNow);
        Assert.False(await repository.MarkNotAnsweringAsync(machineId, 90));
    }

    [Fact]
    public async Task IngestTelemetry_UsesActivePolicyCapacityCeilingMarginAndSavesFullSpecs()
    {
        var repository = CreateRepository(out _, out var machineId);
        var active = await repository.GetActivePolicyAsync();
        await repository.UpdatePolicyAsync(active with { CapacityCeilingMarginC = 25.0 });

        await repository.IngestTelemetryAsync(new TelemetryPayload
        {
            MachineId = machineId,
            Smbios = new TelemetrySmbios
            {
                RamSlotsJson = "[{\"capacity_gb\":8,\"speed_mhz\":1600}]",
                StorageJson = "[{\"model\":\"Samsung SSD\",\"size_gb\":256}]",
                NicsJson = "[{\"name\":\"eth0\",\"mac\":\"a0:d3:c1:14:8e:22\"}]",
                OsLicenseInfo = "Linux 6.12",
            },
            BenchMetrics = new TelemetryMetrics
            {
                PeakTempC = 85.0,
                SteadyTempC = 80.0,
                TjMaxC = 100.0,
                AmbientC = 25.0,
                AmbientSource = "manual_override",
                SustainedPowerW = 55.0,
                CoolerCapacityW = 999.0,
                PowerTelemetryAvailable = true,
            },
        });

        var card = (await repository.GetCardAsync(machineId))!;
        Assert.NotNull(card.LatestRun);
        // R_theta = (80 - 25) / 55 = 1.0 K/W; W_cap = (100 - 25 - 25) / 1.0 = 50.0 W (policy margin 25, not hardcoded 15 or agent 999)
        Assert.InRange(card.LatestRun!.CoolerCapacityW!.Value, 49.9, 50.1);

        var specs = (await repository.GetSpecsAsync(machineId))!;
        Assert.Equal("[{\"capacity_gb\":8,\"speed_mhz\":1600}]", specs.RamSlotsJson);
        Assert.Equal("[{\"model\":\"Samsung SSD\",\"size_gb\":256}]", specs.StorageJson);
        Assert.Equal("[{\"name\":\"eth0\",\"mac\":\"a0:d3:c1:14:8e:22\"}]", specs.NicsJson);
        Assert.Equal("Linux 6.12", specs.OsLicenseInfo);
    }

    [Fact]
    public async Task MarkOnline_UsesSuppliedTimestampAndLeavesItAloneOtherwise()
    {
        var repository = CreateRepository(out var db, out var machineId);
        var seenAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        await repository.MarkOnlineAsync(machineId, seenAt);
        await repository.MarkOnlineAsync(machineId);

        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT last_seen_at FROM machines WHERE id = $id";
        command.Parameters.AddWithValue("$id", machineId);
        Assert.Equal(seenAt.ToString("yyyy-MM-dd HH:mm:ss"), await command.ExecuteScalarAsync() as string);
    }

    private static async Task<long> CountRunsAsync(BenchDbContext db, string machineId)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM benchmark_runs WHERE machine_id = $id";
        command.Parameters.AddWithValue("$id", machineId);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> CountSeriesAsync(BenchDbContext db, long runId)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM benchmark_telemetry_series WHERE run_id = $id";
        command.Parameters.AddWithValue("$id", runId);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<(string? Status, double? Peak, string? FinishedAt)> ReadRunAsync(
        BenchDbContext db,
        long runId)
    {
        await using var connection = db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT status, peak_temp_c, finished_at FROM benchmark_runs WHERE id = $id";
        command.Parameters.AddWithValue("$id", runId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return (null, null, null);
        }

        return (
            reader.GetString(0),
            reader[1] is DBNull ? null : Convert.ToDouble(reader[1]),
            reader[2] is DBNull ? null : Convert.ToString(reader[2]));
    }

    [Fact]
    public async Task StartBenchRun_ParallelStartsAllowOnlyOne()
    {
        var repository = CreateRepository(out _, out var machineId);

        async Task<string> Start()
        {
            try
            {
                await repository.StartBenchRunAsync(machineId, "STRESS", "test", 600);
                return "started";
            }
            catch (ConflictException)
            {
                return "conflict";
            }
        }

        var outcomes = await Task.WhenAll(Start(), Start());
        Assert.Equal(1, outcomes.Count(result => result == "started"));
        Assert.Equal(1, outcomes.Count(result => result == "conflict"));
    }

    [Fact]
    public async Task MarkOnline_RestoresNotAnsweringMachine()
    {
        var repository = CreateRepository(out var db, out var machineId);
        await using (var connection = db.Open())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE machines SET online_status = 'NOT_ANSWERING', missed_polls = 3,
                    is_watch = 1, last_seen_at = '2020-01-01 00:00:00'
                WHERE id = $id
                """;
            command.Parameters.AddWithValue("$id", machineId);
            await command.ExecuteNonQueryAsync();
        }

        Assert.Contains(machineId, await repository.GetOfflineWatchIdsAsync(90));

        await repository.MarkOnlineAsync(machineId, DateTime.UtcNow);
        var card = (await repository.GetCardAsync(machineId))!;
        Assert.Equal("ONLINE", card.OnlineStatus);
        Assert.Equal(0, card.MissedPolls);
        Assert.DoesNotContain(machineId, await repository.GetOfflineWatchIdsAsync(90));
    }

    [Fact]
    public async Task Initialize_HealsDuplicateRunningRunsBeforeCreatingUniqueIndex()
    {
        var repository = CreateRepository(out var db, out var machineId);
        await using (var connection = db.Open())
        {
            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP INDEX IF EXISTS idx_bench_one_running_per_machine;";
            drop.ExecuteNonQuery();

            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO benchmark_runs (machine_id, agent_runtime, started_at, status)
                VALUES ($id, 'test', CURRENT_TIMESTAMP, 'RUNNING'),
                       ($id, 'test', CURRENT_TIMESTAMP, 'RUNNING');
                """;
            insert.Parameters.AddWithValue("$id", machineId);
            await insert.ExecuteNonQueryAsync();
        }

        db.Initialize();

        await using var verify = db.Open();
        await using var count = verify.CreateCommand();
        count.CommandText = """
            SELECT status, COUNT(*) FROM benchmark_runs
            WHERE machine_id = $id GROUP BY status
            """;
        count.Parameters.AddWithValue("$id", machineId);
        var statuses = new Dictionary<string, long>();
        await using var reader = await count.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            statuses[reader.GetString(0)] = Convert.ToInt64(reader.GetValue(1));
        }

        Assert.Equal(1, statuses.GetValueOrDefault("RUNNING"));
        Assert.Equal(1, statuses.GetValueOrDefault("ABORTED"));
    }

    private static MachineRepository CreateRepository(out BenchDbContext db, out string machineId)
    {
        var root = Path.Combine(Path.GetTempPath(), "fleet-bench-repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Data"));
        File.WriteAllText(Path.Combine(root, "Data", "cpu_tdp_catalog.json"),
            """{"Intel(R) Core(TM) i7-4770 CPU @ 3.40GHz":84.0}""");

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEET_BENCH_DB_PATH"] = Path.Combine(root, "bench.db"),
            })
            .Build();

        db = new BenchDbContext(configuration);
        db.Initialize();

        var thermal = new ThermalMathService(new TestEnvironment(root));
        var repository = new MachineRepository(db, new HardwareIdentityService(), thermal, new AmbientSensorService());
        machineId = repository.IngestTelemetryAsync(new TelemetryPayload
        {
            SerialNumber = "SGH349PJGF",
            Hostname = "bench-01",
            Smbios = new TelemetrySmbios
            {
                Manufacturer = "Hewlett-Packard",
                Model = "HP ProDesk 600 G1 SFF",
                CpuModel = "Intel(R) Core(TM) i7-4770 CPU @ 3.40GHz",
                RamTotalGb = 12,
            },
            BenchMetrics = new TelemetryMetrics
            {
                PeakTempC = 89,
                SteadyTempC = 84.3,
                TjMaxC = 100,
                AmbientC = 26.6,
                AmbientSource = "manual_override",
                SustainedPowerW = 84,
                CoolerCapacityW = 85,
                PowerTelemetryAvailable = true,
            },
        }).GetAwaiter().GetResult().MachineId;
        return repository;
    }
}
