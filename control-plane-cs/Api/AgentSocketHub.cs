using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using FleetBench.Data;
using Microsoft.Extensions.Logging;

namespace FleetBench.Api;

public sealed class AgentSocketHub
{
    private const int MaxFrameBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, SocketConnection> _sessions = new();
    private readonly ConcurrentDictionary<string, ShellSession> _shells = new();
    private readonly ConcurrentDictionary<string, string> _shellsByMachine = new();
    private readonly object _sessionGate = new();
    private readonly ILogger<AgentSocketHub> _logger;
    private readonly MachineRepository _repository;
    private readonly UiEventHub _events;

    public AgentSocketHub(ILogger<AgentSocketHub> logger, MachineRepository repository, UiEventHub events)
    {
        _logger = logger;
        _repository = repository;
        _events = events;
    }

    public bool HasActiveSession(string machineId) => _sessions.ContainsKey(machineId);

    public int ActiveSessionCount => _sessions.Count;

    public bool TryGetActiveSessionLastFrameAt(string machineId, TimeSpan maxAge, out DateTime lastFrameAt)
    {
        if (_sessions.TryGetValue(machineId, out var connection)
            && connection.Socket.State == WebSocketState.Open
            && DateTime.UtcNow - connection.LastFrameAtUtc <= maxAge)
        {
            lastFrameAt = connection.LastFrameAtUtc;
            return true;
        }

        lastFrameAt = default;
        return false;
    }

    public async Task HandleAsync(HttpContext context, string machineId)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var socket = await context.WebSockets.AcceptWebSocketAsync();
        var connection = new SocketConnection(socket);
        var duplicate = false;
        lock (_sessionGate)
        {
            if (_sessions.TryGetValue(machineId, out var existing) && existing.Socket.State == WebSocketState.Open)
            {
                duplicate = true;
            }
            else
            {
                _sessions[machineId] = connection;
            }
        }

        if (duplicate)
        {
            await CloseAsync(connection, WebSocketCloseStatus.PolicyViolation, "Another agent session is already active.");
            return;
        }

        if (await _repository.MachineExistsAsync(machineId))
        {
            await _repository.MarkOnlineAsync(machineId, DateTime.UtcNow);
            await _events.BroadcastAsync("machine_online", new { machineId });
        }

