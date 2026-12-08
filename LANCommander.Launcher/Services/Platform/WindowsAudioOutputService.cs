using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Platform;

/// <summary>
/// Lists Core Audio render endpoints and sets the default one. Setting the default goes through
/// IPolicyConfig, which is undocumented but is what the Sound control panel itself calls and has been
/// stable since Windows 7. Interop is hand-declared, as in <see cref="WindowsVolumeService"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAudioOutputService(ILogger<WindowsAudioOutputService> logger) : IAudioOutputService
{
    public bool IsSupported => true;
    public bool CanSetDefault => true;

    public IReadOnlyList<AudioOutput> GetOutputs()
    {
        var outputs = new List<AudioOutput>();
        IMMDeviceEnumerator? enumerator = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(MMDeviceEnumeratorClsid)!)!;

            string? defaultId = null;
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Console, out var defaultDevice) == 0 && defaultDevice != null)
            {
                defaultDevice.GetId(out defaultId);
                Marshal.ReleaseComObject(defaultDevice);
            }

            if (enumerator.EnumAudioEndpoints(EDataFlow.Render, DeviceStateActive, out var collection) != 0 || collection == null)
                return outputs;

            try
            {
                collection.GetCount(out var count);

                for (uint i = 0; i < count; i++)
                {
                    if (collection.Item(i, out var device) != 0 || device == null)
                        continue;

                    try
                    {
                        device.GetId(out var id);

                        if (device.OpenPropertyStore(StgmRead, out var store) != 0 || store == null)
                            continue;

                        try
                        {
                            // "Speakers", or whatever the player renamed it to ("Living room TV")
                            var name = ReadString(store, PkeyDeviceDescription);
                            // "NVIDIA High Definition Audio"
                            var adapter = ReadString(store, PkeyDeviceInterfaceFriendlyName);
                            var formFactor = ReadUInt(store, PkeyAudioEndpointFormFactor);

                            outputs.Add(new AudioOutput(
                                id,
                                name ?? ReadString(store, PkeyDeviceFriendlyName) ?? id,
                                adapter ?? string.Empty,
                                formFactor switch
                                {
                                    FormFactorSpeakers or FormFactorLineLevel => AudioOutputKind.Speakers,
                                    FormFactorHeadphones or FormFactorHeadset => AudioOutputKind.Headphones,
                                    FormFactorDigitalAudioDisplayDevice => AudioOutputKind.Display,
                                    _ => AudioOutputKind.Other,
                                },
                                id == defaultId));
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(store);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(device);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(collection);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            logger.LogWarning(ex, "Could not list the audio outputs");
        }
        finally
        {
            if (enumerator != null)
                Marshal.ReleaseComObject(enumerator);
        }

        return outputs.OrderByDescending(o => o.IsDefault).ThenBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public bool SetDefault(string id)
    {
        IPolicyConfig? policy = null;

        try
        {
            policy = (IPolicyConfig)Activator.CreateInstance(Type.GetTypeFromCLSID(PolicyConfigClsid)!)!;

            // The Sound control panel sets all three roles, so a game asking for any of them follows
            foreach (var role in new[] { ERole.Console, ERole.Multimedia, ERole.Communications })
            {
                var result = policy.SetDefaultEndpoint(id, role);

                if (result != 0)
                {
                    logger.LogWarning("Could not make {Endpoint} the default output for {Role}: 0x{Result:X8}", id, role, result);
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            logger.LogWarning(ex, "Could not change the default audio output");
            return false;
        }
        finally
        {
            if (policy != null)
                Marshal.ReleaseComObject(policy);
        }
    }

    private static string? ReadString(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var value) != 0)
            return null;

        try
        {
            return value.ValueType == VtLpwstr ? Marshal.PtrToStringUni(value.Pointer) : null;
        }
        finally
        {
            PropVariantClear(ref value);
        }
    }

    private static uint? ReadUInt(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var value) != 0)
            return null;

        try
        {
            return value.ValueType == VtUi4 ? (uint)value.Pointer.ToInt64() : null;
        }
        finally
        {
            PropVariantClear(ref value);
        }
    }

    private static readonly Guid MMDeviceEnumeratorClsid = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid PolicyConfigClsid = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");

    private const int DeviceStateActive = 0x1;
    private const int StgmRead = 0;
    private const ushort VtLpwstr = 31;
    private const ushort VtUi4 = 19;

    // EndpointFormFactor
    private const uint FormFactorSpeakers = 1;
    private const uint FormFactorLineLevel = 2;
    private const uint FormFactorHeadphones = 3;
    private const uint FormFactorHeadset = 5;
    private const uint FormFactorDigitalAudioDisplayDevice = 9;

    private static readonly PropertyKey PkeyDeviceFriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    private static readonly PropertyKey PkeyDeviceDescription = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 2);
    private static readonly PropertyKey PkeyDeviceInterfaceFriendlyName = new(new Guid("026E516E-B814-414B-83CD-856D6FEF4822"), 2);
    private static readonly PropertyKey PkeyAudioEndpointFormFactor = new(new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"), 0);

    private enum EDataFlow { Render = 0, Capture = 1, All = 2 }

    private enum ERole { Console = 0, Multimedia = 1, Communications = 2 }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid formatId, int propertyId)
    {
        public readonly Guid FormatId = formatId;
        public readonly int PropertyId = propertyId;
    }

    /// <summary>Only the parts of a PROPVARIANT a string or a UI4 needs. Sized for x64.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort ValueType;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IMMDeviceCollection? devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice? endpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? instance);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore? properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    /// <summary>The Windows 7+ IPolicyConfig. Only SetDefaultEndpoint is called; the rest hold vtable order.</summary>
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(IntPtr a, IntPtr b);
        [PreserveSig] int GetDeviceFormat(IntPtr a, int b, IntPtr c);
        [PreserveSig] int ResetDeviceFormat(IntPtr a);
        [PreserveSig] int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
        [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int GetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, ERole role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int visible);
    }
}
