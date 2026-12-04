using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

public sealed class SystemAudioMixerTests
{
    [Theory]
    [InlineData(-5, 0)]
    [InlineData(0.35, 0.35)]
    [InlineData(2, 1)]
    public void VolumeWritesStayWithinSessionBounds(double requested, float expected)
    {
        var backend = new FakeBackend();
        using var mixer = new SystemAudioMixer(backend);
        var key = mixer.Refresh(null).Sessions[0].Key;

        Assert.True(mixer.SetVolume(key, requested));

        Assert.Equal(expected, mixer.Refresh(null).Sessions[0].Volume);
    }

    [Fact]
    public void GroupingKeepsAppSessionsTogetherAndDistinguishesUnidentifiedProcesses()
    {
        MixerSession MakeSession(string id, string? app, uint pid, bool system = false) =>
            new(new("speakers", id), app, null, pid, system, 0.5f, false);

        var sessions = new[]
        {
            MakeSession("a", "Browser", 42),
            MakeSession("b", "browser", 44),
            MakeSession("c", null, 3),
            MakeSession("d", null, 4),
            MakeSession("e", null, 0, true)
        };

        var groups = SystemAudioMixer.GroupByApp(sessions);

        Assert.Equal(4, groups.Count);
        Assert.Equal(new[] { "a", "b" }, groups[0].Select(s => s.Key.InstanceId));
        Assert.Single(groups[1]);
        Assert.Single(groups[2]);
        Assert.True(Assert.Single(groups[3]).IsSystemSounds);
    }
    [Fact]
    public void MuteAndVolumeAffectOnlyTheSelectedSessionOfAnApp()
    {
        var backend = new FakeBackend();
        using var mixer = new SystemAudioMixer(backend);
        var first = mixer.Refresh(null).Sessions[0];

        Assert.True(mixer.SetMute(first.Key, true));
        Assert.False(mixer.SetVolume(first.Key, double.NaN));
        var refreshed = mixer.Refresh(null);

        Assert.All(refreshed.Sessions, s => Assert.Equal("Browser", s.AppName));
        Assert.True(refreshed.Sessions[0].Muted);
        Assert.False(refreshed.Sessions[1].Muted);
        Assert.Equal(0.5f, refreshed.Sessions[0].Volume);
    }

    [Fact]
    public void RefreshTracksEndpointAndSessionChangesWithoutRetargetingStaleControls()
    {
        var backend = new FakeBackend();
        using var mixer = new SystemAudioMixer(backend);
        var old = mixer.Refresh(null).Sessions[0].Key;
        backend.DefaultDevice = "headphones";

        var refreshed = mixer.Refresh(null);
        Assert.All(refreshed.Sessions, s => Assert.Equal("headphones", s.Key.EndpointId));
        Assert.False(mixer.SetMute(old, true));

        var selected = mixer.Refresh("speakers").Sessions[0].Key;
        backend.SessionIds = ["second"];
        Assert.False(mixer.SetMute(selected, true));
        Assert.Single(mixer.Refresh("speakers").Sessions);
    }

    [Fact]
    public void ClosingReleasesBackendAndRejectsLateOperations()
    {
        var backend = new FakeBackend();
        var mixer = new SystemAudioMixer(backend);
        var key = mixer.Refresh(null).Sessions[0].Key;

        mixer.Dispose();
        mixer.Dispose();

        Assert.Equal(1, backend.CloseCount);
        Assert.False(mixer.SetVolume(key, 0.1));
        Assert.False(mixer.SetMute(key, true));
        Assert.Throws<ObjectDisposedException>(() => mixer.Refresh(null));
    }

    private sealed class FakeBackend : ISystemAudioMixerBackend
    {
        public string DefaultDevice { get; set; } = "speakers";
        public string[] SessionIds { get; set; } = ["first", "second"];
        public int CloseCount { get; private set; }

        private readonly Dictionary<MixerSessionKey, (float Volume, bool Muted)> _states = [];

        public MixerSnapshot Read(string? endpointId)
        {
            string endpoint = endpointId ?? DefaultDevice;
            var sessions = SessionIds.Select(id =>
            {
                var key = new MixerSessionKey(endpoint, id);
                var state = _states.GetValueOrDefault(key, (0.5f, false));
                return new MixerSession(key, "Browser", "Browser", 42, false, state.Item1, state.Item2);
            }).ToArray();
            return new MixerSnapshot(
                [new MixerEndpoint("speakers", "Speakers"), new MixerEndpoint("headphones", "Headphones")],
                endpoint, sessions, MixerReadStatus.Available);
        }

        public bool SetVolume(MixerSessionKey key, float volume) => Change(key, volume, null);
        public bool SetMute(MixerSessionKey key, bool muted) => Change(key, null, muted);

        private bool Change(MixerSessionKey key, float? volume, bool? muted)
        {
            if (!SessionIds.Contains(key.InstanceId)) return false;
            var state = _states.GetValueOrDefault(key, (0.5f, false));
            _states[key] = (volume ?? state.Item1, muted ?? state.Item2);
            return true;
        }

        public void Dispose() => CloseCount++;
    }
}
