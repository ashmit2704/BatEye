using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

internal sealed class AudioOutput
{
    internal readonly string Id, Name, Detail;
    internal readonly AudioOutputIcon Icon;

    internal AudioOutput(string id, string name, string detail, AudioOutputIcon icon)
    {
        Id = id;
        Name = name;
        Detail = detail;
        Icon = icon;
    }
}

internal enum AudioOutputIcon { Speaker, Headphones, Earbuds, Display }

internal static partial class SystemAudio
{
    private const int Render = 0, Console = 0, Multimedia = 1, Active = 1;
    private static readonly PropertyKey FriendlyName = new PropertyKey("A45C254E-DF1C-4EFD-8020-67D146A850E0", 14);
    private static readonly PropertyKey Description = new PropertyKey("A45C254E-DF1C-4EFD-8020-67D146A850E0", 2);
    private static readonly PropertyKey AdapterName = new PropertyKey("026E516E-B814-414B-83CD-856D6FEF4822", 2);
    private static readonly PropertyKey FormFactor = new PropertyKey("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E", 0);

    internal static List<AudioOutput> ReadOutputs(out string defaultId)
    {
        var outputs = new List<AudioOutput>();
        defaultId = null;
        IMMDeviceEnumerator enumerator = null;
        IMMDeviceCollection devices = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            defaultId = ReadDefaultId(enumerator, Console);
            enumerator.EnumAudioEndpoints(Render, Active, out devices);
            uint count;
            devices.GetCount(out count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice device = null;
                IPropertyStore properties = null;
                try
                {
                    devices.Item(i, out device);
                    string id;
                    device.GetId(out id);
                    device.OpenPropertyStore(0, out properties);
                    string fullName = ReadProperty(properties, FriendlyName) as string;
                    string name = ReadProperty(properties, Description) as string;
                    string adapter = ReadProperty(properties, AdapterName) as string;
                    if (string.IsNullOrWhiteSpace(name)) name = fullName;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    // This speaker reports a headphones endpoint to Windows.
                    const string DubstepSpeaker = "Dubstep BL1220";
                    if (string.Equals(adapter, DubstepSpeaker, StringComparison.OrdinalIgnoreCase)) name = adapter;
                    if (string.Equals(name, DubstepSpeaker, StringComparison.OrdinalIgnoreCase))
                    {
                        outputs.Add(new AudioOutput(id, name, "Speakers", AudioOutputIcon.Speaker));
                        continue;
                    }
                    // A generic endpoint description needs the adapter to distinguish it from other outputs.
                    if (string.IsNullOrWhiteSpace(adapter) ||
                        name.IndexOf(adapter, StringComparison.OrdinalIgnoreCase) >= 0)
                        adapter = null;
                    object form = ReadProperty(properties, FormFactor);
                    outputs.Add(new AudioOutput(id, name, adapter, IconFor((fullName ?? name) + " " + adapter,
                        form is uint ? (uint)form : uint.MaxValue)));
                }
                catch (COMException error) { Trace.WriteLine(error); }
                finally
                {
                    Release(properties);
                    Release(device);
                }
            }
        }
        catch (COMException error) { Trace.WriteLine(error); }
        finally
        {
            Release(devices);
            Release(enumerator);
        }
        outputs.Sort((left, right) =>
        {
            int nameOrder = StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name);
            return nameOrder != 0 ? nameOrder : StringComparer.CurrentCultureIgnoreCase.Compare(left.Detail, right.Detail);
        });
        return outputs;
    }

    internal static bool SetOutput(string id)
    {
        IMMDeviceEnumerator enumerator = null;
        IMMDevice device = null;
        object policyObject = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            enumerator.GetDevice(id, out device);
            uint state;
            device.GetState(out state);
            if (state != Active) return false;
            policyObject = new PolicyConfigClient();
            var policy = (IPolicyConfig)policyObject;
            // Set the usual playback roles and preserve the separately configured communications role.
            string previousMedia = ReadDefaultId(enumerator, Multimedia);
            policy.SetDefaultEndpoint(id, Multimedia);
            try { policy.SetDefaultEndpoint(id, Console); }
            catch (COMException)
            {
                if (previousMedia != null && previousMedia != id && ReadDefaultId(enumerator, Multimedia) == id)
                {
                    try { policy.SetDefaultEndpoint(previousMedia, Multimedia); }
                    catch (COMException error) { Trace.WriteLine(error); }
                }
                throw;
            }
            return true;
        }
        catch (COMException error) { Trace.WriteLine(error); }
        catch (InvalidCastException error) { Trace.WriteLine(error); }
        finally
        {
            Release(policyObject);
            Release(device);
            Release(enumerator);
        }
        return false;
    }

    private static string ReadDefaultId(IMMDeviceEnumerator enumerator, int role)
    {
        IMMDevice device = null;
        try
        {
            enumerator.GetDefaultAudioEndpoint(Render, role, out device);
            string id;
            device.GetId(out id);
            return id;
        }
        catch (COMException error)
        {
            Trace.WriteLine(error);
            return null;
        }
        finally { Release(device); }
    }

    private static object ReadProperty(IPropertyStore properties, PropertyKey key)
    {
        PropVariant value = new PropVariant();
        try
        {
            properties.GetValue(ref key, out value);
            if (value.Type == (ushort)VarEnum.VT_LPWSTR) return Marshal.PtrToStringUni(value.Pointer);
            if (value.Type == (ushort)VarEnum.VT_UI4) return value.Number;
            return null;
        }
        catch (COMException error)
        {
            Trace.WriteLine(error);
            return null;
        }
        finally { PropVariantClear(ref value); }
    }

    private static AudioOutputIcon IconFor(string name, uint formFactor)
    {
        const uint Headphones = 3, Headset = 5, DigitalAudioDisplayDevice = 9;
        if (formFactor == DigitalAudioDisplayDevice) return AudioOutputIcon.Display;
        if (name.IndexOf("buds", StringComparison.OrdinalIgnoreCase) >= 0)
            return AudioOutputIcon.Earbuds;
        if (formFactor == Headphones || formFactor == Headset) return AudioOutputIcon.Headphones;
        return AudioOutputIcon.Speaker;
    }

    private static void Release(object instance)
    {
        if (instance != null) Marshal.ReleaseComObject(instance);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        internal Guid Format;
        internal uint Id;

        internal PropertyKey(string format, uint id) { Format = new Guid(format); Id = id; }
    }

    // BatEye builds for x64, where PROPVARIANT is 24 bytes.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(8)] internal IntPtr Pointer;
        [FieldOffset(8)] internal uint Number;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClient { }

    // Windows does not publish a setter in MMDevice. These unused slots keep the policy method at its COM index.
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        void GetMixFormat();
        void GetDeviceFormat();
        void ResetDeviceFormat();
        void SetDeviceFormat();
        void GetProcessingPeriod();
        void SetProcessingPeriod();
        void GetShareMode();
        void SetShareMode();
        void GetPropertyValue();
        void SetPropertyValue();
        void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    }
}