        try
        {
            await ReceiveAgentAsync(connection, machineId, context.RequestAborted);
        }
        finally
        {
            _sessions.TryRemove(new KeyValuePair<string, SocketConnection>(machineId, connection));
            await FailMachineShellsAsync(machineId, connection, "The agent disconnected.");
        }
    }

    public async Task<string?> TryStartShellAsync(string machineId, string sessionId, WebSocket operatorSocket)
    {
        if (!_sessions.TryGetValue(machineId, out var agent) || agent.Socket.State != WebSocketState.Open)
        {
            return "No active agent session for this machine.";
        }

        if (!_shellsByMachine.TryAdd(machineId, sessionId))
        {
            return "This machine already has an active shell session.";
        }

        var shell = new ShellSession(sessionId, machineId, agent, new SocketConnection(operatorSocket));
        _shells[sessionId] = shell;

        if (!await TrySendAsync(agent, new { type = "START_SHELL", sessionId, machineId }))
        {
            RemoveShell(sessionId);
            return "The agent disconnected before the shell started.";
        }

        return null;
    }

    public Task<bool> SendInputAsync(string sessionId, byte[] data)
    {
        if (!_shells.TryGetValue(sessionId, out var shell))
        {
            return Task.FromResult(false);
        }

        return TrySendAsync(shell.Agent, new { type = "SHELL_INPUT", sessionId, data = Convert.ToBase64String(data) });
    }

    public async Task SendOutputAsync(string sessionId, byte[] data)
    {
        if (!_shells.TryGetValue(sessionId, out var shell))
        {
            return;
        }

        try
        {
            await SendAsync(shell.Operator, new ArraySegment<byte>(data), WebSocketMessageType.Binary);
        }
        catch (WebSocketException exception)
        {
            _logger.LogWarning(exception, "Operator shell {SessionId} output failed.", sessionId);
            await FailShellAsync(shell, "The operator shell connection failed.");
        }
        catch (OperationCanceledException exception)
        {
            _logger.LogWarning(exception, "Operator shell {SessionId} output was canceled.", sessionId);
            await FailShellAsync(shell, "The operator shell connection failed.");
        }
        catch (InvalidOperationException exception)
        {
            _logger.LogWarning(exception, "Operator shell {SessionId} output overlapped another send.", sessionId);
            await FailShellAsync(shell, "The operator shell connection failed.");
        }
    }

    public async Task EndShellAsync(string sessionId)
    {
        if (!_shells.TryGetValue(sessionId, out var shell))
        {
            return;
        }

        RemoveShell(sessionId);
        await TrySendAsync(shell.Agent, new { type = "SHELL_CLOSE", sessionId });
    }

    public async Task<bool> TrySendAsync(string machineId, object command)
    {
        if (!_sessions.TryGetValue(machineId, out var agent))
        {
            return false;
        }

        return await TrySendAsync(agent, command);
    }

    public async Task SendOperatorErrorAndCloseAsync(WebSocket operatorSocket, string message)
    {
        var connection = new SocketConnection(operatorSocket);
        await SendAsync(connection, new ArraySegment<byte>(ShellProtocol.ErrorFrame(message)), WebSocketMessageType.Text);
        await CloseAsync(connection, WebSocketCloseStatus.PolicyViolation, message);
    }

    public async Task FailShellAsync(string sessionId, string message)
    {
        if (_shells.TryGetValue(sessionId, out var shell))
        {
            await FailShellAsync(shell, message);
        }
    }

    public async Task CloseOperatorAsync(WebSocket operatorSocket, string sessionId, string reason)
    {
        var connection = _shells.TryGetValue(sessionId, out var shell)
            ? shell.Operator
            : new SocketConnection(operatorSocket);
        await CloseAsync(connection, WebSocketCloseStatus.NormalClosure, reason);
    }

    private async Task ReceiveAgentAsync(SocketConnection connection, string machineId, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxFrameBytes];
        using var frame = new MemoryStream();
        while (connection.Socket.State == WebSocketState.Open)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await connection.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            }
            catch (WebSocketException exception)
            {
                _logger.LogDebug(exception, "Agent {MachineId} disconnected.", machineId);
                break;
            }
            catch (OperationCanceledException exception)
            {
                _logger.LogDebug(exception, "Agent {MachineId} receive loop canceled.", machineId);
                break;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                try
                {
                    await CloseAsync(connection, WebSocketCloseStatus.NormalClosure, "closing");
                }
                catch (WebSocketException exception)
                {
                    _logger.LogDebug(exception, "Agent {MachineId} close frame failed.", machineId);
                }
                catch (OperationCanceledException exception)
                {
                    _logger.LogDebug(exception, "Agent {MachineId} close frame was canceled.", machineId);
                }
                catch (InvalidOperationException exception)
                {
                    _logger.LogDebug(exception, "Agent {MachineId} close frame overlapped another send.", machineId);
                }
                break;
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                if (result.EndOfMessage)
                {
                    frame.SetLength(0);
                }
                continue;
            }

            if (frame.Length + result.Count > MaxFrameBytes)
            {
                frame.SetLength(0);
                await FailMachineShellsAsync(machineId, connection, "The agent sent an oversized shell frame.");
                break;
            }

            frame.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage)
            {
                continue;
            }

            connection.LastFrameAtUtc = DateTime.UtcNow;
            await HandleAgentFrameAsync(connection, machineId, frame.ToArray());
            frame.SetLength(0);
        }
    }

    private async Task HandleAgentFrameAsync(SocketConnection connection, string machineId, byte[] utf8)
    {
        using var document = TryParseObject(utf8);
        if (document is not null
            && document.RootElement.TryGetProperty("type", out var typeElement)
            && typeElement.ValueKind == JsonValueKind.String)
        {
            switch (typeElement.GetString())
            {
                case "BENCH_FAILED":
                    await HandleBenchFailedAsync(document.RootElement, machineId);
                    return;
                case "SHELL_ERROR":
                    await HandleShellErrorAsync(document.RootElement);
                    return;
            }
        }

        ShellAgentFrame? frame;
        try
        {
            frame = ShellProtocol.ParseAgentFrame(utf8);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            await FailMachineShellsAsync(machineId, connection, $"Agent sent an invalid shell frame: {exception.Message}");
            return;
        }

        if (frame is null
            || !_shells.TryGetValue(frame.SessionId, out var shell)
            || !ReferenceEquals(shell.Agent, connection))
        {
            return;
        }

        switch (frame.Type)
        {
            case "SHELL_READY":
                await SendNoticeAsync(shell, "Shell ready.");
                break;
            case "SHELL_OUTPUT":
                await SendOutputAsync(frame.SessionId, frame.Data ?? []);
                break;
            case "SHELL_END":
                await CloseShellAsync(shell, "Shell ended.");
                break;
        }
    }

    private static JsonDocument? TryParseObject(byte[] utf8)
    {
        try
        {
            var document = JsonDocument.Parse(utf8);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private async Task HandleBenchFailedAsync(JsonElement root, string machineId)
    {
        if (!root.TryGetProperty("runId", out var runIdElement) || !runIdElement.TryGetInt64(out var runId))
        {
            _logger.LogDebug("BENCH_FAILED from {MachineId} has no valid runId.", machineId);
            return;
        }

        var reason = ReadString(root, "reason") ?? "agent_busy";
        await _repository.AbortBenchRunAsync(machineId, runId);
        await _events.BroadcastAsync("bench_failed", new { machineId, runId, reason });
    }

    private async Task HandleShellErrorAsync(JsonElement root)
    {
        var sessionId = ReadString(root, "sessionId");
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            _logger.LogDebug("SHELL_ERROR frame has no valid sessionId.");
            return;
        }

        await FailShellAsync(sessionId, ReadString(root, "reason") ?? "agent_busy");
    }

    private async Task FailMachineShellsAsync(string machineId, SocketConnection agent, string message)
    {
        var sessions = _shells.Values
            .Where(shell => shell.MachineId == machineId && ReferenceEquals(shell.Agent, agent))
            .ToArray();

        foreach (var shell in sessions)
        {
            await FailShellAsync(shell, message);
        }
    }

    private async Task FailShellAsync(ShellSession shell, string message)
    {
        RemoveShell(shell.SessionId);
        try
        {
            await SendAsync(shell.Operator, new ArraySegment<byte>(ShellProtocol.ErrorFrame(message)), WebSocketMessageType.Text);
            await CloseAsync(shell.Operator, WebSocketCloseStatus.InternalServerError, message);
        }
        catch (WebSocketException exception)
        {
            _logger.LogWarning(exception, "Unable to report shell failure for session {SessionId}.", shell.SessionId);
        }
        catch (OperationCanceledException exception)
        {
            _logger.LogWarning(exception, "Shell failure notification canceled for session {SessionId}.", shell.SessionId);
        }
        catch (InvalidOperationException exception)
        {
            _logger.LogWarning(exception, "Shell failure notification overlapped another send for session {SessionId}.", shell.SessionId);
        }
    }

    private async Task CloseShellAsync(ShellSession shell, string reason)
    {
        RemoveShell(shell.SessionId);
        try
        {
            await CloseAsync(shell.Operator, WebSocketCloseStatus.NormalClosure, reason);
        }
        catch (WebSocketException exception)
        {
            _logger.LogWarning(exception, "Unable to close operator shell {SessionId}.", shell.SessionId);
        }
        catch (OperationCanceledException exception)
        {
            _logger.LogWarning(exception, "Operator shell {SessionId} close was canceled.", shell.SessionId);
        }
        catch (InvalidOperationException exception)
        {
            _logger.LogWarning(exception, "Operator shell {SessionId} close overlapped another send.", shell.SessionId);
        }
    }

    private async Task SendNoticeAsync(ShellSession shell, string message)
    {
        try
        {
            var payload = ShellProtocol.NoticeBytes(message);
            await SendAsync(shell.Operator, new ArraySegment<byte>(payload), WebSocketMessageType.Binary);
        }
        catch (WebSocketException exception)
        {
            _logger.LogWarning(exception, "Unable to notify operator shell {SessionId}.", shell.SessionId);
            await FailShellAsync(shell, "The operator shell connection failed.");
        }
        catch (OperationCanceledException exception)
        {
            _logger.LogWarning(exception, "Operator shell {SessionId} notification was canceled.", shell.SessionId);
            await FailShellAsync(shell, "The operator shell connection failed.");
        }
        catch (InvalidOperationException exception)
        {
            _logger.LogWarning(exception, "Operator shell {SessionId} notification overlapped another send.", shell.SessionId);
            await FailShellAsync(shell, "The operator shell connection failed.");
        }
    }

    private void RemoveShell(string sessionId)
    {
        if (_shells.TryRemove(sessionId, out var shell))
        {
            _shellsByMachine.TryRemove(new KeyValuePair<string, string>(shell.MachineId, sessionId));
        }
    }

    private async Task<bool> TrySendAsync(SocketConnection connection, object command)
    {
        if (connection.Socket.State != WebSocketState.Open)
        {
            return false;
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(command, Json);
        try
        {
            await SendAsync(connection, new ArraySegment<byte>(payload), WebSocketMessageType.Text);
            return true;
        }
        catch (WebSocketException exception)
        {
            _logger.LogDebug(exception, "WebSocket command could not be delivered.");
            return false;
        }
        catch (OperationCanceledException exception)
        {
            _logger.LogDebug(exception, "WebSocket command was canceled.");
            return false;
        }
        catch (InvalidOperationException exception)
        {
            _logger.LogDebug(exception, "WebSocket command overlapped another send.");
            return false;
        }
    }

    private static async Task SendAsync(SocketConnection connection, ArraySegment<byte> payload, WebSocketMessageType messageType)
    {
        await connection.SendGate.WaitAsync();
        try
        {
            await connection.Socket.SendAsync(payload, messageType, true, CancellationToken.None);
        }
        finally
        {
            connection.SendGate.Release();
        }
    }

    private static async Task CloseAsync(SocketConnection connection, WebSocketCloseStatus status, string reason)
    {
        if (connection.Socket.State is WebSocketState.Closed or WebSocketState.Aborted)
        {
            return;
        }

        var closeReason = reason.Length > 120 ? reason[..120] : reason;
        await connection.SendGate.WaitAsync();
        try
        {
            await connection.Socket.CloseAsync(status, closeReason, CancellationToken.None);
        }
        finally
        {
            connection.SendGate.Release();
        }
    }

    private sealed class SocketConnection(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;
        public SemaphoreSlim SendGate { get; } = new(1, 1);
        public DateTime LastFrameAtUtc { get; set; } = DateTime.UtcNow;
    }

    private sealed record ShellSession(
        string SessionId,
        string MachineId,
        SocketConnection Agent,
        SocketConnection Operator);
}
