using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Xunit;

namespace FleetBench.Agent.Tests;

public sealed class FrameProtocolTests
{
    [Fact]
    public void TryDecodeAgentFrame_ParsesStartShell()
    {
        Assert.True(FrameProtocol.TryDecodeAgentFrame(
            "{\"type\":\"START_SHELL\",\"sessionId\":\"s1\",\"machineId\":\"m1\"}",
            out var frame));
        var startShell = Assert.IsType<StartShellFrame>(frame);
        Assert.Equal("s1", startShell.SessionId);
        Assert.Equal("m1", startShell.MachineId);
    }

    [Fact]
    public void TryDecodeAgentFrame_DecodesShellInputBytes()
    {
        var data = Convert.ToBase64String(Encoding.UTF8.GetBytes("ls -la\n"));
        Assert.True(FrameProtocol.TryDecodeAgentFrame(
            $"{{\"type\":\"SHELL_INPUT\",\"sessionId\":\"s1\",\"data\":\"{data}\"}}",
            out var frame));
        var shellInput = Assert.IsType<ShellInputFrame>(frame);
        Assert.True(FrameProtocol.TryDecodeBase64(shellInput.Data, out var bytes));
        Assert.Equal("ls -la\n", Encoding.UTF8.GetString(bytes));
    }

    [Theory]
    [InlineData("{\"type\":\"SHELL_INPUT\",\"sessionId\":\"s1\",\"data\":\"not base64!\"}")]
    [InlineData("{\"type\":\"SHELL_CLOSE\",\"sessionId\":\"\"}")]
    [InlineData("{\"type\":\"START_BENCH\",\"runId\":1,\"runType\":\"STRESS\",\"durationSec\":0}")]
    [InlineData("{\"type\":\"START_BENCH\",\"runId\":0,\"runType\":\"STRESS\",\"durationSec\":10,\"steadyWindowSec\":2}")]
    [InlineData("{\"type\":\"START_BENCH\",\"runId\":-1,\"runType\":\"STRESS\",\"durationSec\":10,\"steadyWindowSec\":2}")]
    [InlineData("not json")]
    public void TryDecodeAgentFrame_RejectsInvalidFrames(string json)
    {
        Assert.False(FrameProtocol.TryDecodeAgentFrame(json, out _));
    }

    [Fact]
    public void Encoders_UseContractFieldNames()
    {
        using var ready = JsonDocument.Parse(FrameProtocol.EncodeShellReady("s1"));
        Assert.Equal("SHELL_READY", ready.RootElement.GetProperty("type").GetString());
        Assert.Equal("s1", ready.RootElement.GetProperty("sessionId").GetString());

        using var output = JsonDocument.Parse(FrameProtocol.EncodeShellOutput("s1", "prompt>"u8.ToArray()));
        Assert.Equal("SHELL_OUTPUT", output.RootElement.GetProperty("type").GetString());
        Assert.Equal("cHJvbXB0Pg==", output.RootElement.GetProperty("data").GetString());

        using var end = JsonDocument.Parse(FrameProtocol.EncodeShellEnd("s1"));
        Assert.Equal("SHELL_END", end.RootElement.GetProperty("type").GetString());
        Assert.Equal("s1", end.RootElement.GetProperty("sessionId").GetString());
    }

    [Fact]
    public void Encoders_WriteBusyRejectionFramesExactly()
    {
        Assert.Equal(
            "{\"type\":\"BENCH_FAILED\",\"runId\":42,\"reason\":\"agent_busy\"}",
            FrameProtocol.EncodeBenchFailed(42, "agent_busy"));
        Assert.Equal(
            "{\"type\":\"SHELL_ERROR\",\"sessionId\":\"abc-123\",\"reason\":\"agent_busy\"}",
            FrameProtocol.EncodeShellError("abc-123", "agent_busy"));
        Assert.Equal(
            "{\"type\":\"SHELL_ERROR\",\"sessionId\":\"abc-123\",\"reason\":\"output_buffer_overflow\"}",
            FrameProtocol.EncodeShellError("abc-123", "output_buffer_overflow"));
    }
}

public sealed class AgentConfigurationTests
{
    private static AgentConfig Config(string url = "http://127.0.0.1:5100") =>
        new(url, "test-token", "01936a4e-8b20-7c4d-a120-9f8e1c4b2a10", "bench-worker-rs.exe");

    [Fact]
    public void HttpBaseUrl_AcceptsHttpAndWs()
    {
        Assert.Equal("http://127.0.0.1:5100", AgentConfiguration.HttpBaseUrl("ws://127.0.0.1:5100/"));
        Assert.Equal("http://host/base", AgentConfiguration.HttpBaseUrl("http://host/base/"));
    }

    [Theory]
    [InlineData("https://host")]
    [InlineData("wss://host")]
    [InlineData("ftp://host")]
    [InlineData("http://")]
    public void HttpBaseUrl_RejectsTlsAndMalformedUrls(string url)
    {
        Assert.Throws<FleetBenchAgentException>(() => AgentConfiguration.HttpBaseUrl(url));
    }

    [Fact]
    public void WebSocketUrl_UsesAgentEndpoint()
    {
        Assert.Equal(
            "ws://127.0.0.1:5100/ws/agent?machine_id=01936a4e-8b20-7c4d-a120-9f8e1c4b2a10",
            AgentConfiguration.WebSocketUrl(Config()));
    }

    [Fact]
    public void TelemetryUri_KeepsBasePathPrefix()
    {
        Assert.Equal(
            "http://host/base/api/v1/telemetry",
            AgentConfiguration.TelemetryUri(Config("http://host/base")).ToString());
    }

