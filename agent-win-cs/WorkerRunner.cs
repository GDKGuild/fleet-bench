using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;

namespace FleetBench.Agent;

public static class WorkerRunner
{
    public static async Task<string> RunStressAsync(
        string workerPath,
        StartBenchFrame command,
        CancellationToken cancellationToken)
    {
        using var process = CreateProcess(workerPath,
            "stress",
            "--duration-sec",
            command.DurationSec.ToString(CultureInfo.InvariantCulture),
            "--steady-window-sec",
            command.SteadyWindowSec.ToString(CultureInfo.InvariantCulture),
            "--isa",
            "auto");
        try
        {
            process.Start();
        }
        catch (Win32Exception startError)
        {
            throw new FleetBenchAgentException($"cannot start bench worker {workerPath}: {startError.Message}", startError);
        }

        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            TryKill(process, "worker");
            await process.WaitForExitAsync();
            throw;
        }

        var output = await standardOutput;
        var error = await standardError;
        if (process.ExitCode != 0)
        {
            throw new FleetBenchAgentException(
                $"bench worker exited with code {process.ExitCode}: {error.Trim()} {output.Trim()}".Trim());
        }

        return ParseWorkloadIsa(output);
    }

    public static string ParseWorkloadIsa(string workerOutput)
    {
        var line = workerOutput
            .Split('\n')
            .Select(item => item.Trim())
            .FirstOrDefault(item => item.StartsWith("isa=", StringComparison.Ordinal));
        if (line is null)
        {
            throw new FleetBenchAgentException($"bench worker did not report its ISA: {workerOutput.Trim()}");
        }

        var isa = line["isa=".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (isa is not ("AVX2_FMA" or "AVX" or "SSE2"))
        {
            throw new FleetBenchAgentException($"bench worker reported an invalid ISA: {isa ?? "<empty>"}");
        }

        return isa;
    }

    internal static Process CreateProcess(string workerPath, params string[] arguments)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = workerPath,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        return process;
    }

    internal static void TryKill(Process process, string context)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine($"warning: {context} had already exited when stop was requested: {error.Message}");
        }
        catch (Win32Exception error)
        {
            Console.Error.WriteLine($"warning: cannot stop {context}: {error.Message}");
        }
        catch (NotSupportedException error)
        {
            Console.Error.WriteLine($"warning: cannot stop {context} on this platform: {error.Message}");
        }
    }
}

public sealed class ShellSession
{
    private readonly Process _process;
    private readonly string _sessionId;
    private readonly Func<string, bool> _enqueue;
    private readonly Func<string, Task> _enqueueControl;
    private readonly Channel<byte[]> _input = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly CancellationTokenSource _stopSource = new();
    private int _stopped;
    private int _endSent;

    private ShellSession(
        Process process,
        string sessionId,
        Func<string, bool> enqueue,
        Func<string, Task> enqueueControl)
    {
        _process = process;
        _sessionId = sessionId;
        _enqueue = enqueue;
        _enqueueControl = enqueueControl;
    }

    public string SessionId => _sessionId;

    public Task Completion { get; private set; } = Task.CompletedTask;

    public static ShellSession Start(
        string workerPath,
        string sessionId,
        Func<string, bool> enqueue,
        Func<string, Task> enqueueControl,
        params string[] arguments)
    {
        var process = WorkerRunner.CreateProcess(workerPath, arguments.Length == 0 ? new[] { "shell" } : arguments);
        process.Start();
        var session = new ShellSession(process, sessionId, enqueue, enqueueControl);
        session.StartRelays();
        return session;
    }

    public void Write(byte[] bytes)
    {
        if (!_input.Writer.TryWrite(bytes))
        {
            Console.Error.WriteLine($"warning: dropping shell {_sessionId} input: queue is full or closed");
        }
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;
        }

        _stopSource.Cancel();
        _input.Writer.TryComplete();
        WorkerRunner.TryKill(_process, $"shell {_sessionId}");
    }

    public void Dispose()
    {
        _input.Writer.TryComplete();
        _process.Dispose();
        _stopSource.Dispose();
    }

    private void StartRelays()
    {
        var inputTask = WriteInputAsync();
        var outputTask = RelayStandardOutputAsync();
        var errorTask = RelayStandardErrorAsync();
        var exitTask = WaitForExitAsync();
        Completion = CompleteAsync(inputTask, outputTask, errorTask, exitTask);
    }

    private async Task WriteInputAsync()
    {
        try
        {
            await foreach (var bytes in _input.Reader.ReadAllAsync(_stopSource.Token))
            {
                try
                {
                    if (_process.HasExited)
                    {
                        return;
                    }

                    var stdin = _process.StandardInput.BaseStream;
                    await stdin.WriteAsync(bytes, _stopSource.Token);
                    await stdin.FlushAsync(_stopSource.Token);
                }
                catch (InvalidOperationException error)
                {
                    Console.Error.WriteLine($"warning: shell {_sessionId} input pipe is closed: {error.Message}");
                    return;
                }
                catch (IOException error)
                {
                    Console.Error.WriteLine($"warning: shell {_sessionId} input failed: {error.Message}");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"shell {_sessionId} input writer stopped");
        }
    }

    private async Task RelayStandardOutputAsync()
    {
        var buffer = new byte[8192];
        try
        {
            while (true)
            {
                var count = await _process.StandardOutput.BaseStream.ReadAsync(buffer, _stopSource.Token);
                if (count == 0)
                {
                    break;
                }

                var frame = FrameProtocol.EncodeShellOutput(_sessionId, buffer[..count]);
                if (!_enqueue(frame))
                {
                    Console.Error.WriteLine($"warning: shell {_sessionId} output queue overflowed");
                    await _enqueueControl(FrameProtocol.EncodeShellError(_sessionId, "output_buffer_overflow"));

                    Stop();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"shell {_sessionId} output relay stopped");
        }
        catch (ChannelClosedException error)
        {
            Console.Error.WriteLine($"warning: shell {_sessionId} output relay stopped: {error.Message}");
        }
        catch (IOException error)
        {
            Console.Error.WriteLine($"warning: shell {_sessionId} output relay failed: {error.Message}");
        }
    }

    private async Task RelayStandardErrorAsync()
    {
        try
        {
            var errors = await _process.StandardError.ReadToEndAsync(_stopSource.Token);
            if (!string.IsNullOrWhiteSpace(errors))
            {
                Console.Error.WriteLine($"warning: shell {_sessionId} reported: {errors.Trim()}");
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"shell {_sessionId} error relay stopped");
        }
        catch (IOException error)
        {
            Console.Error.WriteLine($"warning: shell {_sessionId} error relay failed: {error.Message}");
        }
    }

    private async Task WaitForExitAsync()
    {
        try
        {
            await _process.WaitForExitAsync(_stopSource.Token);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"shell {_sessionId} exit watcher stopped");
        }
        finally
        {
            _input.Writer.TryComplete();
        }
    }

    private async Task CompleteAsync(params Task[] tasks)
    {
        await Task.WhenAll(tasks);
        if (Interlocked.Exchange(ref _endSent, 1) == 0 && !_enqueue(FrameProtocol.EncodeShellEnd(_sessionId)))
        {
            Console.Error.WriteLine($"warning: shell {_sessionId} end frame was dropped because the queue is full or the session is closing");
        }
    }
}
