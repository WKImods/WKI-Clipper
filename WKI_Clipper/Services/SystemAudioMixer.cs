using System;
using System.Collections.Generic;
using System.Linq;

namespace WKI_Clipper.Services;

internal readonly record struct MixerSessionKey(string EndpointId, string InstanceId);
internal sealed record MixerEndpoint(string Id, string Name);
internal sealed record MixerSession(MixerSessionKey Key, string? AppName, string? DisplayName, uint ProcessId,
    bool IsSystemSounds, float Volume, bool Muted);

internal enum MixerReadStatus { Available, NoEndpoint, EndpointRemoved, Unavailable }

internal sealed record MixerSnapshot(IReadOnlyList<MixerEndpoint> Endpoints, string? EndpointId,
    IReadOnlyList<MixerSession> Sessions, MixerReadStatus Status);

internal interface ISystemAudioMixerBackend : IDisposable
{
    MixerSnapshot Read(string? endpointId);
    bool SetVolume(MixerSessionKey key, float volume);
    bool SetMute(MixerSessionKey key, bool muted);
}

internal sealed class SystemAudioMixer(ISystemAudioMixerBackend backend) : IDisposable
{
    private HashSet<MixerSessionKey> _currentSessions = [];
    private bool _disposed;

    public MixerSnapshot Refresh(string? endpointId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _currentSessions.Clear();
        var snapshot = backend.Read(endpointId);
        if (snapshot.Status == MixerReadStatus.Available)
            _currentSessions = snapshot.Sessions.Select(session => session.Key).ToHashSet();
        return snapshot;
    }

    public static IReadOnlyList<IReadOnlyList<MixerSession>> GroupByApp(
        IEnumerable<MixerSession> sessions) =>
        sessions.GroupBy(session =>
        {
            if (session.IsSystemSounds) return (true, null, 0u);
            string? name = string.IsNullOrWhiteSpace(session.AppName) ? session.DisplayName : session.AppName;
            return string.IsNullOrWhiteSpace(name)
                ? (false, null, session.ProcessId)
                : (false, name.ToUpperInvariant(), 0u);
        }).Select(group => (IReadOnlyList<MixerSession>)group.ToArray()).ToArray();
    public bool SetVolume(MixerSessionKey key, double volume) =>
        _currentSessions.Contains(key) && double.IsFinite(volume) &&
        backend.SetVolume(key, (float)Math.Clamp(volume, 0, 1));

    public bool SetMute(MixerSessionKey key, bool muted) =>
        _currentSessions.Contains(key) && backend.SetMute(key, muted);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _currentSessions.Clear();
        backend.Dispose();
    }
}
