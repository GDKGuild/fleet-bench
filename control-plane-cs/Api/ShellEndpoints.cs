using System.Net.WebSockets;
using FleetBench.Data;

namespace FleetBench.Api;

public static class ShellEndpoints
{
    private const int MaxInputBytes = 64 * 1024;

    public static IEndpointRouteBuilder MapShellEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/ws/machines/{id}/shell", HandleAsync).RequireAuthorization();
        return app;
    }

    private static async Task HandleAsync(
        HttpContext context,
        string id,
        AgentSocketHub hub,
        MachineRepository repository,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("FleetBench.Shell");
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (await repository.GetCardAsync(id) is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { error = "Machine not found." });
            return;
        }

        var socket = await context.WebSockets.AcceptWebSocketAsync();
        var sessionId = Guid.NewGuid().ToString("N");
        var error = await hub.TryStartShellAsync(id, sessionId, socket);
        if (error is not null)
        {
            await SendErrorAndCloseAsync(hub, socket, error, logger);
            return;
        }

        var buffer = new byte[MaxInputBytes];
        using var input = new MemoryStream();
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);
                }
                catch (WebSocketException exception)
                {
                    logger.LogDebug(exception, "Operator shell {SessionId} disconnected.", sessionId);
                    break;
                }
                catch (OperationCanceledException exception)
                {
                    logger.LogDebug(exception, "Operator shell {SessionId} receive loop canceled.", sessionId);
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await CloseAsync(hub, socket, sessionId, logger);
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    await SendErrorAndCloseAsync(hub, socket, "Text frames are not supported.", logger);
                    break;
                }

                if (input.Length + result.Count > MaxInputBytes)
                {
                    await SendErrorAndCloseAsync(hub, socket, "Terminal input frame is too large.", logger);
                    break;
                }

                input.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                var accepted = await hub.SendInputAsync(sessionId, input.ToArray());
                input.SetLength(0);
                if (!accepted)
                {
                    await SendErrorAndCloseAsync(hub, socket, "The shell session ended.", logger);
                    break;
                }
            }
        }
        finally
        {
            await hub.EndShellAsync(sessionId);
        }
    }

    private static async Task SendErrorAndCloseAsync(AgentSocketHub hub, WebSocket socket, string message, ILogger logger)
    {
        try
        {
            await hub.SendOperatorErrorAndCloseAsync(socket, message);
        }
        catch (WebSocketException exception)
        {
            logger.LogWarning(exception, "Unable to report shell error: {Message}", message);
        }
        catch (OperationCanceledException exception)
        {
            logger.LogWarning(exception, "Shell error report was canceled: {Message}", message);
        }
        catch (InvalidOperationException exception)
        {
            logger.LogDebug(exception, "Shell error report overlapped another send: {Message}", message);
        }
    }

    private static async Task CloseAsync(AgentSocketHub hub, WebSocket socket, string sessionId, ILogger logger)
    {
        try
        {
            await hub.CloseOperatorAsync(socket, sessionId, "closing");
        }
        catch (WebSocketException exception)
        {
            logger.LogDebug(exception, "Operator shell {SessionId} close frame failed.", sessionId);
        }
        catch (OperationCanceledException exception)
        {
            logger.LogDebug(exception, "Operator shell {SessionId} close frame was canceled.", sessionId);
        }
        catch (InvalidOperationException exception)
        {
            logger.LogDebug(exception, "Operator shell {SessionId} close frame overlapped another send.", sessionId);
        }
    }
}
