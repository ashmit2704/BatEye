using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

internal sealed class DesktopFrameRate : IDisposable
{
    private const int NotFound = unchecked((int)0x887A0002), WaitTimeout = unchecked((int)0x887A0027);
    private readonly Queue<FrameUpdate> updates = new Queue<FrameUpdate>();
    private volatile bool ready, disposed;
    private long finishedAt;
    internal readonly string Display;
    internal bool ShouldRetry
    {
        get
        {
            long finished = Interlocked.Read(ref finishedAt);
            return finished != 0 && Stopwatch.GetTimestamp() - finished > 3 * Stopwatch.Frequency;
        }
    }

    internal DesktopFrameRate(string display)
    {
        Display = display;
        Task.Run((Action)Capture);
    }

    internal int? Sample()
    {
        if (!ready) return null;
        lock (updates)
        {
            Trim(Stopwatch.GetTimestamp());
            int frames = 0;
            foreach (var update in updates) frames += update.Frames;
            return frames;
        }
    }

    public void Dispose() { disposed = true; }

    private void Capture()
    {
        IntPtr factory = IntPtr.Zero;
        try
        {
            var factoryId = new Guid("770AAE78-F26F-4DBA-A829-253C83D1B387");
            Marshal.ThrowExceptionForHR(CreateDXGIFactory1(ref factoryId, out factory));
            var enumAdapters = Method<Enumerate>(factory, 12);
            for (uint i = 0; !disposed; i++)
            {
                IntPtr adapter;
                int result = enumAdapters(factory, i, out adapter);
                if (result == NotFound) break;
                Marshal.ThrowExceptionForHR(result);
                try { if (TryCaptureDisplay(adapter)) break; }
                finally { Marshal.Release(adapter); }
            }
        }
        catch (COMException error) { Debug.WriteLine(error); }
        catch (UnauthorizedAccessException error) { Debug.WriteLine(error); }
        finally
        {
            ready = false;
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            Interlocked.Exchange(ref finishedAt, Stopwatch.GetTimestamp());
        }
    }

    private bool TryCaptureDisplay(IntPtr adapter)
    {
        var enumOutputs = Method<Enumerate>(adapter, 7);
        for (uint i = 0; !disposed; i++)
        {
            IntPtr output;
            int result = enumOutputs(adapter, i, out output);
            if (result == NotFound) break;
            Marshal.ThrowExceptionForHR(result);
            try
            {
                OutputDescription description;
                Marshal.ThrowExceptionForHR(Method<DescribeOutput>(output, 7)(output, out description));
                if (description.Attached != 0 && string.Equals(Display, description.Name, StringComparison.OrdinalIgnoreCase))
                {
                    CaptureOutput(adapter, output);
                    return true;
                }
            }
            finally { Marshal.Release(output); }
        }
        return false;
    }

    private void CaptureOutput(IntPtr adapter, IntPtr output)
    {
        IntPtr output1 = IntPtr.Zero, device = IntPtr.Zero, duplication = IntPtr.Zero;
        try
        {
            var outputId = new Guid("00CDDEA8-939B-4B83-A340-A685226666CC");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(output, ref outputId, out output1));
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, 7,
                out device, IntPtr.Zero, IntPtr.Zero));
            Marshal.ThrowExceptionForHR(Method<Duplicate>(output1, 22)(output1, device, out duplication));
            ReadFrameUpdates(duplication);
        }
        finally
        {
            if (duplication != IntPtr.Zero) Marshal.Release(duplication);
            if (device != IntPtr.Zero) Marshal.Release(device);
            if (output1 != IntPtr.Zero) Marshal.Release(output1);
        }
    }

    private void ReadFrameUpdates(IntPtr duplication)
    {
        var acquire = Method<AcquireFrame>(duplication, 8);
        var release = Method<ReleaseFrame>(duplication, 14);
        long started = Stopwatch.GetTimestamp();
        bool seenDesktop = false;
        while (!disposed)
        {
            FrameInfo info;
            IntPtr resource;
            int result = acquire(duplication, 120, out info, out resource);
            if (result != WaitTimeout)
            {
                Marshal.ThrowExceptionForHR(result);
                Marshal.Release(resource);
                Marshal.ThrowExceptionForHR(release(duplication));
                if (info.LastPresent != 0 && info.AccumulatedFrames != 0)
                {
                    if (seenDesktop)
                    {
                        lock (updates)
                        {
                            Trim((long)info.LastPresent);
                            updates.Enqueue(new FrameUpdate((long)info.LastPresent, (int)info.AccumulatedFrames));
                        }
                    }
                    seenDesktop = true;
                }
            }
            ready = Stopwatch.GetTimestamp() - started >= Stopwatch.Frequency;
        }
    }

    private void Trim(long now)
    {
        long cutoff = now - Stopwatch.Frequency;
        while (updates.Count > 0 && updates.Peek().At < cutoff) updates.Dequeue();
    }

    // COM method slots are fixed by the IDXGI interface definitions.
    private static T Method<T>(IntPtr instance, int slot) where T : class
    {
        IntPtr address = Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(address, typeof(T));
    }

    private struct FrameUpdate
    {
        internal readonly long At;
        internal readonly int Frames;
        internal FrameUpdate(long at, int frames) { At = at; Frames = frames; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OutputDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
        internal int Left, Top, Right, Bottom, Attached, Rotation;
        internal IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameInfo
    {
        internal long LastPresent, LastMouseUpdate;
        internal uint AccumulatedFrames, RectsCoalesced, ProtectedContentMaskedOut, PointerX, PointerY,
            PointerVisible, TotalMetadataBufferSize, PointerShapeBufferSize;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Enumerate(IntPtr instance, uint index, out IntPtr item);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DescribeOutput(IntPtr output, out OutputDescription description);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Duplicate(IntPtr output, IntPtr device, out IntPtr duplication);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AcquireFrame(IntPtr duplication, uint timeout, out FrameInfo info, out IntPtr resource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReleaseFrame(IntPtr duplication);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
        IntPtr levels, uint levelCount, uint sdkVersion, out IntPtr device, IntPtr level, IntPtr context);
}
