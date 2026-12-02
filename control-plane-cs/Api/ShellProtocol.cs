using System.Text;
using System.Text.Json;

namespace FleetBench.Api;

public sealed record ShellAgentFrame(string Type, string SessionId, byte[]? Data);

public static class ShellProtocol
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static ShellAgentFrame? ParseAgentFrame(ReadOnlyMemory<byte> utf8)
    {
        using var document = JsonDocument.Parse(utf8);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var type = typeElement.GetString();
        if (type is not ("SHELL_READY" or "SHELL_OUTPUT" or "SHELL_END"))
        {
            return null;
        }

        if (!root.TryGetProperty("sessionId", out var sessionElement) || sessionElement.ValueKind != JsonValueKind.String)
        {
            throw new FormatException($"{type} requires a sessionId string.");
        }

        var sessionId = sessionElement.GetString()!;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new FormatException($"{type} requires a non-empty sessionId.");
        }

        byte[]? data = null;
        if (type == "SHELL_OUTPUT")
        {
            if (!root.TryGetProperty("data", out var dataElement) || dataElement.ValueKind != JsonValueKind.String)
            {
                throw new FormatException("SHELL_OUTPUT requires a base64 data string.");
            }

            try
            {
                data = Convert.FromBase64String(dataElement.GetString()!);
            }
            catch (FormatException exception)
            {
                throw new FormatException("SHELL_OUTPUT data is not valid base64.", exception);
            }
        }

        return new ShellAgentFrame(type, sessionId, data);
    }

    public static byte[] ErrorFrame(string message) => JsonSerializer.SerializeToUtf8Bytes(new { error = message }, Json);

    public static byte[] NoticeBytes(string message) => Encoding.UTF8.GetBytes($"\r\n[{message}]\r\n");
}
