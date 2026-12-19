using System;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

// One companion link per active controller.
internal sealed class SurgeBatteryLink
{
    private static readonly Guid Service = new Guid("d7f010e0-660d-46e9-96c3-19c4148bdab5");
    private static readonly Guid Write = new Guid("d7f010e1-660d-46e9-96c3-19c4148bdab5");
    private static readonly Guid Notify = new Guid("d7f010e2-660d-46e9-96c3-19c4148bdab5");
    private static readonly byte[] PayloadMask = {51,99,157,121,242,219,162,26,170,33,139,232,116,211,88};
    private static readonly byte[] HeaderMask = {161,82,213,163,245,137,246,143,240,157,72,147,234,52,49,186,195,77,198,235,
        73,96,216,163,218,42,83,141,244,97,24,191,174,215,111,81,228,160,217,146};
    private static readonly byte[] PowerQuery = {2, 0xDF, 0xAB};
    private readonly object gate = new object();
    private readonly Random random = new Random();
    private BluetoothLEDevice link;
    private GattDeviceService service;
    private GattCharacteristic write, notify;
    private GattWriteOption mode;
    private volatile Tuple<byte, TaskCompletionSource<byte[]>> pending;
    private volatile bool closed, disconnected;
    private bool attempted, ready;
    private byte serial = 0x40;

    internal readonly string Id;
    internal bool Unavailable { get { return disconnected; } }

    internal SurgeBatteryLink(string id)
    {
        Id = id;
    }

    internal Tuple<int, bool> Read()
    {
        lock (gate)
        {
            if (closed || disconnected) return null;
            try
            {
                if (!attempted)
                {
                    attempted = true;
                    Open();
                }
                if (!ready || closed) return null;
                byte[] power;
                try
                {
                    power = Request(0x1D, PowerQuery);
                }
                finally
                {
                    // Restore the controller's normal reporting mode even after a read timeout.
                    if (IsConnected) Send(0x1E, ++serial, PowerQuery);
                }
                return BatteryLevel(power);
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine(error);
                if (!ready || !IsConnected) Release();
                return null;
            }
        }
    }

    internal static Tuple<int, bool> BatteryLevel(byte[] power)
    {
        if (power.Length < 5 || power[0] != power.Length - 1 || power[1] != 0xDF || power[2] != 0xAA)
            return null;
        byte flags = power[4];
        int percent = (flags & 0x80) != 0 ? 100 : (flags & 0x40) != 0 ? 75 : (flags & 0x20) != 0 ? 50 : 25;
        return Tuple.Create(percent, (flags & 0x10) != 0);
    }

    private bool IsConnected
    {
        get { return !disconnected && link != null && link.ConnectionStatus == BluetoothConnectionStatus.Connected; }
    }

    private void Open()
    {
        ulong address = Convert.ToUInt64(Id, 16);
        link = DeviceReader.Wait(BluetoothLEDevice.FromBluetoothAddressAsync(address), 5000).GetAwaiter().GetResult();
        if (closed || link == null || link.BluetoothAddress != address)
            throw new InvalidOperationException("Surge Ultra battery endpoint unavailable.");
        var services = DeviceReader.Wait(link.GetGattServicesForUuidAsync(Service, BluetoothCacheMode.Uncached), 5000)
            .GetAwaiter().GetResult();
        if (services.Status != GattCommunicationStatus.Success || services.Services.Count != 1)
        {
            foreach (var unexpected in services.Services) unexpected.Dispose();
            throw new InvalidOperationException("Surge Ultra battery service unavailable.");
        }
        service = services.Services[0];
        link.ConnectionStatusChanged += OnConnectionStatusChanged;
        if (closed || !IsConnected) throw new InvalidOperationException("Surge Ultra battery link disconnected.");

        var characteristics = DeviceReader.Wait(service.GetCharacteristicsAsync(BluetoothCacheMode.Cached), 5000)
            .GetAwaiter().GetResult();
        if (closed || !IsConnected || characteristics.Status != GattCommunicationStatus.Success)
            throw new InvalidOperationException("Surge Ultra characteristics unavailable.");
        write = characteristics.Characteristics.Single(item => item.Uuid == Write);
        notify = characteristics.Characteristics.Single(item => item.Uuid == Notify);
        mode = (write.CharacteristicProperties & GattCharacteristicProperties.Write) != 0
            ? GattWriteOption.WriteWithResponse : GattWriteOption.WriteWithoutResponse;
        notify.ValueChanged += OnValueChanged;
        var status = DeviceReader.Wait(notify.WriteClientCharacteristicConfigurationDescriptorAsync(
            GattClientCharacteristicConfigurationDescriptorValue.Notify), 5000).GetAwaiter().GetResult();
        if (status != GattCommunicationStatus.Success)
            throw new InvalidOperationException("Surge Ultra battery subscription failed.");

        var identity = Request(0x91, new byte[0]);
        if (identity.Length < 7 || identity[0] != identity.Length - 1)
            throw new InvalidOperationException("Surge Ultra identity response invalid.");
        ready = true;
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice device, object args)
    {
        if (device.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
        {
            // A new connection can buzz. Wait for the controller to connect again.
            disconnected = true;
            var current = pending;
            if (current != null) current.Item2.TrySetCanceled();
            Task.Run(() => { lock (gate) Release(); });
        }
    }

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var current = pending;
        if (current == null) return;
        using (var input = DataReader.FromBuffer(args.CharacteristicValue))
        {
            if (input.UnconsumedBufferLength < 5 || input.UnconsumedBufferLength > 20) return;
            var frame = new byte[input.UnconsumedBufferLength];
            input.ReadBytes(frame);
            var response = Decode(frame);
            if ((response[1] & 31) == response.Length && response[0] == 0x19
                && response[2] == current.Item1 && Crc(response) == response[response.Length - 1])
                current.Item2.TrySetResult(response.Skip(4).Take(response.Length - 5).ToArray());
        }
    }

