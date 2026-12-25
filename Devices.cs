using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Storage.Streams;

internal sealed class Reading
{
    internal string Id, Name, Connection, Status;
    internal int? Percent;
    internal bool Charging, LastKnown, OnExternalPower;
    internal EarbudBattery Earbuds;
    internal bool EarbudsLastKnown;
    internal string TimeEstimate, LeftTimeEstimate, RightTimeEstimate;

    internal IEnumerable<Reading> DisplayRows()
    {
        if (Earbuds == null) { yield return this; yield break; }
        yield return EarbudRow("Left", Earbuds.Left, Earbuds.LeftCharging);
        yield return EarbudRow("Right", Earbuds.Right, Earbuds.RightCharging);
    }

    private Reading EarbudRow(string side, int? level, bool charging)
    {
        return new Reading { Id = Id + side, Name = Name + " · " + side, Connection = Connection,
            Percent = level, Charging = charging, LastKnown = EarbudsLastKnown, Status = Status };
    }
}

internal sealed class Connections
{
    internal readonly Dictionary<string, Reading> Rows = new Dictionary<string, Reading>(StringComparer.OrdinalIgnoreCase);
    internal DeviceInformation[] Classic, LowEnergy;
    internal string[] HidPaths;
    internal string SurgeId, SurgeClassicId;

    internal List<Reading> SortedRows()
    {
        return Rows.Values.OrderBy(row => row.Id == "laptop")
            .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}

internal sealed class KreoMouseSpecs
{
    internal readonly Tuple<int, int> Dpi;
    internal readonly int? PollingRateHz;

    internal KreoMouseSpecs(Tuple<int, int> dpi, int? pollingRateHz)
    {
        Dpi = dpi;
        PollingRateHz = pollingRateHz;
    }
}

internal sealed class DeviceReader
{
    internal const string AepConnected = "System.Devices.Aep.IsConnected";
    internal const string KreoInterface = "HID#VID_3554&PID_F512&MI_01&Col05#";
    internal const string AulaInterface = "HID#VID_3554&PID_FA09&MI_01&Col01#";
    internal const string SurgeInterface = "HID#VID_413D&PID_2131&MI_01#";
    internal static readonly Guid HidInterfaceClass = new Guid("4d1e55b2-f16f-11cf-88cb-001111000030");
    internal const string KreoId = "kreo";
    private const string AulaId = "aula-f75";
    private const string AulaName = "Aula F75";
    private const string DongleConnection = "2.4 GHz dongle";
    // Chimera V2 desktop software's BatteryParam table for receiver 3554:F512.
    // Each successive voltage marks another five percentage points.
    private static readonly int[] KreoVoltageThresholds = {
        3050, 3170, 3230, 3300, 3600, 3660, 3720, 3760, 3800, 3840, 3880,
        3920, 3940, 3960, 3980, 4000, 4020, 4040, 4060, 4080, 4110
    };
    private static readonly Guid BatteryService = Guid.Parse("0000180f-0000-1000-8000-00805f9b34fb");
    private static readonly Guid BatteryLevel = Guid.Parse("00002a19-0000-1000-8000-00805f9b34fb");
    private static readonly Regex Address = new Regex(@"(?:[a-f0-9]{2}[:-]){5}[a-f0-9]{2}$", RegexOptions.IgnoreCase);
    private static readonly Regex PnpAddress = new Regex(@"&([a-f0-9]{12})_C[0-9a-f]+$", RegexOptions.IgnoreCase);
    private readonly Dictionary<string, Reading> previous = new Dictionary<string, Reading>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> nextGatt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

    internal async Task<Connections> Discover()
    {
        var classicTask = Connected(BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected));
        var leTask = Connected(BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected));
        var result = new Connections { HidPaths = Native.HidPaths() };
        bool surgeUsb = result.HidPaths != null && result.HidPaths.Count(path => HasInterface(path, SurgeInterface)) == 1;
        if (result.HidPaths != null && result.HidPaths.Any(path => HasInterface(path, KreoInterface)))
            result.Rows[KreoId] = Make(KreoId, "Kreo Chimera V2", DongleConnection, null, "");
        if (result.HidPaths != null && result.HidPaths.Any(path => HasInterface(path, AulaInterface)))
            result.Rows[AulaId] = Make(AulaId, AulaName, DongleConnection, null, "");

