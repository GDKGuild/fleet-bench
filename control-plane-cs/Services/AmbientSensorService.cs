using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using FleetBench.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

[assembly: InternalsVisibleTo("FleetBench.Tests")]

namespace FleetBench.Services;

public sealed record AmbientReading(double TempC, string Source);

public sealed class AmbientSensorService(IConfiguration? configuration = null)
{
    private static readonly TimeSpan FreshnessWindow = TimeSpan.FromSeconds(60);
    private const int MaxProbeLength = 256;
    private readonly object cacheGate = new();
    private (double TempC, DateTimeOffset ReadAt)? cachedProbe;

    public AmbientReading Get(SqliteConnection connection)
        => Resolve(connection, ReadProbeText(), DateTimeOffset.UtcNow);

    internal AmbientReading Resolve(SqliteConnection connection, string? probeText, DateTimeOffset now)
    {
        (double TempC, DateTimeOffset ReadAt)? probe;
        lock (cacheGate)
        {
            if (probeText is not null)
            {
                cachedProbe = ParseProbeText(probeText) is { } tempC ? (tempC, now) : null;
            }

            probe = cachedProbe;
        }

        if (probe is { } cached && now - cached.ReadAt <= FreshnessWindow)
        {
            return new AmbientReading(cached.TempC, "usb_sensor");
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM shop_settings WHERE key = 'ambient_temp_override_c'";
        var raw = command.ExecuteScalar() as string;

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var overrideTemp))
        {
            return new AmbientReading(overrideTemp, "manual_override");
        }

        return new AmbientReading(24.0, "default_fallback");
    }

    public void SetOverride(SqliteConnection connection, double? tempC)
    {
        using var command = connection.CreateCommand();
        if (tempC is null)
        {
            command.CommandText = "DELETE FROM shop_settings WHERE key = 'ambient_temp_override_c'";
            command.ExecuteNonQuery();
            return;
        }

        if (tempC is < -20 or > 80)
        {
            throw new ArgumentOutOfRangeException(nameof(tempC), "Ambient temperature must be between -20 and 80 C.");
        }

        command.CommandText = """
            INSERT INTO shop_settings (key, value, updated_at)
            VALUES ('ambient_temp_override_c', $value, CURRENT_TIMESTAMP)
            ON CONFLICT(key) DO UPDATE SET value = $value, updated_at = CURRENT_TIMESTAMP
            """;
        command.Parameters.AddWithValue("$value", tempC.Value.ToString(CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private string? ReadProbeText()
    {
        var devicePath = configuration?["FLEET_BENCH_AMBIENT_DEVICE"];
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            return null;
        }

        // shortcut: a FIFO with no writer can still block on open; use a file a writer updates.
        try
        {
            using var stream = new FileStream(devicePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, MaxProbeLength, FileOptions.SequentialScan);
            var buffer = new byte[MaxProbeLength];
            var length = stream.Read(buffer, 0, buffer.Length);
            return length > 0 ? Encoding.UTF8.GetString(buffer, 0, length) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static double? ParseProbeText(string content)
    {
        var text = content.Trim();
        var match = Regex.Match(text, @"-?\d+(?:\.\d+)?");
        if (!match.Success ||
            !double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return null;
        }

        var tempC = text.StartsWith("t=", StringComparison.OrdinalIgnoreCase) ? value / 1000.0 : value;
        return tempC is >= -20 and <= 80 ? tempC : null;
    }
}
