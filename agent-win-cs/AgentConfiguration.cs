namespace FleetBench.Agent;

public sealed record AgentConfig(string Url, string Token, string MachineId, string WorkerPath);

public static class AgentConfiguration
{
    private const string DefaultWorkerName = "bench-worker-rs.exe";

    public static AgentConfig Load()
    {
        var url = Required("FLEET_BENCH_URL");
        var token = Required("FLEET_BENCH_AGENT_TOKEN");
        var machineId = Required("FLEET_BENCH_MACHINE_ID");
        var workerPath = Environment.GetEnvironmentVariable("FLEET_BENCH_WORKER_PATH");

        if (string.IsNullOrWhiteSpace(workerPath))
        {
            var executable = Environment.ProcessPath
                ?? throw new FleetBenchAgentException("Cannot determine the agent directory for the default worker path");
            var directory = Path.GetDirectoryName(executable)
                ?? throw new FleetBenchAgentException("Cannot determine the agent directory for the default worker path");
            workerPath = Path.Combine(directory, DefaultWorkerName);
        }

        var config = new AgentConfig(url, token, machineId, workerPath);
        Validate(config);

        if (!File.Exists(workerPath))
        {
            throw new FleetBenchAgentException($"FLEET_BENCH_WORKER_PATH does not exist: {workerPath}");
        }

        return config;
    }

    public static void Validate(AgentConfig config)
    {
        HttpBaseUrl(config.Url);
        ValidateToken(config.Token);

        if (string.IsNullOrWhiteSpace(config.MachineId) || config.MachineId.Any(char.IsWhiteSpace))
        {
            throw new FleetBenchAgentException("FLEET_BENCH_MACHINE_ID must be a non-empty value without whitespace");
        }
    }

    public static string HttpBaseUrl(string url)
    {
        var trimmed = url.Trim().TrimEnd('/');
        string rest;
        if (trimmed.StartsWith("http://", StringComparison.Ordinal))
        {
            rest = trimmed["http://".Length..];
        }
        else if (trimmed.StartsWith("ws://", StringComparison.Ordinal))
        {
            rest = trimmed["ws://".Length..];
        }
        else if (trimmed.StartsWith("https://", StringComparison.Ordinal) || trimmed.StartsWith("wss://", StringComparison.Ordinal))
        {
            throw new FleetBenchAgentException("FLEET_BENCH_URL uses TLS; terminate TLS upstream and use http:// or ws://");
        }
        else
        {
            throw new FleetBenchAgentException("FLEET_BENCH_URL must start with http:// or ws://");
        }

        if (rest.Length == 0)
        {
            throw new FleetBenchAgentException("FLEET_BENCH_URL has no host");
        }

        return $"http://{rest}";
    }

    public static string WebSocketUrl(AgentConfig config)
    {
        Validate(config);
        var baseUrl = HttpBaseUrl(config.Url).Replace("http://", "ws://", StringComparison.Ordinal);
        return $"{baseUrl}/ws/agent?machine_id={Uri.EscapeDataString(config.MachineId)}";
    }

    public static Uri TelemetryUri(AgentConfig config)
    {
        var baseUrl = HttpBaseUrl(config.Url);
        var prefix = baseUrl["http://".Length..];
        var slash = prefix.IndexOf('/');
        var path = slash >= 0 ? prefix[slash..] : string.Empty;
        return new Uri($"http://{prefix[..(slash >= 0 ? slash : prefix.Length)]}{path}/api/v1/telemetry");
    }

    private static string Required(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new FleetBenchAgentException($"missing required environment variable {name}");
        }

        return value.Trim();
    }

    private static void ValidateToken(string token)
    {
        if (token.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)))
        {
            throw new FleetBenchAgentException("FLEET_BENCH_AGENT_TOKEN contains whitespace or control characters");
        }

        try
        {
            _ = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }
        catch (FormatException error)
        {
            throw new FleetBenchAgentException("FLEET_BENCH_AGENT_TOKEN is not a valid Bearer token", error);
        }
    }
}
