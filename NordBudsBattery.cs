using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;

internal sealed class EarbudBattery
{
    internal readonly int? Left, Right;
    internal readonly bool LeftCharging, RightCharging;

    internal EarbudBattery(int? left, int? right, bool leftCharging, bool rightCharging)
    {
        Left = left;
        Right = right;
        LeftCharging = leftCharging;
        RightCharging = rightCharging;
    }
}

internal static class NordBudsBattery
{
    internal const string DeviceName = "OnePlus Nord Buds 3r";
    private const int NordBudsChannel = 15;
    // OnePlus/OPPO RFCOMM battery query and component IDs documented by QuickBuds.
    private static readonly Guid[] Services = {
        new Guid("0000079A-D102-11E1-9B23-00025B00A5A5"),
        Guid.Empty, // Direct channel observed on the Nord Buds 3r when resolving the primary UUID.
        new Guid("00001107-D102-11E1-9B23-00025B00A5A5"),
        new Guid("00001101-0000-1000-8000-00805F9B34FB")
    };

    internal static EarbudBattery Read(string id, out string status)
    {
        status = "Invalid Bluetooth address";
        ulong address;
        if (id.Length != 12 || !ulong.TryParse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address))
            return null;
        var failures = new System.Collections.Generic.List<string>();
        for (int index = 0; index < Services.Length; index++)
        {
            Guid service = Services[index];
            int channel = service == Guid.Empty ? NordBudsChannel : 0;
            string endpoint = channel != 0 ? "channel " + channel : service.ToString().Substring(0, 8);
            string stage = "connect";
            string failure;
            try
            {
                using (var socket = new Socket((AddressFamily)32, SocketType.Stream, (ProtocolType)3))
                {
                    var pending = socket.BeginConnect(new BluetoothEndPoint(address, service, channel), null, null);
                    using (var ready = pending.AsyncWaitHandle)
                    {
                        if (!ready.WaitOne(index == 0 ? 5500 : 2500))
                        {
                            failures.Add(endpoint + " connection timed out");
                            continue;
                        }
                        socket.EndConnect(pending);
                    }

                    socket.SendTimeout = 1200;
                    using (var stream = new NetworkStream(socket))
                    {
                        stage = "handshake";
                        WriteQuery(stream, 0x00, 1);
                        ReadReply(stream, socket, 0x00, 1);
                        stage = "battery read";
                        WriteQuery(stream, 0x06, 2);
                        var reply = ReadReply(stream, socket, 0x06, 2);
                        var battery = reply == null ? null : ParseReply(reply);
                        if (battery != null)
                        {
                            status = "Individual earbud readings via " + endpoint;
                            return battery;
                        }
                        failure = "no valid individual battery reply";
                    }
                }
            }
            catch (SocketException error)
            {
                Debug.WriteLine(error);
                failure = error.SocketErrorCode.ToString();
            }
            catch (IOException error)
            {
                Debug.WriteLine(error);
                var socketError = error.InnerException as SocketException;
                failure = socketError == null ? error.Message : socketError.SocketErrorCode.ToString();
            }
            catch (ArgumentException error) { Debug.WriteLine(error); failure = "invalid Bluetooth endpoint"; }
            failures.Add(endpoint + " " + stage + ": " + failure);
        }
        status = "Earbud query in service order: " + string.Join(", ", failures);
        return null;
    }

    private static void WriteQuery(Stream stream, byte command, byte sequence)
    {
        byte[] request = { 0xAA, 7, 0, 0, command, 0x01, sequence, 0, 0 };
        stream.Write(request, 0, request.Length);
    }

    private static byte[] ReadReply(Stream stream, Socket socket, byte command, byte sequence)
    {
        var elapsed = Stopwatch.StartNew();
        for (int frame = 0; frame < 8 && elapsed.ElapsedMilliseconds < 2500; frame++)
        {
            if (ReadByte(stream, socket, elapsed) != 0xAA) continue;
            int length = 0;
            for (int shift = 0; ; shift += 7)
            {
                int part = ReadByte(stream, socket, elapsed);
                length |= (part & 127) << shift;
                if (part < 128) break;
                if (shift == 7) return null;
            }
            if (length < 7 || length > 1024) return null;

            var body = new byte[length];
            int read = 0;
            while (read < length)
            {
                SetReadTimeout(socket, elapsed);
                int received = stream.Read(body, read, length - read);
                if (received == 0) return null;
                read += received;
            }
            if (body[0] == 0 && body[1] == 0 && body[2] == command && body[3] == 0x81 &&
                body[4] == sequence && ((body[6] << 8) | body[5]) == length - 7)
                return body;
        }
        return null;
    }

    private static int ReadByte(Stream stream, Socket socket, Stopwatch elapsed)
    {
        SetReadTimeout(socket, elapsed);
        int value = stream.ReadByte();
        if (value < 0) throw new EndOfStreamException();
        return value;
    }

    private static void SetReadTimeout(Socket socket, Stopwatch elapsed)
    {
        int remaining = 2500 - (int)elapsed.ElapsedMilliseconds;
        if (remaining <= 0) throw new IOException("Earbud reply timed out.");
        socket.ReceiveTimeout = remaining;
    }

    internal static EarbudBattery ParseReply(byte[] body)
    {
        if (body.Length < 8 || body[0] != 0 || body[1] != 0 ||
            ((body[6] << 8) | body[5]) != body.Length - 7) return null;

        // The reply is count/pairs, with an optional leading success status (0).
        int countOffset = 7;
        if ((body.Length & 1) != 0)
        {
            if (body[7] != 0) return null;
            countOffset++;
        }
        int count = body[countOffset];
        if (count > 3 || body.Length != countOffset + 1 + 2 * count) return null;

        int? left = null, right = null;
        bool leftCharging = false, rightCharging = false;
        int seen = 0;
        for (int offset = countOffset + 1; offset < body.Length; offset += 2)
        {
            int component = body[offset];
            if (component < 1 || component > 3 || (seen & (1 << component)) != 0) return null;
            seen |= 1 << component;
            int raw = body[offset + 1];
            int percent = raw & 0x7F;
            if (percent > 100) continue;
            if (component == 1) { left = percent; leftCharging = (raw & 0x80) != 0; }
            if (component == 2) { right = percent; rightCharging = (raw & 0x80) != 0; }
        }
        return left.HasValue || right.HasValue ? new EarbudBattery(left, right, leftCharging, rightCharging) : null;
    }

    private sealed class BluetoothEndPoint : EndPoint
    {
        private readonly ulong address;
        private readonly Guid service;
        private readonly int channel;

        internal BluetoothEndPoint(ulong address, Guid service, int channel)
        {
            this.address = address;
            this.service = service;
            this.channel = channel;
        }

        public override AddressFamily AddressFamily { get { return (AddressFamily)32; } }

        public override SocketAddress Serialize()
        {
            // SOCKADDR_BTH is packed. A zero port asks Windows to resolve the service UUID.
            var result = new SocketAddress(AddressFamily, 30);
            byte[] addressBytes = BitConverter.GetBytes(address);
            byte[] serviceBytes = service.ToByteArray();
            byte[] channelBytes = BitConverter.GetBytes(channel);
            for (int i = 0; i < addressBytes.Length; i++) result[2 + i] = addressBytes[i];
            for (int i = 0; i < serviceBytes.Length; i++) result[10 + i] = serviceBytes[i];
            for (int i = 0; i < channelBytes.Length; i++) result[26 + i] = channelBytes[i];
            return result;
        }

        public override EndPoint Create(SocketAddress socketAddress) { return this; }
    }
}
