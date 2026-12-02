using System.Net;
using System.Reflection;
using System.Text;
using FleetBench.Api;
using FleetBench.Data;
using FleetBench.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FleetBench.Tests;

public sealed class AgentTokenValidatorTests
{
    [Fact]
    public void TryGetMachineId_UsesTokenBindingInsteadOfQueryString()
    {
        var validator = CreateValidator(("FLEET_BENCH_AGENT_TOKENS", " m1 = token-a ; m2=token-b "));

        Assert.True(validator.TryGetMachineId(CreateContext("token-b", "m1"), out var machineId));
        Assert.Equal("m2", machineId);
        Assert.False(validator.TryGetMachineId(CreateContext("unknown", "m1"), out _));
    }

    [Fact]
    public void TryGetMachineId_SingleTokenRequiresConfiguredMachineId()
    {
        var validator = CreateValidator(
            ("FLEET_BENCH_AGENT_TOKEN", "token-a"),
            ("FLEET_BENCH_AGENT_MACHINE_ID", "m1"));

        Assert.True(validator.IsValid(CreateContext("token-a")));
        Assert.True(validator.TryGetMachineId(CreateContext("token-a"), out var machineId));
        Assert.Equal("m1", machineId);
        Assert.False(validator.IsValid(CreateContext("bad")));
        Assert.Throws<InvalidOperationException>(() => CreateValidator(("FLEET_BENCH_AGENT_TOKEN", "token-a")));
    }

    [Theory]
    [InlineData("m1=token-a;")]
    [InlineData("m1=token-a;;m2=token-b")]
    [InlineData("m1=token-a;broken")]
    [InlineData("=token-a")]
    [InlineData("m1=")]
    public void MalformedTokenMapIsRejected(string value)
    {
        Assert.Throws<InvalidOperationException>(() => CreateValidator(("FLEET_BENCH_AGENT_TOKENS", value)));
    }

    private static AgentTokenValidator CreateValidator(params (string Key, string Value)[] settings)
    {
        var values = settings.ToDictionary(setting => setting.Key, setting => (string?)setting.Value);
        return new AgentTokenValidator(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    private static HttpContext CreateContext(string token, string? suppliedMachineId = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {token}";
        if (suppliedMachineId is not null)
        {
            context.Request.QueryString = new QueryString($"?machine_id={suppliedMachineId}");
        }

        return context;
    }
}

public sealed class LoginRateLimitFilterTests
{
    [Fact]
    public async Task InvokeAsync_LimitsAttemptsAndClearRestoresAccess()
    {
        var limiter = new LoginRateLimiter();
        var bytes = Guid.NewGuid().ToByteArray();
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = new IPAddress([10, bytes[0], bytes[1], bytes[2]]);
        var invocation = new DefaultEndpointFilterInvocationContext(context);
        EndpointFilterDelegate next = _ => new ValueTask<object?>(Results.Ok());
        var filter = new LoginRateLimitFilter(limiter);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.Equal(StatusCodes.Status200OK, StatusOf(await filter.InvokeAsync(invocation, next)));
        }

        var blocked = await new LoginRateLimitFilter(limiter).InvokeAsync(invocation, next);
        Assert.Equal(StatusCodes.Status429TooManyRequests, StatusOf(blocked));

        limiter.Clear(LoginRateLimiter.KeyFor(context));
        Assert.Equal(StatusCodes.Status200OK, StatusOf(await filter.InvokeAsync(invocation, next)));
    }

    private static int StatusOf(object? result)
        => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode
            ?? throw new InvalidOperationException("Result has no status code.");
}

public sealed class AgentSocketHubTests
{
    [Fact]
    public async Task HandleAgentFrame_MalformedJsonDoesNotThrow()
    {
        await InvokeFrameAsync("{not json");
    }

    [Theory]
    [InlineData("{\"type\":\"BENCH_FAILED\",\"runId\":42,\"reason\":\"agent_busy\"}")]
    [InlineData("{\"type\":\"SHELL_ERROR\",\"sessionId\":\"abc-123\",\"reason\":\"agent_busy\"}")]
    [InlineData("{\"type\":\"UNKNOWN\"}")]
    public async Task HandleAgentFrame_RejectionAndUnknownFramesDoNotThrow(string json)
    {
        await InvokeFrameAsync(json);
    }

    private static async Task InvokeFrameAsync(string json)
    {
        var hub = CreateHub();
        var method = typeof(AgentSocketHub).GetMethod("HandleAgentFrameAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(hub, [null!, "machine-1", Encoding.UTF8.GetBytes(json)])!;

        await task;
    }

    private static AgentSocketHub CreateHub()
    {
        var root = Path.Combine(Path.GetTempPath(), "fleet-bench-hub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Data"));
        File.WriteAllText(Path.Combine(root, "Data", "cpu_tdp_catalog.json"), "{}");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEET_BENCH_DB_PATH"] = Path.Combine(root, "bench.db"),
            })
            .Build();
        var db = new BenchDbContext(configuration);
        db.Initialize();
        var repository = new MachineRepository(
            db,
            new HardwareIdentityService(),
            new ThermalMathService(new TestEnvironment(root)),
            new AmbientSensorService());

        return new AgentSocketHub(NullLogger<AgentSocketHub>.Instance, repository, new UiEventHub());
    }
}