    private byte[] Request(byte opcode, byte[] payload)
    {
        if (closed) throw new OperationCanceledException();
        var reply = new TaskCompletionSource<byte[]>();
        byte requestSerial = ++serial;
        pending = Tuple.Create(requestSerial, reply);
        try
        {
            Send(opcode, requestSerial, payload);
            if (Task.WhenAny(reply.Task, Task.Delay(3500)).GetAwaiter().GetResult() != reply.Task)
                throw new TimeoutException("Surge Ultra battery link did not reply.");
            return reply.Task.GetAwaiter().GetResult();
        }
        finally { pending = null; }
    }

    private void Send(byte opcode, byte requestSerial, byte[] payload)
    {
        if (!IsConnected) throw new InvalidOperationException("Surge Ultra battery link disconnected.");
        using (var output = new DataWriter())
        {
            output.WriteBytes(Encode(opcode, requestSerial, (byte)random.Next(256), payload));
            var status = DeviceReader.Wait(write.WriteValueAsync(output.DetachBuffer(), mode), 5000).GetAwaiter().GetResult();
            if (status != GattCommunicationStatus.Success)
                throw new InvalidOperationException("Surge Ultra battery command failed: " + status);
        }
    }

    internal void Close()
    {
        closed = true;
        var current = pending;
        if (current != null) current.Item2.TrySetCanceled();
        Task.Run(() => { lock (gate) Release(); });
    }

    private void Release()
    {
        disconnected = true;
        ready = false;
        if (notify != null) notify.ValueChanged -= OnValueChanged;
        if (link != null) link.ConnectionStatusChanged -= OnConnectionStatusChanged;
        if (service != null) service.Dispose();
        if (link != null) link.Dispose();
        notify = null;
        write = null;
        service = null;
        link = null;
    }

    private static byte Crc(byte[] frame)
    {
        int crc = 0;
        for (int i = 0; i < frame.Length - 1; i++)
        {
            crc ^= frame[i];
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xEB);
        }
        return (byte)crc;
    }

    private static byte[] Encode(byte opcode, byte serial, byte nonce, byte[] payload)
    {
        var frame = new byte[payload.Length + 5];
        frame[0] = opcode;
        frame[1] = (byte)frame.Length;
        frame[2] = serial;
        frame[3] = nonce;
        Array.Copy(payload, 0, frame, 4, payload.Length);
        frame[frame.Length - 1] = Crc(frame);
        int sum = serial + nonce;
        frame[0] ^= (byte)(sum - 154);
        frame[1] ^= (byte)(sum + 155);
        frame[2] = (byte)((serial - 173) ^ nonce);
        frame[3] = (byte)((nonce + 191) ^ 219);
        for (int i = 0; i < payload.Length; i++) frame[i + 4] ^= (byte)(sum - PayloadMask[i]);
        return ApplyMask(frame);
    }

    private static byte[] Decode(byte[] frame)
    {
        int offset = ((frame[3] ^ HeaderMask[3]) & 2) * 10;
        for (int i = 0; i < frame.Length; i++) frame[i] ^= HeaderMask[offset + i];
        byte nonce = (byte)((frame[3] ^ 219) - 191);
        byte serial = (byte)((frame[2] ^ nonce) + 173);
        int sum = serial + nonce;
        frame[0] ^= (byte)(sum - 154);
        frame[1] ^= (byte)(sum + 155);
        frame[2] = serial;
        frame[3] = nonce;
        for (int i = 4; i < frame.Length - 1; i++) frame[i] ^= (byte)(sum - PayloadMask[i - 4]);
        return frame;
    }

    private static byte[] ApplyMask(byte[] frame)
    {
        int offset = (frame[3] & 2) * 10;
        for (int i = 0; i < frame.Length; i++) frame[i] ^= HeaderMask[offset + i];
        return frame;
    }

}
