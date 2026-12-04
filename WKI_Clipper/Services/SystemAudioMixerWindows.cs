using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace WKI_Clipper.Services;

internal sealed class SystemAudioMixerWindows : ISystemAudioMixerBackend
{
    private static readonly Guid DeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private const uint AllClassContexts = 0x17;
    private const int NoDefaultEndpoint = unchecked((int)0x80070490);

    private DeviceEnumerator? _enumerator;
    private bool _followsDefault = true;

    private DeviceEnumerator Enumerator => _enumerator ??=
        (DeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(DeviceEnumeratorClass, throwOnError: true)!)!;

    public MixerSnapshot Read(string? endpointId)
    {
        _followsDefault = endpointId is null;
        IReadOnlyList<MixerEndpoint> endpoints = [];
        try
        {
            endpoints = ReadEndpoints();
            if (endpointId is not null && !endpoints.Any(device => device.Id == endpointId))
                return new(endpoints, null, [], MixerReadStatus.EndpointRemoved);

            var device = OpenDevice(endpointId);
            if (device is null) return new(endpoints, null, [], MixerReadStatus.NoEndpoint);
            try
            {
                Marshal.ThrowExceptionForHR(device.GetId(out string id));
                var sessions = new List<MixerSession>();
                VisitSessions(device, (session, volume, instanceId) =>
                {
                    bool isSystemSounds = session.IsSystemSoundsSession() == 0;
                    session.GetProcessId(out uint pid);
                    string? displayName = session.GetDisplayName(out string value) >= 0 ? value?.Trim() : null;
                    if (displayName?.StartsWith('@') == true) displayName = null;
                    Marshal.ThrowExceptionForHR(volume.GetMasterVolume(out float scalar));
                    Marshal.ThrowExceptionForHR(volume.GetMute(out bool muted));
                    sessions.Add(new(new(id, instanceId), isSystemSounds ? null : GetProcessName(pid),
                        displayName, pid, isSystemSounds, float.IsFinite(scalar) ? Math.Clamp(scalar, 0, 1) : 0, muted));
                    return false;
                });
                return new(endpoints, id, sessions, MixerReadStatus.Available);
            }
            finally { Release(device); }
        }
        catch (COMException)
        {
            // Recover on the next poll if the Windows audio service or endpoint changed.
            Dispose();
            return new(endpoints, null, [], MixerReadStatus.Unavailable);
        }
    }

    public bool SetVolume(MixerSessionKey key, float volume) =>
        ChangeSession(key, control => control.SetMasterVolume(volume, IntPtr.Zero));

    public bool SetMute(MixerSessionKey key, bool muted) =>
        ChangeSession(key, control => control.SetMute(muted, IntPtr.Zero));

    private bool ChangeSession(MixerSessionKey key, Func<SimpleVolume, int> change)
    {
        try
        {
            // If Windows switches its default before the next refresh, reject the old slider.
            var device = OpenDevice(_followsDefault ? null : key.EndpointId);
            if (device is null) return false;
            try
            {
                Marshal.ThrowExceptionForHR(device.GetId(out string id));
                return id == key.EndpointId && VisitSessions(device, (_, volume, instanceId) =>
                    instanceId == key.InstanceId && change(volume) >= 0);
            }
            finally { Release(device); }
        }
        catch (COMException) { return false; }
    }

