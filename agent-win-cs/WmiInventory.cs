using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace FleetBench.Agent;

public sealed record HardwareIdentity(
    string? Manufacturer,
    string? Model,
    string? CpuModel,
    double? RamTotalGb,
    string? BiosVersion,
    string? Motherboard,
    string? SerialNumber,
    string? BoardSerial,
    string? ProductUuid,
    string? MacAddress,
    string? Hostname,
    string? IpAddress,
    string? RamSlotsJson = null,
    string? StorageJson = null,
    string? NicsJson = null,
    string? OsLicenseInfo = null)
{
    public static HardwareIdentity Empty { get; } = new(null, null, null, null, null, null, null, null, null, null, null, null);
}

public static class WmiInventory
{
    private const double BytesPerGib = 1_073_741_824.0;
    private static readonly string[] JunkSerials =
    [
        "To Be Filled By O.E.M.",
        "Default string",
        "System Serial Number",
        "00000000",
        "None",
        "N/A",
    ];

    public static HardwareIdentity Collect()
    {
        var manufacturer = FirstValue("SELECT Manufacturer FROM Win32_ComputerSystem", "Manufacturer");
        var model = FirstValue("SELECT Model FROM Win32_ComputerSystem", "Model");
        var boardManufacturer = FirstValue("SELECT Manufacturer FROM Win32_BaseBoard", "Manufacturer");
        var boardProduct = FirstValue("SELECT Product FROM Win32_BaseBoard", "Product");
        var boardName = Join(boardManufacturer, boardProduct);

        return new HardwareIdentity(
            manufacturer,
            model,
            FirstValue("SELECT Name FROM Win32_Processor", "Name"),
            TotalMemoryGb(),
            FirstValue("SELECT SMBIOSBIOSVersion FROM Win32_BIOS", "SMBIOSBIOSVersion"),
            boardName,
            SanitizeSerial(FirstValue("SELECT SerialNumber FROM Win32_BIOS", "SerialNumber")),
            SanitizeSerial(FirstValue("SELECT SerialNumber FROM Win32_BaseBoard", "SerialNumber")),
            SanitizeSerial(FirstValue("SELECT UUID FROM Win32_ComputerSystemProduct", "UUID")),
            PrimaryMacAddress(),
            Clean(Environment.MachineName),
            PrimaryIpAddress(),
            CollectRamSlotsJson(),
            CollectStorageJson(),
            CollectNicsJson(),
            CollectOsLicenseInfo());
    }

