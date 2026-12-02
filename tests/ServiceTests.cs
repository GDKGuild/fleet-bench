using FleetBench.Data;
using FleetBench.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace FleetBench.Tests;

public sealed class ThermalMathServiceTests
{
    private static ThermalMathService CreateService()
    {
        var root = Path.Combine(Path.GetTempPath(), "fleet-bench-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Data"));
        File.WriteAllText(Path.Combine(root, "Data", "cpu_tdp_catalog.json"),
            """{"Intel(R) Core(TM) i7-4770 CPU @ 3.40GHz":84.0}""");
        return new ThermalMathService(new TestEnvironment(root));
    }

    [Fact]
    public void Resistance_UsesSteadyStateDeltaAndPower()
    {
        var service = CreateService();
        var resistance = service.Resistance(84.3, 26.6, 84.0);
        Assert.NotNull(resistance);
        Assert.InRange(resistance.Value, 0.68, 0.69);
    }

    [Theory]
    [InlineData(null, 26.6, 84.0)]
    [InlineData(84.3, 26.6, 0d)]
    [InlineData(84.3, 26.6, -5d)]
    [InlineData(20.0, 26.6, 84.0)]
    public void Resistance_RejectsInvalidInputs(double? steady, double? ambient, double? power)
    {
        Assert.Null(CreateService().Resistance(steady, ambient, power));
    }

    [Fact]
    public void Capacity_UsesTjMaxCeilingAndResistance()
    {
        var capacity = CreateService().Capacity(100.0, 15.0, 26.6, 0.687);
        Assert.NotNull(capacity);
        Assert.InRange(capacity.Value, 84.0, 86.0);
    }

    [Fact]
    public void Capacity_RejectsZeroResistance()
    {
        Assert.Null(CreateService().Capacity(100.0, 15.0, 26.6, 0));
    }

    [Fact]
    public void LookupTdp_MatchesCatalogEntry()
    {
        Assert.Equal(84.0, CreateService().LookupTdp("Intel(R) Core(TM) i7-4770 CPU @ 3.40GHz"));
        Assert.Null(CreateService().LookupTdp("Unknown CPU"));
    }

    [Fact]
    public void Evaluate_RequiresBothGates()
    {
        var policy = new Policy(1, "default", 10, 15, 1.0, true, 90, 600, 120, true, true);
        var service = CreateService();

        var passed = service.Evaluate(policy, 89, 100, 85, 84, true);
        Assert.True(passed.Passed);

        var hot = service.Evaluate(policy, 99, 100, 85, 84, true);
        Assert.False(hot.Passed);
        Assert.False(hot.Gate1Passed);

        var weakCooler = service.Evaluate(policy, 59, 105, 50, 55, true);
        Assert.False(weakCooler.Passed);
        Assert.False(weakCooler.Gate2Passed);

        var noPowerAllowed = service.Evaluate(policy with { AllowSellableWithoutRapl = true }, 59, 105, null, null, false);
        Assert.True(noPowerAllowed.Passed);

        var noPowerDenied = service.Evaluate(policy with { AllowSellableWithoutRapl = false }, 59, 105, null, null, false);
        Assert.False(noPowerDenied.Passed);
    }
}

public sealed class HardwareIdentityServiceTests
{
    [Theory]
    [InlineData("To Be Filled By O.E.M.")]
    [InlineData("Default string")]
    [InlineData("00000000")]
    [InlineData("")]
    public void Sanitize_RejectsOemPlaceholders(string value)
    {
        Assert.Null(new HardwareIdentityService().Sanitize(value));
    }

    [Fact]
    public void ResolveDisplayId_PrefersSystemSerialThenBoardThenMac()
    {
        var service = new HardwareIdentityService();
        Assert.Equal("SGH349PJGF", service.ResolveDisplayId("SGH349PJGF", "PDNGE0A2V51092", "a0:d3:c1:14:8e:22", "id"));
        Assert.Equal("MB-PDNGE0A2V51092", service.ResolveDisplayId(null, "PDNGE0A2V51092", "a0:d3:c1:14:8e:22", "id"));
        Assert.Equal("MAC-A0D3C1148E22", service.ResolveDisplayId(null, null, "a0:d3:c1:14:8e:22", "id"));
        Assert.Equal("UNKNOWN-01234567", service.ResolveDisplayId(null, null, null, "01234567-xxxx"));
    }

