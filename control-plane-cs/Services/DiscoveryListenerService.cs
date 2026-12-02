using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FleetBench.Api;
using FleetBench.Data;

namespace FleetBench.Services;

public sealed record DiscoveryStatusSnapshot(
    string SocketPath,
    bool IsListening,
    bool ClientConnected,
    long EventsIngested,
    DateTimeOffset? LastEventAtUtc);

public sealed class DiscoveryStatus
{
    private readonly object _gate = new();
    private string _socketPath = string.Empty;
    private bool _isListening;
    private bool _clientConnected;
    private long _eventsIngested;
    private DateTimeOffset? _lastEventAtUtc;

    public void SetListening(string socketPath, bool isListening)
    {
        lock (_gate)
        {
            _socketPath = socketPath;
            _isListening = isListening;
            if (!isListening)
            {
                _clientConnected = false;
            }
        }
    }

    public void SetClientConnected(bool connected)
    {
        lock (_gate)
        {
            _clientConnected = connected;
        }
    }

    public void RecordEvent()
    {
        lock (_gate)
        {
            _eventsIngested++;
            _lastEventAtUtc = DateTimeOffset.UtcNow;
        }
    }

    public DiscoveryStatusSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new DiscoveryStatusSnapshot(_socketPath, _isListening, _clientConnected, _eventsIngested, _lastEventAtUtc);
        }
    }
}

public sealed class DiscoveryListenerService(
    IConfiguration configuration,
    IServiceScopeFactory scopes,
    UiEventHub events,
    DiscoveryStatus status,
    ILogger<DiscoveryListenerService> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var socketPath = Path.GetFullPath(
            configuration["FLEET_BENCH_DISCOVERY_SOCKET"] ?? "./fleet-discovery.sock");
        Directory.CreateDirectory(Path.GetDirectoryName(socketPath)!);
        DeleteSocket(socketPath);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(16);
        status.SetListening(socketPath, true);
        logger.LogInformation("Discovery listener ready at {SocketPath}", socketPath);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                using var client = await listener.AcceptAsync(stoppingToken);
                status.SetClientConnected(true);
                try
                {
                    await ReadEventsAsync(client, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Discovery connection failed.");
                }
                finally
                {
                    status.SetClientConnected(false);
                }
            }
        }
        finally
        {
            status.SetListening(socketPath, false);
            DeleteSocket(socketPath);
        }
    }

    private async Task ReadEventsAsync(Socket client, CancellationToken stoppingToken)
    {
        await using var stream = new NetworkStream(client, ownsSocket: false);
        using var reader = new StreamReader(stream);

        while (!stoppingToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(stoppingToken);
            if (line is null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            DiscoveryEvent? discovered;
            try
            {
                discovered = JsonSerializer.Deserialize<DiscoveryEvent>(line, Json);
            }
            catch (JsonException exception)
            {
                logger.LogWarning(exception, "Ignoring malformed discovery event.");
                continue;
            }

            if (discovered is null || !IPAddress.TryParse(discovered.Ip, out _))
            {
                logger.LogWarning("Ignoring discovery event with invalid IP address.");
                continue;
            }

            using var scope = scopes.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<MachineRepository>();
            var machineId = await repository.InsertDiscoveredAsync(discovered.Ip, discovered.Mac, discovered.Vendor, discovered.Model);
            status.RecordEvent();
            await events.BroadcastAsync("machine_discovered", new { machineId, ip = discovered.Ip });
        }
    }

    private static void DeleteSocket(string socketPath)
    {
        if (File.Exists(socketPath))
        {
            File.Delete(socketPath);
        }
    }

    private sealed record DiscoveryEvent(string? Ip, string? Mac, string? Vendor, string? Model);
}
