using System.Security.Cryptography;
using System.Text;
using FleetBench.Data;
using Microsoft.Data.Sqlite;

namespace FleetBench.Services;

public sealed class HardwareIdentityService
{
    private static readonly HashSet<string> JunkSerials = new(StringComparer.OrdinalIgnoreCase)
    {
        "To Be Filled By O.E.M.", "Default string", "System Serial Number",
        "00000000", "None", "N/A", "Not Available", "Unspecified",
    };

    public string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var candidate = value.Trim();
        if (JunkSerials.Contains(candidate) || candidate.All(c => c is '0' or '-' or ' '))
        {
            return null;
        }

        return candidate;
    }

    public string NormalizeMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac))
        {
            return string.Empty;
        }

        var digits = new string(mac.Where(char.IsAsciiHexDigit).ToArray()).ToUpperInvariant();
        return digits.Length == 12 ? digits : string.Empty;
    }

    public string? ComputeFingerprint(string? mac, string? productUuid)
    {
        var normalizedMac = NormalizeMac(mac);
        var normalizedUuid = string.IsNullOrWhiteSpace(productUuid) ? string.Empty : productUuid.Trim().ToUpperInvariant();
        if (normalizedMac.Length == 0 && normalizedUuid.Length == 0)
        {
            return null;
        }

        var input = $"{normalizedMac}|{normalizedUuid}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    public string ResolveDisplayId(string? systemSerial, string? boardSerial, string? mac, string fallbackId)
    {
        var system = Sanitize(systemSerial);
        if (system is not null)
        {
            return system;
        }

        var board = Sanitize(boardSerial);
        if (board is not null)
        {
            return $"MB-{board}";
        }

        var normalizedMac = NormalizeMac(mac);
        if (normalizedMac.Length > 0)
        {
            return $"MAC-{normalizedMac}";
        }

        return $"UNKNOWN-{fallbackId[..8]}";
    }

    public string? FindMachineId(SqliteConnection connection, TelemetryPayload payload)
    {
        var serial = Sanitize(payload.SerialNumber);
        var board = Sanitize(payload.BoardSerial);
        var fingerprint = string.IsNullOrWhiteSpace(payload.HardwareFingerprint)
            ? ComputeFingerprint(payload.MacAddress, payload.ProductUuid)
            : payload.HardwareFingerprint.Trim();
        var mac = NormalizeMac(payload.MacAddress);

        if (serial is not null)
        {
            var id = Lookup(connection, "serial_number", serial);
            if (id is not null)
            {
                return id;
            }
        }

        if (board is not null)
        {
            var id = Lookup(connection, "board_serial", board);
            if (id is not null)
            {
                return id;
            }
        }

        if (fingerprint is not null)
        {
            var byFingerprint = Lookup(connection, "hardware_fingerprint", fingerprint);
            if (byFingerprint is not null)
            {
                return byFingerprint;
            }
        }

        return mac.Length > 0 ? Lookup(connection, "mac_address", mac) : null;
    }

    private static string? Lookup(SqliteConnection connection, string column, string value)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT id FROM machines WHERE {column} = $value LIMIT 1";
        command.Parameters.AddWithValue("$value", value);
        return command.ExecuteScalar() as string;
    }
}
