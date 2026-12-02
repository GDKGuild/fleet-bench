using System.ComponentModel;
using System.Security;
using LibreHardwareMonitor.Hardware;

namespace FleetBench.Agent;

public sealed record SensorSnapshot(double? TempC, double? TjMaxC, double? PowerW)
{
    public bool PowerAvailable => PowerW.HasValue;
}

public sealed class LibreHardwareProbe : IDisposable
{
    private readonly Computer _computer = new() { IsCpuEnabled = true };
    private bool _open;

    public LibreHardwareProbe()
    {
        try
        {
            _computer.Open();
            _open = true;
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine($"warning: LibreHardwareMonitor cannot open sensors: {error.Message}");
        }
        catch (DllNotFoundException error)
        {
            Console.Error.WriteLine($"warning: PawnIO driver is unavailable: {error.Message}");
        }
        catch (EntryPointNotFoundException error)
        {
            Console.Error.WriteLine($"warning: PawnIO driver entry point is unavailable: {error.Message}");
        }
        catch (Win32Exception error)
        {
            Console.Error.WriteLine($"warning: sensor driver access was denied: {error.Message}");
        }
        catch (UnauthorizedAccessException error)
        {
            Console.Error.WriteLine($"warning: sensor driver access was denied: {error.Message}");
        }
        catch (SecurityException error)
        {
            Console.Error.WriteLine($"warning: sensor driver access was denied: {error.Message}");
        }
    }

    public SensorSnapshot Sample()
    {
        double? temperatureC = null;
        double? tjMaxC = null;
        double? packagePowerW = null;

        if (!_open)
        {
            return new SensorSnapshot(null, null, null);
        }

        try
        {
            foreach (var hardware in _computer.Hardware.Where(item => item.HardwareType == HardwareType.Cpu))
            {
                hardware.Update();
                foreach (var sensor in hardware.Sensors)
                {
                    if (sensor.Value is not float value)
                    {
                        continue;
                    }

                    var isPackageTemperature = sensor.SensorType == SensorType.Temperature &&
                        sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase);
                    if (isPackageTemperature)
                    {
                        temperatureC ??= value;
                        tjMaxC ??= ReadTjMax(sensor);
                    }

                    if (sensor.SensorType == SensorType.Temperature && tjMaxC is null)
                    {
                        tjMaxC = ReadTjMax(sensor);
                    }

                    if (sensor.SensorType == SensorType.Power &&
                        sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                    {
                        packagePowerW ??= value;
                    }
                }
            }
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine($"warning: LibreHardwareMonitor sensor update failed: {error.Message}");
        }
        catch (Win32Exception error)
        {
            Console.Error.WriteLine($"warning: LibreHardwareMonitor sensor update failed: {error.Message}");
        }

        return new SensorSnapshot(temperatureC, tjMaxC, packagePowerW);
    }

    public void Dispose()
    {
        if (!_open)
        {
            return;
        }

        _computer.Close();
        _open = false;
    }

    private static double? ReadTjMax(ISensor sensor)
    {
        var parameter = sensor.Parameters.FirstOrDefault(item =>
            item.Name.StartsWith("TjMax", StringComparison.OrdinalIgnoreCase));
        if (parameter is null || parameter.Value <= 0.0f)
        {
            return null;
        }

        return parameter.Value;
    }
}