    [Fact]
    public void ComputeFingerprint_IsEmptyWhenIdentityIsMissing()
    {
        var service = new HardwareIdentityService();
        Assert.Null(service.ComputeFingerprint(null, null));
        Assert.Equal(service.ComputeFingerprint("a0:d3:c1:14:8e:22", null),
            service.ComputeFingerprint("A0-D3-C1-14-8E-22", null));
    }
}

public sealed class OperatorAuthTests
{
    [Fact]
    public void Verify_RejectsMissingCredentials()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEET_BENCH_OPERATOR_USER"] = "datrep",
                ["FLEET_BENCH_OPERATOR_PASSWORD_HASH"] = BCrypt.Net.BCrypt.HashPassword("datrape"),
            })
            .Build();
        var auth = new OperatorAuth(configuration);

        Assert.False(auth.Verify(null, "datrape"));
        Assert.False(auth.Verify("datrep", null));
        Assert.True(auth.Verify("datrep", "datrape"));
    }
}

public sealed class AmbientSensorServiceTests
{
    private static SqliteConnection CreateSettingsConnection()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE shop_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL, updated_at TEXT)";
        command.ExecuteNonQuery();
        return connection;
    }

    private static AmbientSensorService CreateService(string? devicePath)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEET_BENCH_AMBIENT_DEVICE"] = devicePath,
            })
            .Build();
        return new AmbientSensorService(configuration);
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "fleet-bench-ambient-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    [Fact]
    public void FreshProbe_WinsOverOverride()
    {
        var root = CreateRoot();
        var devicePath = Path.Combine(root, "ambient.txt");
        try
        {
            using var connection = CreateSettingsConnection();
            var service = CreateService(devicePath);
            service.SetOverride(connection, 22.0);

            File.WriteAllText(devicePath, "TEMP=26.5C");
            Assert.Equal(new AmbientReading(26.5, "usb_sensor"), service.Get(connection));

            File.WriteAllText(devicePath, "t=26500");
            Assert.Equal(new AmbientReading(26.5, "usb_sensor"), service.Get(connection));

            File.WriteAllText(devicePath, "26.5");
            Assert.Equal(new AmbientReading(26.5, "usb_sensor"), service.Get(connection));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void StaleOrInvalidProbe_FallsBackToOverride()
    {
        var root = CreateRoot();
        var devicePath = Path.Combine(root, "ambient.txt");
        try
        {
            File.WriteAllText(devicePath, "TEMP=not-a-number");
            using var connection = CreateSettingsConnection();
            var service = CreateService(devicePath);
            service.SetOverride(connection, 22.0);
            var now = DateTimeOffset.UtcNow;

            Assert.Equal(new AmbientReading(22.0, "manual_override"),
                service.Resolve(connection, File.ReadAllText(devicePath), now));
            Assert.Equal(new AmbientReading(26.5, "usb_sensor"),
                service.Resolve(connection, "TEMP=26.5C", now));
            Assert.Equal(new AmbientReading(22.0, "manual_override"),
                service.Resolve(connection, null, now.AddSeconds(61)));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void MissingOverride_FallsBackToDefault()
    {
        var root = CreateRoot();
        try
        {
            using var connection = CreateSettingsConnection();
            var service = CreateService(Path.Combine(root, "absent.txt"));

            Assert.Equal(new AmbientReading(24.0, "default_fallback"), service.Get(connection));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ClearingOverride_FallsBackToDefault()
    {
        using var connection = CreateSettingsConnection();
        var service = CreateService(null);

        service.SetOverride(connection, 22.0);
        Assert.Equal(new AmbientReading(22.0, "manual_override"), service.Get(connection));

        service.SetOverride(connection, null);
        Assert.Equal(new AmbientReading(24.0, "default_fallback"), service.Get(connection));
    }
}

internal sealed class TestEnvironment(string contentRootPath) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "FleetBench.Tests";
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = contentRootPath;
    public string WebRootPath { get; set; } = contentRootPath;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}