    private IReadOnlyList<MixerEndpoint> ReadEndpoints()
    {
        Marshal.ThrowExceptionForHR(Enumerator.EnumAudioEndpoints(DataFlow.Render, DeviceState.Active, out var devices));
        try
        {
            Marshal.ThrowExceptionForHR(devices.GetCount(out uint count));
            var endpoints = new List<MixerEndpoint>();
            for (uint index = 0; index < count; index++)
            {
                if (devices.Item(index, out var device) < 0) continue;
                try
                {
                    if (device.GetId(out string id) >= 0)
                        endpoints.Add(new(id, GetFriendlyName(device) ?? id));
                }
                finally { Release(device); }
            }
            return endpoints.OrderBy(endpoint => endpoint.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(endpoint => endpoint.Id, StringComparer.Ordinal).ToArray();
        }
        finally { Release(devices); }
    }

    private Device? OpenDevice(string? id)
    {
        if (id is null)
        {
            int result = Enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var defaultDevice);
            if (result == NoDefaultEndpoint) return null;
            Marshal.ThrowExceptionForHR(result);
            return defaultDevice;
        }

        Marshal.ThrowExceptionForHR(Enumerator.GetDevice(id, out var device));
        try
        {
            Marshal.ThrowExceptionForHR(device.GetState(out DeviceState state));
            if (state == DeviceState.Active) return device;
        }
        catch
        {
            Release(device);
            throw;
        }
        Release(device);
        return null;
    }

    private static string? GetFriendlyName(Device device)
    {
        if (device.OpenPropertyStore(StorageAccessMode.Read, out var store) < 0) return null;
        try
        {
            var key = PropertyKeys.PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out var value) < 0) return null;
            try { return value.DataType == VarEnum.VT_LPWSTR ? value.Value as string : null; }
            finally { PropVariantClear(ref value); }
        }
        finally { Release(store); }
    }

    private static bool VisitSessions(Device device, Func<IAudioSessionControl2, SimpleVolume, string, bool> visit)
    {
        var managerId = typeof(SessionManager).GUID;
        Marshal.ThrowExceptionForHR(device.Activate(ref managerId, AllClassContexts, IntPtr.Zero, out var activated));
        try
        {
            Marshal.ThrowExceptionForHR(((SessionManager)activated).GetSessionEnumerator(out var sessions));
            try
            {
                Marshal.ThrowExceptionForHR(sessions.GetCount(out int count));
                for (int index = 0; index < count; index++)
                {
                    if (sessions.GetSession(index, out var control) < 0) continue;
                    try
                    {
                        if (control is IAudioSessionControl2 session && control is SimpleVolume volume &&
                            session.GetState(out var state) >= 0 && state != AudioSessionState.AudioSessionStateExpired &&
                            session.GetSessionInstanceIdentifier(out string id) >= 0 && !string.IsNullOrEmpty(id) &&
                            visit(session, volume, id))
                            return true;
                    }
                    catch (COMException)
                    {
                        // One process may exit while other playback sessions are still valid.
                    }
                    finally { Release(control); }
                }
                return false;
            }
            finally { Release(sessions); }
        }
        finally { Release(activated); }
    }

    private static string? GetProcessName(uint pid)
    {
        if (pid == 0 || pid > int.MaxValue) return null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_enumerator is null) return;
        Release(_enumerator);
        _enumerator = null;
    }

    private static void Release(object value) => Marshal.ReleaseComObject(value);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    // NAudio's session/device collection wrappers rely on GC for native references.
    // These private interfaces expose the COM acquisitions so each can be released at its call site.
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface DeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(DataFlow flow, DeviceState mask, out DeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(DataFlow flow, Role role, out Device device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out Device device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface DeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out Device device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface Device
    {
        [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr parameters,
            [MarshalAs(UnmanagedType.IUnknown)] out object value);
        [PreserveSig] int OpenPropertyStore(StorageAccessMode mode, out PropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out DeviceState state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface PropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("77aa99a0-1bd6-484f-8bc7-2c654c9a9b6f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface SessionManager
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint streamFlags, out IAudioSessionControl control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint streamFlags, out SimpleVolume volume);
        [PreserveSig] int GetSessionEnumerator(out SessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface SessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl control);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface SimpleVolume
    {
        [PreserveSig] int SetMasterVolume(float value, IntPtr eventContext);
        [PreserveSig] int GetMasterVolume(out float value);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, IntPtr eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }
}
