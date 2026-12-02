using System.Text.Json;
using System.Text.Json.Serialization;

namespace FleetBench.Agent;

public sealed record StartShellFrame(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("machineId")] string MachineId);

public sealed record ShellInputFrame(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("data")] string Data);

public sealed record ShellCloseFrame(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("sessionId")] string SessionId);

public sealed record StartBenchFrame(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("runId")] long RunId,
    [property: JsonPropertyName("runType")] string RunType,
    [property: JsonPropertyName("durationSec")] int DurationSec,
    [property: JsonPropertyName("steadyWindowSec")] int SteadyWindowSec,
    [property: JsonPropertyName("ambientC")] double? AmbientC,
    [property: JsonPropertyName("ambientSource")] string? AmbientSource,
    [property: JsonPropertyName("capacityCeilingMarginC")] double? CapacityCeilingMarginC = null);

public static class FrameProtocol
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static bool TryDecodeAgentFrame(string text, out object? frame)
    {
        frame = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            switch (typeElement.GetString())
            {
                case "START_SHELL":
                    frame = Deserialize<StartShellFrame>(document);
                    break;
                case "SHELL_INPUT":
                    frame = Deserialize<ShellInputFrame>(document);
                    break;
                case "SHELL_CLOSE":
                    frame = Deserialize<ShellCloseFrame>(document);
                    break;
                case "START_BENCH":
                    frame = Deserialize<StartBenchFrame>(document);
                    break;
                default:
                    return false;
            }

            return frame is not null && IsValid(frame);
        }
    }

    public static bool TryDecodeBase64(string value, out byte[] bytes)
    {
        try
        {
            bytes = Convert.FromBase64String(value);
            return true;
        }
        catch (FormatException)
        {
            bytes = Array.Empty<byte>();
            return false;
        }
    }

    public static string Encode(object frame) => JsonSerializer.Serialize(frame, Options);

    public static string EncodeShellReady(string sessionId) => Encode(new { type = "SHELL_READY", sessionId });

    public static string EncodeShellOutput(string sessionId, byte[] bytes) =>
        Encode(new { type = "SHELL_OUTPUT", sessionId, data = Convert.ToBase64String(bytes) });

    public static string EncodeShellEnd(string sessionId) => Encode(new { type = "SHELL_END", sessionId });

    public static string EncodeBenchFailed(long runId, string reason) =>
        Encode(new { type = "BENCH_FAILED", runId, reason });

    public static string EncodeShellError(string sessionId, string reason) =>
        Encode(new { type = "SHELL_ERROR", sessionId, reason });

    private static T? Deserialize<T>(JsonDocument document)
    {
        try
        {
            return document.Deserialize<T>(Options);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static bool IsValid(object frame) => frame switch
    {
        StartShellFrame startShell => IsIdentifier(startShell.SessionId) && IsIdentifier(startShell.MachineId),
        ShellInputFrame shellInput => IsIdentifier(shellInput.SessionId) && TryDecodeBase64(shellInput.Data, out _),
        ShellCloseFrame shellClose => IsIdentifier(shellClose.SessionId),
        StartBenchFrame startBench =>
            startBench.RunId > 0 &&
            IsIdentifier(startBench.RunType) &&
            startBench.RunType is "STRESS" or "INVENTORY_ONLY" &&
            startBench.DurationSec > 0 &&
            startBench.SteadyWindowSec >= 0 &&
            startBench.SteadyWindowSec <= startBench.DurationSec &&
            (startBench.AmbientSource is null || startBench.AmbientSource is "usb_sensor" or "manual_override" or "default_fallback"),
        _ => false,
    };

    private static bool IsIdentifier(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsWhiteSpace);
}
