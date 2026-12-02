using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace FleetBench.Api;

public sealed class UiEventHub
{
    private readonly ConcurrentDictionary<Guid, UiClient> _clients = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var socket = await context.WebSockets.AcceptWebSocketAsync();
        var clientId = Guid.NewGuid();
        _clients[clientId] = new UiClient(socket);

        try
        {
            var buffer = new byte[1024];
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
            }
        }
        catch (WebSocketException)
        {
            // Browser disconnected; cleanup below is the recovery path.
        }
        catch (OperationCanceledException)
        {
            // Host shutdown; cleanup below is the recovery path.
        }
        finally
        {
            _clients.TryRemove(clientId, out _);
        }
    }

    public Task BroadcastAsync(string type, object payload)
    {
        var message = JsonSerializer.SerializeToUtf8Bytes(new { type, payload }, Json);
        var sends = _clients.Select(async entry =>
        {
            var (clientId, client) = entry;
            if (client.Socket.State != WebSocketState.Open)
            {
                _clients.TryRemove(clientId, out _);
                return;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await client.SendGate.WaitAsync(timeout.Token);
                try
                {
                    await client.Socket.SendAsync(
                        new ArraySegment<byte>(message), WebSocketMessageType.Text, true, timeout.Token);
                }
                finally
                {
                    client.SendGate.Release();
                }
            }
            catch (WebSocketException)
            {
                _clients.TryRemove(clientId, out _);
            }
            catch (OperationCanceledException)
            {
                _clients.TryRemove(clientId, out _);
            }
            catch (InvalidOperationException)
            {
                _clients.TryRemove(clientId, out _);
            }
        });

        return Task.WhenAll(sends);
    }

    private sealed class UiClient(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;
        public SemaphoreSlim SendGate { get; } = new(1, 1);
    }
}