    public static string? SanitizeSerial(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed.All(character => character == '0') ||
            JunkSerials.Any(junk => string.Equals(trimmed, junk, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return trimmed;
    }

    private static string? FirstValue(string query, string property)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(query);
            using var results = searcher.Get();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    var value = Clean(item[property]?.ToString());
                    if (value is not null)
                    {
                        return value;
                    }
                }
            }
        }
        catch (ManagementException error)
        {
            Console.Error.WriteLine($"warning: WMI query {query} failed: {error.Message}");
        }

        return null;
    }

    private static double? TotalMemoryGb()
    {
        ulong totalBytes = 0;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Capacity FROM Win32_PhysicalMemory");
            using var results = searcher.Get();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    if (item["Capacity"] is not null &&
                        ulong.TryParse(item["Capacity"].ToString(), out var capacity))
                    {
                        totalBytes += capacity;
                    }
                }
            }
        }
        catch (ManagementException error)
        {
            Console.Error.WriteLine($"warning: WMI physical memory query failed: {error.Message}");
            return null;
        }

        return totalBytes == 0 ? null : Math.Round(totalBytes / BytesPerGib, 1);
    }

    private static string? CollectRamSlotsJson()
    {
        var slots = new List<object>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceLocator, Capacity, Speed, Manufacturer FROM Win32_PhysicalMemory");
            using var results = searcher.Get();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    ulong.TryParse(item["Capacity"]?.ToString(), out var capacityBytes);
                    int.TryParse(item["Speed"]?.ToString(), out var speedMhz);
                    slots.Add(new
                    {
                        slot = Clean(item["DeviceLocator"]?.ToString()),
                        capacity_gb = capacityBytes > 0 ? Math.Round(capacityBytes / BytesPerGib, 1) : (double?)null,
                        speed_mhz = speedMhz > 0 ? speedMhz : (int?)null,
                        manufacturer = Clean(item["Manufacturer"]?.ToString()),
                    });
                }
            }
        }
        catch (ManagementException error)
        {
            Console.Error.WriteLine($"warning: WMI RAM slot query failed: {error.Message}");
            return null;
        }

        return slots.Count == 0 ? null : JsonSerializer.Serialize(slots);
    }

    private static string? CollectStorageJson()
    {
        var drives = new List<object>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Model, InterfaceType, Size, Status FROM Win32_DiskDrive");
            using var results = searcher.Get();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    ulong.TryParse(item["Size"]?.ToString(), out var sizeBytes);
                    drives.Add(new
                    {
                        model = Clean(item["Model"]?.ToString()),
                        interface_type = Clean(item["InterfaceType"]?.ToString()),
                        size_gb = sizeBytes > 0 ? Math.Round(sizeBytes / 1_000_000_000.0, 1) : (double?)null,
                        status = Clean(item["Status"]?.ToString()),
                    });
                }
            }
        }
        catch (ManagementException error)
        {
            Console.Error.WriteLine($"warning: WMI storage query failed: {error.Message}");
            return null;
        }

        return drives.Count == 0 ? null : JsonSerializer.Serialize(drives);
    }

    private static string? CollectNicsJson()
    {
        var nics = new List<object>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Description, MACAddress, IPAddress FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = True");
            using var results = searcher.Get();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    var mac = Clean(item["MACAddress"]?.ToString())?.Replace('-', ':').ToLowerInvariant();
                    var ips = item["IPAddress"] as string[];
                    nics.Add(new
                    {
                        name = Clean(item["Description"]?.ToString()),
                        mac,
                        ip = ips?.FirstOrDefault(address => !string.IsNullOrWhiteSpace(address)),
                    });
                }
            }
        }
        catch (ManagementException error)
        {
            Console.Error.WriteLine($"warning: WMI NIC query failed: {error.Message}");
            return null;
        }

        return nics.Count == 0 ? null : JsonSerializer.Serialize(nics);
    }

    private static string? CollectOsLicenseInfo()
    {
        var caption = FirstValue("SELECT Caption FROM Win32_OperatingSystem", "Caption");
        var version = FirstValue("SELECT Version FROM Win32_OperatingSystem", "Version");
        var oemKey = FirstValue("SELECT OA3xOriginalProductKey FROM SoftwareLicensingService", "OA3xOriginalProductKey");
        var osPart = Join(caption, version);
        if (oemKey is not null)
        {
            return osPart is not null ? $"{osPart} (OEM key: {oemKey})" : $"OEM key: {oemKey}";
        }

        return osPart;
    }

    private static string? PrimaryMacAddress()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT MACAddress FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = True");
            using var results = searcher.Get();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    var mac = Clean(item["MACAddress"]?.ToString())?.Replace('-', ':').ToLowerInvariant();
                    if (IsValidMac(mac))
                    {
                        return mac;
                    }
                }
            }
        }
        catch (ManagementException error)
        {
            Console.Error.WriteLine($"warning: WMI network adapter query failed: {error.Message}");
        }

        return null;
    }

    private static string? PrimaryIpAddress()
    {
        try
        {
            return Dns.GetHostAddresses(Environment.MachineName)
                .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(address))
                ?.ToString();
        }
        catch (SocketException error)
        {
            Console.Error.WriteLine($"warning: cannot resolve the local IP address: {error.Message}");
            return null;
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine($"warning: invalid local hostname: {error.Message}");
            return null;
        }
    }

    private static bool IsValidMac(string? value)
    {
        if (value is null)
        {
            return false;
        }

        var segments = value.Split(':');
        return segments.Length == 6 &&
            segments.All(segment => segment.Length == 2 && segment.All(Uri.IsHexDigit)) &&
            segments.Any(segment => segment != "00");
    }

    private static string? Join(string? first, string? second)
    {
        var values = new[] { first, second }.Where(value => value is not null).ToArray();
        return values.Length == 0 ? null : string.Join(' ', values);
    }

    private static string? Clean(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