    [Fact]
    public void Validate_RejectsInvalidMachineIdAndToken()
    {
        Assert.Throws<FleetBenchAgentException>(() =>
            AgentConfiguration.Validate(Config() with { MachineId = "bad id" }));
        Assert.Throws<FleetBenchAgentException>(() =>
            AgentConfiguration.Validate(Config() with { Token = "bad\ntoken" }));
    }
}

public sealed class TelemetryTests
{
    private static AgentConfig Config => new(
        "http://127.0.0.1:5100",
        "test-token",
        "01936a4e-8b20-7c4d-a120-9f8e1c4b2a10",
        "bench-worker-rs.exe");

    private static HardwareIdentity Identity => new(
        "OEM",
        "Model",
        "CPU",
        32.0,
        "BIOS",
        "Board",
        "SN1",
        "BSN1",
        "UUID1",
        "00:11:22:33:44:55",
        "host",
        "10.0.0.1");

    [Fact]
    public void PayloadFieldNamesMatchTelemetrySchema()
    {
        var schemaPath = Path.Combine(AppContext.BaseDirectory, "telemetry_schema.json");
        using var schema = JsonDocument.Parse(File.ReadAllText(schemaPath));
        var payload = TelemetryMath.BuildPayload(Config, Identity, "INVENTORY_ONLY", null, null, null);
        using var document = JsonDocument.Parse(TelemetryMath.Serialize(payload));

        Assert.Equal(Keys(schema.RootElement.GetProperty("properties")), Keys(document.RootElement));
        Assert.Equal("windows", document.RootElement.GetProperty("agent_os").GetString());
        Assert.Equal("agent-win-cs", document.RootElement.GetProperty("agent_runtime").GetString());
        Assert.Equal("INVENTORY_ONLY", document.RootElement.GetProperty("run_type").GetString());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("run_id").ValueKind);
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("bench_metrics").ValueKind);
    }

    [Fact]
    public void PayloadSerializesRunId()
    {
        var payload = TelemetryMath.BuildPayload(Config, Identity, "STRESS", 42, null, null);
        using var document = JsonDocument.Parse(TelemetryMath.Serialize(payload));

        Assert.Equal(42, document.RootElement.GetProperty("run_id").GetInt64());
    }

    [Fact]
    public async Task RunStressAsync_WrapsWorkerStartFailure()
    {
        var workerPath = Path.Combine(Path.GetTempPath(), $"fleet-bench-missing-{Guid.NewGuid():N}.exe");
        var command = new StartBenchFrame("START_BENCH", 1, "STRESS", 10, 2, null, null);

        var error = await Assert.ThrowsAsync<FleetBenchAgentException>(
            () => WorkerRunner.RunStressAsync(workerPath, command, CancellationToken.None));

        Assert.Contains("cannot start bench worker", error.Message);
    }

    [Fact]
    public async Task ShellSession_RelaysInputAndEndsAfterExit()
    {
        var cmdPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        using var framesAvailable = new SemaphoreSlim(0);
        var frames = new ConcurrentQueue<string>();
        var session = ShellSession.Start(cmdPath, "s1", frame =>
        {
            frames.Enqueue(frame);
            framesAvailable.Release();
            return true;
        }, _ => Task.CompletedTask, "/K");

        try
        {
            var marker = "FLEETBENCH_ECHO_42";
            var input = Encoding.ASCII.GetBytes($"echo {marker}\r\n");
            session.Write(input);

            var sawMarker = false;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                while (frames.TryDequeue(out var frame))
                {
                    using var document = JsonDocument.Parse(frame);
                    if (document.RootElement.GetProperty("type").GetString() != "SHELL_OUTPUT")
                    {
                        continue;
                    }

                    var data = Convert.FromBase64String(document.RootElement.GetProperty("data").GetString()!);
                    if (data.AsSpan().IndexOf(input) >= 0)
                    {
                        sawMarker = true;
                    }
                }

                if (sawMarker)
                {
                    break;
                }

                await framesAvailable.WaitAsync(TimeSpan.FromMilliseconds(100));
            }

            Assert.True(sawMarker, "expected the exact shell input bytes in SHELL_OUTPUT");

            session.Write(Encoding.ASCII.GetBytes("exit\r\n"));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(frames, frame => frame.Contains("\"type\":\"SHELL_END\"", StringComparison.Ordinal));
        }
        finally
        {
            session.Stop();
            session.Dispose();
        }
    }

    [Fact]
    public void Derive_UsesTemperatureOnlyWhenPowerIsMissing()
    {
        var command = new StartBenchFrame("START_BENCH", 1, "STRESS", 10, 2, 26.0, "manual_override");
        var samples = new[]
        {
            new TelemetrySample { TSec = 0, TempC = 50.0 },
            new TelemetrySample { TSec = 8, TempC = 80.0 },
            new TelemetrySample { TSec = 9, TempC = 82.0 },
        };

        var metrics = TelemetryMath.Derive(samples, command, "AVX2_FMA", 100.0, false);

        Assert.False(metrics.PowerTelemetryAvailable);
        Assert.Null(metrics.SustainedPowerW);
        Assert.Null(metrics.ThermalResistanceKw);
        Assert.Null(metrics.CoolerCapacityW);
        Assert.Equal(81.0, metrics.SteadyTempC);
        Assert.Equal(82.0, metrics.PeakTempC);
    }

    [Fact]
    public void SanitizeSerial_DropsJunkValues()
    {
        Assert.Null(WmiInventory.SanitizeSerial("00000000"));
        Assert.Null(WmiInventory.SanitizeSerial("Default string"));
        Assert.Null(WmiInventory.SanitizeSerial("  "));
        Assert.Equal("ABC123", WmiInventory.SanitizeSerial(" ABC123 "));
    }

    private static HashSet<string> Keys(JsonElement element) =>
        element.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
}
