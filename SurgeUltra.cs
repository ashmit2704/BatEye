using System;
using Windows.Devices.Enumeration;

// Identifies the companion BLE endpoint without opening a link to the controller.
internal static class SurgeUltra
{
    internal const string DeviceName = "Kreo Surge Ultra";

    internal static bool IsCompanion(DeviceInformation device)
    {
        return string.Equals(device.Name, "Surge Ultra", StringComparison.OrdinalIgnoreCase)
            || string.Equals(device.Name, DeviceName, StringComparison.OrdinalIgnoreCase);
    }

    internal static string ClassicId(string companionId)
    {
        return companionId.Length == 12 && companionId.StartsWith("98B6ED", StringComparison.OrdinalIgnoreCase)
            ? "98B6EA" + companionId.Substring(6) : null;
    }

    internal static bool IsCompanionEndpoint(string id)
    {
        return id.Length >= 17 && id.Substring(id.Length - 17, 8).Replace(':', '-')
            .Equals("98-B6-ED", StringComparison.OrdinalIgnoreCase);
    }
}
