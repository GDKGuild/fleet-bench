using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace FleetBench.Agent;

public sealed class AgentSession
{
    private const string HeartbeatFrame = "{\"type\":\"HEARTBEAT\"}";
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(86_400);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);
    private const int MaxShellInputBytes = 64 * 1024;

    private readonly AgentConfig _config;
    private readonly HardwareIdentity _identity;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private ShellSession? _activeShell;
    private Task? _shellMonitorTask;
    private Task? _benchmarkTask;

    public AgentSession(AgentConfig config, HardwareIdentity identity, HttpClient httpClient)
    {
        _config = config;
        _identity = identity;
        _httpClient = httpClient;
    }

    public async Task RunOnceAsync()
    {
        using var sessionCts = new CancellationTokenSource();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {_config.Token}");

        var url = AgentConfiguration.WebSocketUrl(_config);
        await socket.ConnectAsync(new Uri(url), sessionCts.Token);
        Console.Error.WriteLine($"connected to {url}");

        var outbound = Channel.CreateBounded<string>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        var sendTask = SendLoopAsync(socket, outbound.Reader, sessionCts);
        var heartbeatTask = HeartbeatLoopAsync(outbound.Writer, sessionCts.Token);

        try
        {
            await PostTelemetryAsync("INVENTORY_ONLY", null, null, null, sessionCts.Token);
            await ReceiveLoopAsync(socket, outbound.Writer, sessionCts.Token);
        }
        finally
        {
            var activeShell = _activeShell;
            activeShell?.Stop();
            sessionCts.Cancel();
            outbound.Writer.TryComplete();

            await ObserveAsync(sendTask, "WebSocket send loop");
            await ObserveAsync(heartbeatTask, "heartbeat loop");
            await ObserveAsync(_shellMonitorTask, "shell monitor");
            await ObserveAsync(_benchmarkTask, "benchmark");
            if (activeShell is not null)
            {
                await ObserveAsync(activeShell.Completion, "shell session");
                activeShell.Dispose();
            }

            _activeShell = null;
            _shellMonitorTask = null;
            _benchmarkTask = null;
            await _operationGate.WaitAsync();
            _operationGate.Release();
        }
    }

    private async Task ReceiveLoopAsync(
        ClientWebSocket socket,
        ChannelWriter<string> outbound,
        CancellationToken cancellationToken)
    {
        using var textBytes = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                Console.Error.WriteLine("agent WebSocket closed by the server");
                return;
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                Console.Error.WriteLine($"warning: ignoring WebSocket frame type {result.MessageType}");
                continue;
            }

            textBytes.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage)
            {
                continue;
            }

            var text = Encoding.UTF8.GetString(textBytes.ToArray());
            textBytes.SetLength(0);
            await HandleFrameAsync(text, outbound, cancellationToken);
        }
    }

    private async Task HandleFrameAsync(
        string text,
        ChannelWriter<string> outbound,
        CancellationToken cancellationToken)
    {
        if (!FrameProtocol.TryDecodeAgentFrame(text, out var frame))
        {
            Console.Error.WriteLine("warning: ignoring invalid agent frame");
            return;
        }

        switch (frame)
        {
            case StartShellFrame startShell:
                await StartShellAsync(startShell, outbound, cancellationToken);
                break;
            case ShellInputFrame shellInput:
                if (_activeShell is null || _activeShell.SessionId != shellInput.SessionId)
                {
                    Console.Error.WriteLine($"warning: ignoring SHELL_INPUT for unknown session {shellInput.SessionId}");
                    return;
                }

                if (FrameProtocol.TryDecodeBase64(shellInput.Data, out var bytes))
                {
                    if (bytes.Length > MaxShellInputBytes)
                    {
                        Console.Error.WriteLine($"warning: ignoring SHELL_INPUT exceeding {MaxShellInputBytes} bytes for session {shellInput.SessionId}");
                        return;
                    }

                    _activeShell.Write(bytes);
                }
                break;
            case ShellCloseFrame shellClose:
                if (_activeShell is not null && _activeShell.SessionId == shellClose.SessionId)
                {
                    _activeShell.Stop();
                }
                else
                {
                    Console.Error.WriteLine($"warning: ignoring SHELL_CLOSE for unknown session {shellClose.SessionId}");
                }
                break;
            case StartBenchFrame startBench:
                await StartBenchAsync(startBench, outbound, cancellationToken);
                break;
        }
    }

    private async Task StartShellAsync(
        StartShellFrame command,
        ChannelWriter<string> outbound,
        CancellationToken cancellationToken)
    {
        if (command.MachineId != _config.MachineId)
        {
            Console.Error.WriteLine($"warning: ignoring START_SHELL for machine {command.MachineId}");
            return;
        }

        if (!await _operationGate.WaitAsync(0, cancellationToken))
        {
            Console.Error.WriteLine($"warning: ignoring START_SHELL {command.SessionId}: another operation is active");
            await outbound.WriteAsync(FrameProtocol.EncodeShellError(command.SessionId, "agent_busy"), cancellationToken);
            return;
        }

        try
        {
            var shell = ShellSession.Start(
                _config.WorkerPath,
                command.SessionId,
                frame => TryEnqueue(outbound, frame),
                frame => outbound.WriteAsync(frame, cancellationToken).AsTask());
            _activeShell = shell;
            _shellMonitorTask = MonitorShellAsync(shell);
            TryEnqueue(outbound, FrameProtocol.EncodeShellReady(command.SessionId));
        }
        catch (InvalidOperationException error)
        {
            _operationGate.Release();
            Console.Error.WriteLine($"warning: cannot start shell {command.SessionId}: {error.Message}");
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            _operationGate.Release();
            Console.Error.WriteLine($"warning: cannot start shell {command.SessionId}: {error.Message}");
        }
    }

    private async Task MonitorShellAsync(ShellSession shell)
    {
        try
        {
            await shell.Completion;
            if (ReferenceEquals(_activeShell, shell))
            {
                _activeShell = null;
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task StartBenchAsync(
        StartBenchFrame command,
        ChannelWriter<string> outbound,
        CancellationToken cancellationToken)
    {
        if (!await _operationGate.WaitAsync(0, cancellationToken))
        {
            Console.Error.WriteLine($"warning: ignoring START_BENCH {command.RunId}: another operation is active");
            await outbound.WriteAsync(FrameProtocol.EncodeBenchFailed(command.RunId, "agent_busy"), cancellationToken);
            return;
        }

        _benchmarkTask = RunBenchAsync(command, outbound, cancellationToken);
    }

    private async Task RunBenchAsync(
        StartBenchFrame command,
        ChannelWriter<string> outbound,
        CancellationToken cancellationToken)
    {
        try
        {
            if (command.RunType == "INVENTORY_ONLY")
            {
                await PostTelemetryAsync("INVENTORY_ONLY", command.RunId, null, null, cancellationToken);
                return;
            }

            if (TimeSpan.FromSeconds(command.DurationSec) > MaxDuration)
            {
                Console.Error.WriteLine($"warning: ignoring run {command.RunId}: duration exceeds {MaxDuration.TotalSeconds}s");
                TryEnqueue(outbound, FrameProtocol.EncodeBenchFailed(command.RunId, "invalid_duration"));
                return;
            }

            var duration = TimeSpan.FromSeconds(command.DurationSec);
            var workerTask = WorkerRunner.RunStressAsync(_config.WorkerPath, command, cancellationToken);
            var samples = new List<TelemetrySample>();
            using var probe = new LibreHardwareProbe();
            using var timer = new PeriodicTimer(SampleInterval);
            var stopwatch = Stopwatch.StartNew();
            double? tjMaxC = null;
            var nextSecond = 0;

            while (true)
            {
                if (nextSecond > 0)
                {
                    await timer.WaitForNextTickAsync(cancellationToken);
                }

                var snapshot = probe.Sample();
                tjMaxC ??= snapshot.TjMaxC;
                if (snapshot.TempC is double temperature)
                {
                    samples.Add(new TelemetrySample
                    {
                        TSec = (int)stopwatch.Elapsed.TotalSeconds,
                        TempC = temperature,
                        PowerW = snapshot.PowerW,
                    });
                }

                if (stopwatch.Elapsed >= duration)
                {
                    break;
                }

                nextSecond++;
            }

            var workloadIsa = await workerTask;
            var powerAvailable = samples.Any(sample => sample.PowerW.HasValue);
            var metrics = TelemetryMath.Derive(samples, command, workloadIsa, tjMaxC, powerAvailable);
            await PostTelemetryAsync("STRESS", command.RunId, metrics, samples, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine($"run {command.RunId} stopped because the agent session ended");
        }
        catch (FleetBenchAgentException error)
        {
            Console.Error.WriteLine($"warning: run {command.RunId} failed: {error.Message}");
            TryEnqueue(outbound, FrameProtocol.EncodeBenchFailed(command.RunId, "bench_failed"));
        }
        catch (HttpRequestException error)
        {
            Console.Error.WriteLine($"warning: run {command.RunId} telemetry failed: {error.Message}");
            TryEnqueue(outbound, FrameProtocol.EncodeBenchFailed(command.RunId, "telemetry_failed"));
        }
        catch (IOException error)
        {
            Console.Error.WriteLine($"warning: run {command.RunId} failed: {error.Message}");
            TryEnqueue(outbound, FrameProtocol.EncodeBenchFailed(command.RunId, "bench_failed"));
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task PostTelemetryAsync(
        string runType,
        long? runId,
        TelemetryMetrics? metrics,
        IReadOnlyList<TelemetrySample>? samples,
        CancellationToken cancellationToken)
    {
        var payload = TelemetryMath.BuildPayload(_config, _identity, runType, runId, metrics, samples);
        var body = TelemetryMath.Serialize(payload);
        var uri = AgentConfiguration.TelemetryUri(_config);
        var delay = TimeSpan.FromSeconds(1);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await _httpClient.PostAsync(uri, content, cancellationToken);
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    throw new FleetBenchAgentException(
                        $"telemetry POST failed: {(int)response.StatusCode} {response.ReasonPhrase}: {responseBody.Trim()}".Trim());
                }

                return;
            }
            catch (Exception error) when (
                error is FleetBenchAgentException or HttpRequestException ||
                (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                if (attempt == 3)
                {
                    throw;
                }

                Console.Error.WriteLine($"warning: telemetry POST attempt {attempt} failed: {error.Message}; retrying in {delay.TotalSeconds}s");
                await Task.Delay(delay, cancellationToken);
                delay = TimeSpan.FromSeconds(delay.TotalSeconds * 2);
            }
        }
    }

    private static async Task SendLoopAsync(
        ClientWebSocket socket,
        ChannelReader<string> outbound,
        CancellationTokenSource sessionCts)
    {
        var cancellationToken = sessionCts.Token;
        await foreach (var frame in outbound.ReadAllAsync(cancellationToken))
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            writeCts.CancelAfter(SendTimeout);
            var bytes = Encoding.UTF8.GetBytes(frame);
            try
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, writeCts.Token);
            }
            catch (OperationCanceledException)
                when (writeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                Console.Error.WriteLine($"warning: WebSocket send timed out after {SendTimeout.TotalSeconds}s; closing session");
                sessionCts.Cancel();
                socket.Abort();
                return;
            }
        }
    }

    private static async Task HeartbeatLoopAsync(ChannelWriter<string> outbound, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            TryEnqueue(outbound, HeartbeatFrame);
        }
    }

    private static bool TryEnqueue(ChannelWriter<string> outbound, string frame)
    {
        if (outbound.TryWrite(frame))
        {
            return true;
        }

        Console.Error.WriteLine("warning: dropping WebSocket frame because the queue is full or the session is closing");
        return false;
    }

    private static async Task ObserveAsync(Task? task, string context)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"{context} stopped");
        }
        catch (WebSocketException error)
        {
            Console.Error.WriteLine($"warning: {context} failed: {error.Message}");
        }
        catch (FleetBenchAgentException error)
        {
            Console.Error.WriteLine($"warning: {context} failed: {error.Message}");
        }
        catch (Win32Exception error)
        {
            Console.Error.WriteLine($"warning: {context} failed: {error.Message}");
        }
        catch (IOException error)
        {
            Console.Error.WriteLine($"warning: {context} failed: {error.Message}");
        }
    }
}