        result.Classic = await classicTask.ConfigureAwait(false);
        foreach (var device in result.Classic ?? new DeviceInformation[0])
        {
            string key = Key(device);
            result.Rows[key] = Make(key, device.Name, "Bluetooth", null, "");
        }

        result.LowEnergy = await leTask.ConfigureAwait(false);
        var surge = await FindSurge(result.LowEnergy, result.Rows, surgeUsb).ConfigureAwait(false);
        foreach (var device in result.LowEnergy ?? new DeviceInformation[0])
        {
            string key = Key(device);
            if (!SurgeUltra.IsCompanion(device) && !result.Rows.ContainsKey(key))
                result.Rows[key] = Make(key, device.Name, "Bluetooth LE", null, "");
        }
        if (surge != null || surgeUsb)
        {
            result.SurgeId = surge == null ? "surge-usb" : Key(surge);
            result.SurgeClassicId = SurgeUltra.ClassicId(result.SurgeId);
            if (result.SurgeClassicId != null) result.Rows.Remove(result.SurgeClassicId);
            result.Rows[result.SurgeId] = Make(result.SurgeId, SurgeUltra.DeviceName, surgeUsb ? "USB" : "Bluetooth", null, "");
        }
        if (LaptopPowerAvailable(SystemInformation.PowerStatus))
            result.Rows["laptop"] = Make("laptop", "Laptop battery", "System", null, "");
        return result;
    }

    internal static bool HasInterface(string path, string id)
    {
        return path != null && path.IndexOf(id, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal async Task<List<Reading>> Read(bool force, SurgeBatteryLink surgeBattery = null)
    {
        var connections = await Discover().ConfigureAwait(false);
        var rows = connections.Rows;
        var mouseTask = Task.Run(() => ReadKreo(connections.HidPaths));
        var keyboardTask = Task.Run(() => ReadAula(connections.HidPaths));
        var nordBuds = rows.Values.FirstOrDefault(row => row.Connection == "Bluetooth" &&
            string.Equals(row.Name, NordBudsBattery.DeviceName, StringComparison.OrdinalIgnoreCase));
        string earbudStatus = null;
        var budTask = nordBuds == null ? null : Task.Run(() => NordBudsBattery.Read(nordBuds.Id, out earbudStatus));
        if (connections.Classic != null && connections.Classic.Length > 0)
        {
            var levels = Native.ClassicBattery();
            foreach (var device in connections.Classic)
            {
                string key = Key(device);
                if (key == connections.SurgeClassicId) key = connections.SurgeId;
                var row = rows[key];
                int level;
                if (levels.TryGetValue(Key(device), out level))
                {
                    row.Percent = level;
                    row.Status = "Windows reading";
                }
                else rows[key] = LastKnown(key, row.Name, row.Connection, "No Windows battery reading");
            }
        }

        var gatt = new List<Task<Reading>>();
        var activeLe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DeviceInformation[] le = connections.LowEnergy;
        foreach (var device in le ?? new DeviceInformation[0])
        {
            string key = Key(device);
            // The companion uses its own battery protocol.
            if (SurgeUltra.IsCompanion(device)) continue;
            activeLe.Add(key);
            Reading existing;
            if (rows.TryGetValue(key, out existing) && existing.Percent.HasValue && !existing.LastKnown) continue;
            DateTime due;
            if (!device.Pairing.IsPaired)
                rows[key] = LastKnown(key, device.Name, "Bluetooth LE", "Battery unavailable");
            else if (!force && nextGatt.TryGetValue(key, out due) && DateTime.UtcNow < due)
                rows[key] = LastKnown(key, device.Name, "Bluetooth LE", "Battery unavailable");
            else
                gatt.Add(ReadLe(device, key));
        }
        foreach (var result in await Task.WhenAll(gatt).ConfigureAwait(false))
        {
            rows[result.Id] = result;
            if (result.Percent.HasValue) nextGatt.Remove(result.Id);
            else nextGatt[result.Id] = DateTime.UtcNow.AddMinutes(10);
        }
        if (le != null)
            foreach (var key in nextGatt.Keys.Where(key => !activeLe.Contains(key)).ToArray()) nextGatt.Remove(key);
        if (connections.Classic == null || le == null)
            foreach (var saved in previous.Values)
                if (!rows.ContainsKey(saved.Id) && ((connections.Classic == null && saved.Connection == "Bluetooth")
                    || (le == null && saved.Connection == "Bluetooth LE")))
                    rows[saved.Id] = LastKnown(saved.Id, saved.Name, saved.Connection, "Bluetooth scan unavailable");

        if (connections.SurgeId != null)
        {
            var surge = rows[connections.SurgeId];
            if (surgeBattery != null && surgeBattery.Id == surge.Id && (!surge.Percent.HasValue || surge.LastKnown))
            {
                var controllerBattery = surgeBattery.Read();
                if (controllerBattery != null)
                {
                    surge.Percent = controllerBattery.Item1;
                    surge.Charging = controllerBattery.Item2;
                    surge.LastKnown = false;
                    surge.Status = "Controller battery reading";
                }
            }
            if (!surge.Percent.HasValue)
                rows[surge.Id] = LastKnown(surge.Id, surge.Name, surge.Connection, "No Windows battery reading");
        }

        Reading mouse = await mouseTask.ConfigureAwait(false);
        if (mouse != null) rows[mouse.Id] = mouse;
        Reading keyboard = await keyboardTask.ConfigureAwait(false);
        if (keyboard != null) rows[keyboard.Id] = keyboard;
        if (budTask != null)
        {
            var row = rows[nordBuds.Id];
            var split = await budTask.ConfigureAwait(false);
            row.Status = earbudStatus;
            if (split != null)
            {
                row.Earbuds = split;
                row.Percent = Math.Min(split.Left ?? 101, split.Right ?? 101);
                row.Charging = false;
                row.LastKnown = false;
                row.EarbudsLastKnown = false;
            }
            else
            {
                Reading saved;
                if (previous.TryGetValue(row.Id, out saved)) row.Earbuds = saved.Earbuds;
                row.EarbudsLastKnown = row.Earbuds != null;
            }
        }
        var power = SystemInformation.PowerStatus;
        if (LaptopPowerAvailable(power))
        {
            var laptop = Make("laptop", "Laptop battery", "System", (int)Math.Round(100 * power.BatteryLifePercent), "");
            laptop.Charging = (power.BatteryChargeStatus & BatteryChargeStatus.Charging) != 0;
            laptop.OnExternalPower = power.PowerLineStatus == PowerLineStatus.Online;
            rows[laptop.Id] = laptop;
        }
        else rows.Remove("laptop");
        previous.Clear();
        foreach (var pair in rows) previous[pair.Key] = pair.Value;
        return connections.SortedRows();
    }

    private static bool LaptopPowerAvailable(PowerStatus power)
    {
        return (int)power.BatteryChargeStatus != 255 && (power.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0
            && power.BatteryLifePercent >= 0 && power.BatteryLifePercent <= 1;
    }

    private static async Task<DeviceInformation> FindSurge(DeviceInformation[] le,
        Dictionary<string, Reading> active, bool usb)
    {
        bool possibleClassic = active.Any(pair => pair.Key.StartsWith("98B6EA", StringComparison.OrdinalIgnoreCase)
            && string.Equals(pair.Value.Name, "Xbox Wireless Controller", StringComparison.OrdinalIgnoreCase));
        if (!possibleClassic && !usb) return null;
        var connected = (le ?? new DeviceInformation[0]).FirstOrDefault(device =>
        {
            if (!SurgeUltra.IsCompanion(device)) return false;
            string classic = SurgeUltra.ClassicId(Key(device));
            return classic != null && active.ContainsKey(classic);
        });
        if (connected != null) return connected;
        try
        {
            var paired = await Wait(DeviceInformation.FindAllAsync(
                BluetoothLEDevice.GetDeviceSelectorFromPairingState(true), new[] { AepConnected },
                DeviceInformationKind.AssociationEndpoint), 3500).ConfigureAwait(false);
            var candidates = paired.Concat(le ?? new DeviceInformation[0]).Where(SurgeUltra.IsCompanion)
                .GroupBy(Key, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
            foreach (var device in candidates)
            {
                string classic = SurgeUltra.ClassicId(Key(device));
                if (classic != null && active.ContainsKey(classic)) return device;
            }
            return usb && candidates.Length == 1 ? candidates[0] : null;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return null;
        }
    }

    private static async Task<DeviceInformation[]> Connected(string selector)
    {
        try
        {
            var devices = await Wait(DeviceInformation.FindAllAsync(selector, new[] { AepConnected },
                DeviceInformationKind.AssociationEndpoint), 7000).ConfigureAwait(false);
            // The selector also matches some cached endpoints. Require explicit connection status.
            return devices.Where(device =>
            {
                object value;
                return device.Properties.TryGetValue(AepConnected, out value) && value is bool && (bool)value;
            }).ToArray();
        }
        catch (UnauthorizedAccessException) { return null; }
        catch (TimeoutException) { return null; }
        catch (FileNotFoundException) { return null; }
        catch (Exception error)
        {
            if (error is COMException || error is OperationCanceledException || error.HResult == unchecked((int)0x80070490))
                return null;
            throw;
        }
    }

    private static string Key(DeviceInformation device)
    {
        var match = Address.Match(device.Id);
        return match.Success ? match.Value.Replace(":", "").Replace("-", "").ToUpperInvariant() : device.Id;
    }

    private async Task<Reading> ReadLe(DeviceInformation device, string key)
    {
        try
        {
            using (var link = await Wait(BluetoothLEDevice.FromIdAsync(device.Id), 2500).ConfigureAwait(false))
            {
                if (link != null && link.ConnectionStatus == BluetoothConnectionStatus.Connected)
                {
                    var services = await Wait(link.GetGattServicesForUuidAsync(BatteryService, BluetoothCacheMode.Cached), 2500).ConfigureAwait(false);
                    int? percent = null;
                    foreach (var service in services.Services)
                    {
                        using (service)
                        {
                            if (percent.HasValue || services.Status != GattCommunicationStatus.Success) continue;
                            var characteristics = await Wait(service.GetCharacteristicsForUuidAsync(BatteryLevel, BluetoothCacheMode.Cached), 2500).ConfigureAwait(false);
                            if (characteristics.Status != GattCommunicationStatus.Success || characteristics.Characteristics.Count == 0) continue;
                            var value = await Wait(characteristics.Characteristics[0].ReadValueAsync(BluetoothCacheMode.Uncached), 2500).ConfigureAwait(false);
                            if (value.Status != GattCommunicationStatus.Success || value.Value.Length != 1) continue;
                            using (var reader = DataReader.FromBuffer(value.Value))
                            {
                                byte level = reader.ReadByte();
                                if (level <= 100) percent = level;
                            }
                        }
                    }
                    if (percent.HasValue) return Make(key, device.Name, "Bluetooth LE", percent, "");
                }
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (TimeoutException) { }
        catch (Exception error)
        {
            if (!(error is COMException) && !(error is OperationCanceledException) && error.HResult != unchecked((int)0x80070490))
                throw;
        }
        return LastKnown(key, device.Name, "Bluetooth LE", "Battery unavailable");
    }

    private Reading ReadKreo(string[] interfaces)
    {
        const string name = "Kreo Chimera V2";
        const string connection = DongleConnection;
        if (interfaces == null)
            return previous.ContainsKey(KreoId) ? LastKnown(KreoId, name, connection, "Receiver unavailable") : null;
        var paths = interfaces.Where(path =>
            HasInterface(path, KreoInterface)).ToArray();
        if (paths.Length == 0) return null;

        string status = "Mouse asleep or out of range";
        foreach (var path in paths)
        {
            try
            {
                var reply = Native.KreoBattery(path);
                if (reply == null) continue;
                int millivolts = (reply[8] << 8) | reply[9];
                bool charging = reply[7] == 1;
                var result = Make(KreoId, name, connection, KreoBatteryPercent(reply[6], millivolts, charging),
                    string.Format("Receiver {0}%, {1} mV", reply[6], millivolts));
                result.Charging = charging;
                return result;
            }
            catch (Win32Exception error)
            {
                status = error.NativeErrorCode == 5 ? "Receiver access denied" : "Receiver unavailable";
            }
            catch (IOException) { status = "Receiver unavailable"; }
            catch (OperationCanceledException) { }
        }
        return LastKnown(KreoId, name, connection, status);
    }

    private Reading ReadAula(string[] interfaces)
    {
        if (interfaces == null)
            return previous.ContainsKey(AulaId)
                ? LastKnown(AulaId, AulaName, DongleConnection, "Receiver unavailable") : null;
        var paths = interfaces.Where(path => HasInterface(path, AulaInterface)).ToArray();
        if (paths.Length == 0) return null;

        string status = "Keyboard asleep or out of range";
        foreach (string path in paths)
        {
            try
            {
                var reply = Native.AulaBattery(path);
                if (reply == null) continue;
                var row = Make(AulaId, AulaName, DongleConnection, reply[5], "Receiver reading");
                row.Charging = (reply[6] & 0x10) != 0;
                return row;
            }
            catch (Win32Exception error)
            {
                status = error.NativeErrorCode == 5 ? "Receiver access denied" : "Receiver unavailable";
            }
            catch (IOException) { status = "Receiver unavailable"; }
        }
        return LastKnown(AulaId, AulaName, DongleConnection, status);
    }

    internal static Tuple<int, int> ReadKreoDpi()
    {
        var specs = ReadKreoSpecs(false);
        return specs == null ? null : specs.Dpi;
    }

    internal static KreoMouseSpecs ReadKreoSpecs(bool includePollingRate = true)
    {
        var paths = Native.HidPaths() ?? new string[0];
        foreach (string path in paths.Where(path => HasInterface(path, KreoInterface)))
        {
            try
            {
                var specs = Native.KreoSpecs(path, includePollingRate);
                if (specs != null && (specs.Dpi != null || specs.PollingRateHz.HasValue)) return specs;
            }
            catch (Win32Exception error) { System.Diagnostics.Debug.WriteLine(error); }
            catch (IOException error) { System.Diagnostics.Debug.WriteLine(error); }
        }
        return null;
    }

    // Chimera desktop driver sensor codes, indexed by the configured DPI steps.
    private static readonly byte[] Kreo3311DpiCodes = {
        0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0E, 0x0F, 0x10, 0x11, 0x12,
        0x13, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x20, 0x22, 0x23, 0x24, 0x25,
        0x26, 0x27, 0x29, 0x2A, 0x2B, 0x2C, 0x2D, 0x2F, 0x30, 0x31, 0x32, 0x33, 0x34, 0x36, 0x37, 0x38,
        0x39, 0x3A, 0x3B, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x4A, 0x4B,
        0x4C, 0x4D, 0x4E, 0x4F, 0x51, 0x52, 0x53, 0x54, 0x55, 0x57, 0x58, 0x59, 0x5A, 0x5B, 0x5C, 0x5E,
        0x5F, 0x60, 0x61, 0x62, 0x63, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6B, 0x6C, 0x6D, 0x6E, 0x6F, 0x70,
        0x72, 0x73, 0x74, 0x75, 0x76, 0x77, 0x79, 0x7A, 0x7B, 0x7C, 0x7D, 0x7F, 0x80, 0x81, 0x82, 0x83,
        0x84, 0x86, 0x87, 0x88, 0x89, 0x8A, 0x8B, 0x8D, 0x8E, 0x8F, 0x90, 0x91, 0x93, 0x94, 0x95, 0x96,
        0x97, 0x98, 0x9A, 0x9B, 0x9C, 0x9D, 0x9E, 0x9F, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0xA7, 0xA8, 0xA9,
        0xAA, 0xAB, 0xAC, 0xAE, 0xAF, 0xB0, 0xB1, 0xB2, 0xB3, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBB, 0xBC,
        0xBD, 0xBE, 0xBF, 0xC0, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7, 0xC9, 0xCA, 0xCB, 0xCC, 0xCD, 0xCF,
        0xD0, 0xD1, 0xD2, 0xD3, 0xD4, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xDB, 0xDD, 0xDE, 0xDF, 0xE0, 0xE1,
        0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xEA, 0xEB,
    };
    private static readonly byte[] Kreo3315DpiCodes = {
        0x00, 0x01, 0x03, 0x04, 0x05, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0D, 0x0E, 0x0F, 0x10, 0x11, 0x13,
        0x14, 0x15, 0x16, 0x17, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x20, 0x21, 0x22, 0x23, 0x24, 0x26,
        0x27, 0x28, 0x29, 0x2A, 0x2C, 0x2D, 0x2E, 0x2F, 0x30, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x39,
        0x3A, 0x3B, 0x3C, 0x3D, 0x3F, 0x40, 0x41, 0x42, 0x43, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4B, 0x4C,
        0x4D, 0x4E, 0x4F, 0x50, 0x52, 0x53, 0x54, 0x55, 0x56, 0x58, 0x59, 0x5A, 0x5B, 0x5C, 0x5E, 0x5F,
        0x60, 0x61, 0x62, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6B, 0x6C, 0x6D, 0x6E, 0x6F, 0x71, 0x72,
        0x73, 0x74, 0x75, 0x77, 0x78, 0x79, 0x7A, 0x7B, 0x7D, 0x7E, 0x7F, 0x80, 0x81, 0x83, 0x84, 0x85,
        0x86, 0x87, 0x88, 0x8A, 0x8B, 0x8C, 0x8D, 0x8E, 0x90, 0x91, 0x92, 0x93, 0x94, 0x96, 0x97, 0x98,
        0x99, 0x9A, 0x9C, 0x9D, 0x9E, 0x9F, 0xA0, 0xA1, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA9, 0xAA, 0xAB,
        0xAC, 0xAD, 0xAF, 0xB0, 0xB1, 0xB2, 0xB3, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xBC, 0xBD, 0xBE,
        0xBF, 0xC0, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC8, 0xC9, 0xCA, 0xCB, 0xCC, 0xCE, 0xCF, 0xD0, 0xD1,
        0xD2, 0xD3, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDB, 0xDC, 0xDD, 0xDE, 0xDF, 0xE1, 0xE2, 0xE3, 0xE4,
        0xE5, 0xE7, 0xE8, 0xE9, 0xEA, 0xEB, 0xED, 0xEE,
    };
    private static readonly byte[] Kreo3315ExtendedDpiCodes = {
        0x76, 0x77, 0x79, 0x7A, 0x7B, 0x7C, 0x7E, 0x7F, 0x80, 0x81, 0x82, 0x83, 0x85, 0x86, 0x87, 0x88,
        0x89, 0x8B, 0x8C, 0x8D, 0x8E, 0x8F, 0x90, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x99, 0x9A, 0x9B,
        0x9C, 0x9D, 0x9F, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xAC, 0xAD, 0xAE,
        0xAF, 0xB0, 0xB1, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xBA, 0xBB, 0xBC,
    };

    internal static Tuple<int, int> DecodeKreoDpi(byte model, byte x, byte y, byte flags, byte checksum)
    {
        if (((x + y + flags + checksum) & 255) != 0x55) return null;
        int? horizontal = DecodeKreoDpiAxis(model, x, flags & 15);
        int? vertical = DecodeKreoDpiAxis(model, y, flags >> 4);
        return horizontal.HasValue && vertical.HasValue ? Tuple.Create(horizontal.Value, vertical.Value) : null;
    }

    private static int? DecodeKreoDpiAxis(byte model, byte code, int flags)
    {
        if (model != 5 && model != 9) return null;
        var baseCodes = model == 5 ? Kreo3311DpiCodes : Kreo3315DpiCodes;
        if (flags == 0)
        {
            int step = Array.IndexOf(baseCodes, code);
            if (step >= 0) return (step + 1) * 50;
        }
        if (flags == 2)
        {
            if (model == 9)
            {
                int step = Array.IndexOf(Kreo3315ExtendedDpiCodes, code);
                if (step >= 0) return 10100 + step * 100;
            }
            else
            {
                int step = Array.IndexOf(baseCodes, code);
                // Extended mode doubles the PAW3311 sensor setting.
                if (step >= 100 && step < 120) return (step + 1) * 100;
            }
        }
        return null;
    }

    internal static int KreoBatteryPercent(int receiverPercent, int millivolts, bool charging)
    {
        if (millivolts == 0 || millivolts == ushort.MaxValue) return receiverPercent;
        if (millivolts >= KreoVoltageThresholds[KreoVoltageThresholds.Length - 1])
            return charging ? 99 : 100;
        if (millivolts < KreoVoltageThresholds[0]) return 1;

        int upper = 1;
        while (millivolts >= KreoVoltageThresholds[upper]) upper++;
        int lowerVoltage = KreoVoltageThresholds[upper - 1];
        int millivoltsPerPercent = (KreoVoltageThresholds[upper] - lowerVoltage) / 5;
        int percent = (upper - 1) * 5 + (millivolts - lowerVoltage) / millivoltsPerPercent;
        return percent == 0 || percent == 15 ? percent + 1 : percent;
    }

    private Reading LastKnown(string key, string name, string connection, string status)
    {
        Reading saved;
        if (previous.TryGetValue(key, out saved) && saved.Percent.HasValue)
        {
            var row = Make(key, name, connection, saved.Percent, "Last known");
            row.Charging = saved.Charging;
            row.LastKnown = true;
            row.Earbuds = saved.Earbuds;
            row.EarbudsLastKnown = saved.Earbuds != null;
            return row;
        }
        return Make(key, name, connection, null, status);
    }

    private static Reading Make(string id, string name, string connection, int? percent, string status)
    {
        return new Reading { Id = id, Name = string.IsNullOrWhiteSpace(name) ? "Bluetooth device" : name,
            Connection = connection, Percent = percent, Status = status };
    }

    internal static async Task<T> Wait<T>(IAsyncOperation<T> operation, int milliseconds)
    {
        var result = new TaskCompletionSource<T>();
        operation.Completed = (work, status) =>
        {
            try { result.TrySetResult(work.GetResults()); }
            catch (Exception error) { result.TrySetException(error); }
        };
        if (await Task.WhenAny(result.Task, Task.Delay(milliseconds)).ConfigureAwait(false) != result.Task)
        {
            operation.Cancel();
            throw new TimeoutException("Bluetooth operation timed out.");
        }
        return await result.Task.ConfigureAwait(false);
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            internal Guid Format;
            internal uint Id;
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint type,
            [Out] byte[] buffer, ref uint length, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid type, string id, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_Interface_ListW(ref Guid type, string id, [Out] char[] buffer, uint length, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share,
            IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("hid.dll")]
        private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
        [DllImport("hid.dll")]
        private static extern bool HidD_FreePreparsedData(IntPtr data);
        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(IntPtr data, [Out] ushort[] caps);
        [DllImport("hid.dll")]
        private static extern bool HidD_FlushQueue(SafeFileHandle handle);

        internal static Dictionary<string, int> ClassicBattery()
        {
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            const uint presentEnumerator = 0x101;
            const string filter = "BTHENUM";
            uint length;
            if (CM_Get_Device_ID_List_SizeW(out length, filter, presentEnumerator) != 0) return result;
            var buffer = new char[length];
            if (CM_Get_Device_ID_ListW(filter, buffer, length, presentEnumerator) != 0) return result;
            var key = new PropertyKey { Format = Guid.Parse("104ea319-6ee2-4701-bd47-8ddbf425bbe5"), Id = 2 };
            var value = new byte[1];
            foreach (var id in new string(buffer).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var match = PnpAddress.Match(id);
                uint node, type, size = 1;
                if (match.Success && CM_Locate_DevNodeW(out node, id, 0) == 0
                    && CM_Get_DevNode_PropertyW(node, ref key, out type, value, ref size, 0) == 0
                    && type == 3 && size == 1 && value[0] <= 100)
                    result[match.Groups[1].Value] = value[0];
            }
            return result;
        }

        internal static string[] HidPaths()
        {
            var type = HidInterfaceClass;
            uint length;
            if (CM_Get_Device_Interface_List_SizeW(out length, ref type, null, 0) != 0) return null;
            var buffer = new char[length];
            if (CM_Get_Device_Interface_ListW(ref type, null, buffer, length, 0) != 0) return null;
            return new string(buffer).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static readonly object KreoReceiverLock = new object();

        internal static byte[] AulaBattery(string path)
        {
            // The F75's battery status request is a 20-byte HID output report.
            const byte reportId = 0x13, getStatus = 0x4A;
            var request = new byte[20];
            request[0] = reportId;
            request[1] = getStatus;
            request[19] = reportId + getStatus;
            return ReadHidReceiver(path, request.Length, stream => ExchangeReport(stream, request, reply =>
                reply[0] == reportId && reply[1] == getStatus && reply[2] == 1 &&
                reply[4] == 2 && reply[5] <= 100 &&
                (reply.Take(19).Sum(value => (int)value) & 255) == reply[19]));
        }

        internal static byte[] KreoBattery(string path)
        {
            return ReadKreoReceiver(path, stream =>
            {
                Report(stream, 3);
                var reply = Report(stream, 4);
                return reply != null && reply[5] == 2 && reply[6] <= 100 ? reply : null;
            });
        }

        internal static KreoMouseSpecs KreoSpecs(string path, bool includePollingRate)
        {
            return ReadKreoReceiver(path, stream =>
            {
                Report(stream, 3);
                var stage = ReadKreoFlash(stream, 4, 1);
                var entry = stage != null && stage[6] < 8
                    ? ReadKreoFlash(stream, (byte)(12 + 4 * stage[6]), 4) : null;
                var id = Report(stream, 1, count: 8, matches: reply =>
                    reply[10] == 69 && (reply[11] == 5 || reply[11] == 9));
                if (id == null) return null;

                var dpi = entry == null ? null : DecodeKreoDpi(id[11], entry[6], entry[7], entry[8], entry[9]);
                int? pollingRate = null;
                if (includePollingRate)
                {
                    try
                    {
                        var rate = ReadKreoFlash(stream, 0, 1);
                        if (rate != null) pollingRate = DecodeKreoPollingRate(rate[6]);
                    }
                    catch (IOException error) { System.Diagnostics.Debug.WriteLine(error); }
                }
                return new KreoMouseSpecs(dpi, pollingRate);
            });
        }

        private static int? DecodeKreoPollingRate(byte code)
        {
            // CompX encodes USB intervals up to 8 ms, then multiples of 125 Hz.
            if (code == 0 || code > 32) return null;
            return code <= 8 ? 1000 / code : code * 125;
        }

        private static byte[] ReadKreoFlash(FileStream stream, byte address, byte length)
        {
            return Report(stream, 8, address, length,
                reply => reply[2] == 0 && reply[3] == 0 && reply[4] == address && reply[5] == length);
        }

        private static T ReadKreoReceiver<T>(string path, Func<FileStream, T> read) where T : class
        {
            lock (KreoReceiverLock)
                return ReadHidReceiver(path, 17, read);
        }

        private static T ReadHidReceiver<T>(string path, int reportLength, Func<FileStream, T> read) where T : class
        {
            using (var handle = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                IntPtr data;
                if (!HidD_GetPreparsedData(handle, out data)) return null;
                var caps = new ushort[32];
                try
                {
                    if (HidP_GetCaps(data, caps) != 0x00110000 || caps[1] != 0xFF02 || caps[0] != 2
                        || caps[2] != reportLength || caps[3] != reportLength) return null;
                }
                finally { HidD_FreePreparsedData(data); }
                HidD_FlushQueue(handle);
                using (var stream = new FileStream(handle, FileAccess.ReadWrite, 1, true))
                    return read(stream);
            }
        }

        private static byte[] Report(FileStream stream, byte command, byte address = 0, byte count = 0,
            Func<byte[], bool> matches = null)
        {
            var request = new byte[17];
            request[0] = 8;
            request[1] = command;
            request[4] = address;
            request[5] = count;
            if (command == 1)
                Array.Copy(Guid.NewGuid().ToByteArray(), 0, request, 6, 4);
            request[16] = (byte)(0x55 - request.Sum(value => (int)value));
            return ExchangeReport(stream, request, reply => reply[0] == 8 && reply[1] == command
                && (reply.Sum(value => (int)value) & 255) == 0x55
                && (matches == null || matches(reply)));
        }

        private static byte[] ExchangeReport(FileStream stream, byte[] request, Func<byte[], bool> matches)
        {
            using (var timeout = new CancellationTokenSource(1500))
            {
                try
                {
                    stream.WriteAsync(request, 0, request.Length, timeout.Token).GetAwaiter().GetResult();
                    for (int attempt = 0; attempt < 8; attempt++)
                    {
                        var reply = new byte[request.Length];
                        int length = stream.ReadAsync(reply, 0, reply.Length, timeout.Token).GetAwaiter().GetResult();
                        if (length == reply.Length && matches(reply)) return reply;
                    }
                }
                catch (OperationCanceledException) { }
            }
            return null;
        }
    }
}
