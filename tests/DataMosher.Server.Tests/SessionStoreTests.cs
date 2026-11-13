using DataGlitchCore.Core;
using DataMosher.Core;

namespace DataMosher.Server.Tests;

/// <summary>La mémoire des vidéos : pas plus de trois, et leur dossier part avec elles.</summary>
public sealed class SessionStoreTests : IDisposable
{
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private readonly ManualClock _clock = new();
    private readonly MoshSessionStore _store;

    public SessionStoreTests() => _store = new MoshSessionStore(_clock);

    public void Dispose() => _store.Dispose();

    /// <summary>Une session sans vidéo réelle : ni ffmpeg ni AVI, seul compte son dossier.</summary>
    private MoshSession Session()
    {
        var (id, dir) = _store.Reserve();
        var buffer = FileBuffer.FromBytes("a.avi", new byte[64]);
        // aucun de ces tests n'appelle ffmpeg : les chemins n'ont pas à exister
        var runner = new FfmpegRunner("ffmpeg", "ffprobe");
        return new MoshSession(id, dir, "a.avi", buffer, [], Path.Combine(dir, "source.avi"), 200, 25, runner);
    }

    [Fact]
    public void Add_LetsTheLeastRecentlyUsedGo_FolderIncluded()
    {
        var sessions = new List<MoshSession>();
        for (int i = 0; i < MoshSessionStore.MaxSessions; i++)
        {
            sessions.Add(_store.Add(Session()));
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        // la première redevient la plus récente : c'est la deuxième qui doit partir
        Assert.NotNull(_store.Get(sessions[0].Id));
        _clock.Advance(TimeSpan.FromSeconds(1));
        _store.Add(Session());

        Assert.Equal(MoshSessionStore.MaxSessions, _store.Count);
        Assert.NotNull(_store.Get(sessions[0].Id));
        Assert.Null(_store.Get(sessions[1].Id));
        Assert.False(Directory.Exists(sessions[1].Directory));
    }

    [Fact]
    public void MakeRoom_LetsTheLeastRecentlyUsedGoBeforeTheNextImport()
    {
        var sessions = new List<MoshSession>();
        for (int i = 0; i < MoshSessionStore.MaxSessions; i++)
        {
            sessions.Add(_store.Add(Session()));
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.NotNull(_store.Get(sessions[0].Id));

        // la place est faite avant le chargement : une de moins, dossier compris
        Assert.Equal(1, _store.MakeRoom());
        Assert.Equal(MoshSessionStore.MaxSessions - 1, _store.Count);
        Assert.Null(_store.Get(sessions[1].Id));
        Assert.False(Directory.Exists(sessions[1].Directory));

        // la vidéo importée prend la place libérée, sans en chasser une autre
        _store.Add(Session());
        Assert.Equal(MoshSessionStore.MaxSessions, _store.Count);
        Assert.NotNull(_store.Get(sessions[0].Id));
        Assert.NotNull(_store.Get(sessions[2].Id));
    }

    [Fact]
    public void MakeRoom_KeepsEveryVideoWhileThereIsRoom()
    {
        var kept = _store.Add(Session());
        Assert.Equal(0, _store.MakeRoom());
        Assert.NotNull(_store.Get(kept.Id));
        Assert.True(Directory.Exists(kept.Directory));
    }

    [Fact]
    public void Sweep_ForgetsOnlyIdleVideos()
    {
        var idle = _store.Add(Session());
        _clock.Advance(MoshSessionStore.IdleTimeout - TimeSpan.FromMinutes(1));
        var fresh = _store.Add(Session());

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, _store.Sweep());
        Assert.Null(_store.Get(idle.Id));
        Assert.False(Directory.Exists(idle.Directory));
        Assert.NotNull(_store.Get(fresh.Id));
    }

    [Fact]
    public void Dispose_RemovesTheWholeWorkingFolder()
    {
        _store.Add(Session());
        Assert.True(Directory.Exists(_store.Root));
        _store.Dispose();
        Assert.False(Directory.Exists(_store.Root));
    }
}
