using System;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;

internal static class SystemBrightness
{
    private static int wheelRemainder;
    private static long lastScroll;

    internal static bool Adjust(int delta)
    {
        long now = Stopwatch.GetTimestamp();
        if (now - lastScroll > Stopwatch.Frequency / 2) wheelRemainder = 0;
        lastScroll = now;
        wheelRemainder += delta;
        int notches = wheelRemainder / 120;
        wheelRemainder %= 120;
        if (notches == 0) return false;
        try
        {
            using (var search = new ManagementObjectSearcher(@"root\WMI",
                "SELECT InstanceName, CurrentBrightness, Level FROM WmiMonitorBrightness WHERE Active = TRUE"))
            using (var readings = search.Get())
            {
                foreach (ManagementObject reading in readings)
                using (reading)
                {
                    string instance = (string)reading["InstanceName"];
                    byte current = (byte)reading["CurrentBrightness"];
                    byte target = TargetLevel(current, reading["Level"] as byte[], notches);
                    return target == current || SetLevel(instance, target);
                }
            }
        }
        catch (ManagementException error) { Trace.WriteLine(error); }
        catch (UnauthorizedAccessException error) { Trace.WriteLine(error); }
        catch (COMException error) { Trace.WriteLine(error); }
        return false;
    }

    private static byte TargetLevel(byte current, byte[] levels, int notches)
    {
        int target = Math.Max(0, Math.Min(100, current + notches * 5));
        if (levels == null || levels.Length == 0) return (byte)target;
        int direction = Math.Sign(notches);
        int nearest = current, distance = int.MaxValue;
        foreach (byte level in levels)
        {
            int difference = Math.Abs(level - target);
            if (Math.Sign(level - current) != direction || difference >= distance) continue;
            nearest = level;
            distance = difference;
        }
        return (byte)nearest;
    }

    private static bool SetLevel(string instance, byte brightness)
    {
        using (var search = new ManagementObjectSearcher(@"root\WMI",
            "SELECT * FROM WmiMonitorBrightnessMethods WHERE Active = TRUE"))
        using (var methods = search.Get())
        {
            foreach (ManagementObject monitor in methods)
            using (monitor)
            {
                if (!string.Equals(instance, (string)monitor["InstanceName"], StringComparison.OrdinalIgnoreCase))
                    continue;
                object result = monitor.InvokeMethod("WmiSetBrightness", new object[] { 0U, brightness });
                // Some display providers complete the write without returning a status.
                return result == null || Convert.ToUInt32(result) == 0;
            }
        }
        return false;
    }
}
