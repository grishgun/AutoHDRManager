using AutoHDRManager.Core;
using Xunit;

namespace AutoHDRManager.Tests;

public sealed class VideoTests
{
    private sealed class Hdr : IHdrController
    {
        public bool Enabled, Missing, FailWrite;
        public List<bool> Writes = [];
        public Display Display => new("screen", "test", true, Enabled, Enabled, true, 0) { Fingerprint = "edid" };
        public Task<IReadOnlyList<Display>> GetDisplaysAsync(CancellationToken token = default) => Task.FromResult<IReadOnlyList<Display>>(Missing ? [] : [Display]);
        public Task<Display> ReadAsync(string id, CancellationToken token = default) => Missing ? throw new IOException("disconnected") : Task.FromResult(Display);
        public Task SetAsync(string id, bool enabled, CancellationToken token = default) { if (FailWrite) throw new IOException("write"); Enabled = enabled; Writes.Add(enabled); return Task.CompletedTask; }
    }
    private sealed class Journal : ISessionRepository { public Session? Value; public Session? Load() => Value; public void Save(Session value) => Value = value; public void Clear() => Value = null; }
    private sealed class Sink : IEventLog, INotificationService { public List<string> Events = []; public void Write(string name, object? details = null) => Events.Add(name); public void Show(string title, string message) { } }
    private sealed class Monitor : IGameProcessMonitor { public IReadOnlyList<GameProcess> Values = []; public Task<IReadOnlyList<GameProcess>> SnapshotAsync(CancellationToken token = default) => Task.FromResult(Values); }
    private sealed class Probe : IVideoProbe { public VideoKind Kind = VideoKind.Hdr10; public bool Fail; public int Calls; public Task<VideoMetadata> ReadAsync(string path, CancellationToken token) { Calls++; return Fail ? throw new IOException("probe") : Task.FromResult(new VideoMetadata(Kind, "test")); } }
    private sealed class Player : IVideoPlayer
    {
        public bool Missing, Fail; public int Starts; public Action? OnStart; public List<Child> Children = [];
        public string? Find(string? configuredPath) => Missing ? null : "vlc.exe";
        public IVideoProcess Start(string executable, string path) { Starts++; if (Fail) throw new VideoPlayerStartException(new IOException()); OnStart?.Invoke(); var child = new Child(Starts); Children.Add(child); return child; }
    }
    private sealed class Child(int id) : IVideoProcess
    {
        public ProcessIdentity Identity => new(id, id);
        public bool HasExited { get; set; }
        public bool Disposed;
        public Func<bool, CancellationToken, Task>? OnPrepare;
        public Action? OnReplace;
        public List<string> Replacements = [];
        public int Attempts;
        public async Task PrepareReplacementAsync(bool resetOutput, CancellationToken token)
        {
            if (OnPrepare != null) await OnPrepare(resetOutput, token);
            if (HasExited || Disposed) throw new VideoPlayerStartException(new IOException("Receiver exited"));
        }
        public void Replace(string path)
        {
            Attempts++;
            if (HasExited || Disposed) throw new VideoPlayerStartException(new IOException("Stale receiver"));
            OnReplace?.Invoke();
            Replacements.Add(path);
        }
        public void Dispose() => Disposed = true;
    }
    private sealed class Rig
    {
        public Hdr Hdr = new(); public Journal Journal = new(); public Sink Log = new(); public Monitor Monitor = new(); public Probe Probe = new(); public Player Player = new();
        public Settings Settings = new() { SmartVideoHdr = true, RestoreDelaySeconds = 0, EnableDelaySeconds = 0 };
        public HdrEngine Engine; public VideoLaunchService Video; public Game Game = new() { ExecutablePath = Path.GetFullPath("game.exe") };
        public bool Waited;
        public Rig(Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            Engine = new(Hdr, Journal, Log, Log, Settings);
            Video = new(Engine, Monitor, () => [Game], Settings, Probe, Player, Log, Log, delay ?? ((span, _) => { Assert.Equal(TimeSpan.FromSeconds(1), span); Assert.True(Hdr.Enabled); Waited = true; return Task.CompletedTask; }));
        }
        public Task Open(string name = "movie.mkv") => Video.OpenAsync(Path.GetFullPath(name));
        public Task Tick(DateTimeOffset? now = null) => Engine.TickAsync(Monitor.Values, [Game], now ?? DateTimeOffset.UtcNow);
        public async Task Close() { Player.Children[^1].HasExited = true; await Tick(); await Video.ReapAsync(); }
    }
    [Theory][InlineData(VideoKind.Hdr10)][InlineData(VideoKind.Hlg)]
    public async Task HdrVideoConfirmsWaitsLaunchesAndRestores(VideoKind kind)
    {
        var r = new Rig(); r.Probe.Kind = kind; r.Player.OnStart = () => { Assert.True(r.Waited); Assert.True(r.Hdr.Enabled); };
        await r.Open(); Assert.True(r.Engine.HasSession); await r.Tick(); Assert.Single(r.Hdr.Writes);
        await r.Close(); Assert.Equal(new[] { true, false }, r.Hdr.Writes); Assert.Null(r.Journal.Value);
    }
    [Theory][InlineData(VideoKind.Sdr)][InlineData(VideoKind.Unknown)][InlineData(VideoKind.UnsupportedDolbyVision)]
    public async Task NonHdrOrUncertainMetadataLaunchesWithoutWrites(VideoKind kind) { var r = new Rig(); r.Probe.Kind = kind; await r.Open(); await r.Close(); Assert.Empty(r.Hdr.Writes); Assert.Equal(1, r.Player.Starts); Assert.False(r.Waited); }
    [Fact] public async Task OriginalOnStaysOn() { var r = new Rig(); r.Hdr.Enabled = true; await r.Open(); await r.Close(); Assert.True(r.Hdr.Enabled); Assert.Empty(r.Hdr.Writes); }
    [Fact] public async Task ManualChangeRetainsPriority() { var r = new Rig(); await r.Open(); r.Hdr.Enabled = false; await r.Tick(); r.Hdr.Enabled = true; await r.Close(); Assert.True(r.Hdr.Enabled); Assert.Single(r.Hdr.Writes); }
    [Fact] public async Task ProbeErrorStillOpens() { var r = new Rig(); r.Probe.Fail = true; await r.Open(); Assert.Equal(1, r.Player.Starts); Assert.Empty(r.Hdr.Writes); }
    [Fact] public async Task VlcMissingDoesNotTouchHdr() { var r = new Rig(); r.Player.Missing = true; var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => r.Open()); Assert.Equal("VideoVlcMissing", ex.Message); Assert.Empty(r.Hdr.Writes); Assert.Equal(0, r.Probe.Calls); }
    [Fact] public async Task PlayerFailureRestoresAndIsNotRetried() { var r = new Rig(); r.Player.Fail = true; await Assert.ThrowsAsync<VideoPlayerStartException>(() => r.Open()); Assert.Equal(1, r.Player.Starts); Assert.Equal(new[] { true, false }, r.Hdr.Writes); Assert.Null(r.Journal.Value); }
    [Fact] public async Task HdrFailureStillOpensOnce() { var r = new Rig(); r.Hdr.FailWrite = true; await r.Open(); Assert.Equal(1, r.Player.Starts); Assert.Contains("VideoHdrFallback", r.Log.Events); }
    [Fact] public async Task FastDoubleOpenStartsOneProcess() { var r = new Rig(); await Task.WhenAll(r.Open(), r.Open()); Assert.Equal(1, r.Player.Starts); await r.Close(); Assert.False(r.Hdr.Enabled); }
    [Fact] public async Task ReopenAfterCloseStartsNewSession() { var r = new Rig(); await r.Open(); await r.Close(); await r.Open(); await r.Close(); Assert.Equal(new[] { true, false, true, false }, r.Hdr.Writes); }
    [Fact] public async Task SecondHdrMovieKeepsTheOriginalProcessAndSessionUntilRealExit()
    {
        var r = new Rig(); await r.Open();
        var child = Assert.Single(r.Player.Children);
        var session = r.Journal.Value!.Id;
        r.Probe.Kind = VideoKind.Hlg;
        await r.Open("second.mp4");
        await r.Tick(); await r.Video.ReapAsync();
        Assert.Equal(1, r.Player.Starts);
        Assert.Equal(Path.GetFullPath("second.mp4"), Assert.Single(child.Replacements));
        Assert.Equal(session, r.Journal.Value!.Id);
        Assert.Equal(child.Identity, Assert.Single(r.Journal.Value.Processes));
        Assert.False(child.Disposed); Assert.Equal(new[] { true }, r.Hdr.Writes);
        await r.Close();
        Assert.True(child.Disposed); Assert.Null(r.Journal.Value); Assert.Equal(new[] { true, false }, r.Hdr.Writes);
    }
    [Fact] public async Task HdrToSdrWaitsForOutputStopThenRestoresBeforeReplacement()
    {
        var r = new Rig(); await r.Open();
        var child = Assert.Single(r.Player.Children);
        var preparing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? enabledAtDispatch = null;
        child.OnPrepare = (reset, token) => { preparing.TrySetResult(reset); return stopped.Task.WaitAsync(token); };
        child.OnReplace = () => enabledAtDispatch = r.Hdr.Enabled;
        r.Probe.Kind = VideoKind.Sdr;
        var change = r.Open("sdr.mp4");
        Assert.True(await preparing.Task.WaitAsync(TimeSpan.FromSeconds(5))); Assert.False(change.IsCompleted);
        Assert.True(r.Hdr.Enabled); Assert.Empty(child.Replacements);
        stopped.SetResult(); await change;
        Assert.False(enabledAtDispatch); Assert.Null(r.Journal.Value);
        Assert.Equal(Path.GetFullPath("sdr.mp4"), Assert.Single(child.Replacements));
        Assert.Equal(1, r.Player.Starts); Assert.False(child.Disposed);
        await r.Close(); Assert.Equal(new[] { true, false }, r.Hdr.Writes);
    }
    [Fact] public async Task SdrToHdrConfirmsAndSettlesBeforeSendingTheFileToTheSameProcess()
    {
        var r = new Rig(); r.Probe.Kind = VideoKind.Sdr; await r.Open("first.mp4");
        var child = Assert.Single(r.Player.Children);
        bool resetRequested = false; bool readyAtDispatch = false;
        child.OnPrepare = (reset, _) => { resetRequested = reset; return Task.CompletedTask; };
        child.OnReplace = () => readyAtDispatch = resetRequested && r.Waited && r.Hdr.Enabled &&
            r.Log.Events.Contains("VideoHdrConfirmed");
        r.Probe.Kind = VideoKind.Hdr10; await r.Open();
        Assert.True(readyAtDispatch); Assert.Single(child.Replacements); Assert.Equal(1, r.Player.Starts);
        Assert.Equal(child.Identity, Assert.Single(r.Journal.Value!.Processes));
        await r.Close(); Assert.Equal(new[] { true, false }, r.Hdr.Writes);
    }
    [Fact] public async Task RapidOpensWaitForTheFirstHandoffAndIgnoreOnlyTheCurrentDuplicate()
    {
        var r = new Rig(); await r.Open();
        var child = Assert.Single(r.Player.Children);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int preparing = 0;
        child.OnPrepare = (_, token) => { preparing++; started.TrySetResult(); return ready.Task.WaitAsync(token); };
        var second = r.Open("second.mp4");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var duplicate = r.Open("second.mp4");
        var third = r.Open("third.mkv");
        await r.Video.ReapAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, preparing); Assert.Empty(child.Replacements); Assert.False(child.Disposed);
        ready.SetResult(); await Task.WhenAll(second, duplicate, third);
        await r.Open("third.mkv");
        Assert.Equal(new[] { Path.GetFullPath("second.mp4"), Path.GetFullPath("third.mkv") }, child.Replacements);
        Assert.Equal(1, r.Player.Starts); Assert.Equal(new[] { true }, r.Hdr.Writes);
        await r.Close(); Assert.False(r.Hdr.Enabled);
    }
    [Fact] public async Task AlreadyExitedOwnerIsReapedEvenForTheSameFile()
    {
        var r = new Rig(); await r.Open();
        var old = Assert.Single(r.Player.Children); old.HasExited = true;
        await r.Open();
        Assert.True(old.Disposed); Assert.Equal(0, old.Attempts); Assert.Equal(2, r.Player.Starts);
        Assert.Equal(r.Player.Children[^1].Identity, Assert.Single(r.Journal.Value!.Processes));
        await r.Close(); Assert.False(r.Hdr.Enabled);
    }
    [Fact] public async Task ExitDuringPreparationDoesNotDispatchToStaleOwnerOrLeakItsDemand()
    {
        var r = new Rig(); await r.Open();
        var old = Assert.Single(r.Player.Children);
        old.OnPrepare = (_, _) => { old.HasExited = true; return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<IOException>(() => r.Open("second.mp4"));
        Assert.Equal(0, old.Attempts); Assert.Equal(1, r.Player.Starts);
        await r.Video.ReapAsync(); Assert.True(old.Disposed); Assert.False(r.Hdr.Enabled);
        await r.Open("second.mp4"); Assert.Equal(2, r.Player.Starts); await r.Close(); Assert.False(r.Hdr.Enabled);
    }
    [Fact] public async Task AmbiguousReceiverDoesNotStartAnotherVlcOrReleaseTheCurrentMovie()
    {
        var r = new Rig(); await r.Open();
        var child = Assert.Single(r.Player.Children);
        child.OnPrepare = (_, _) => throw new VideoPlayerStartException(new IOException("Ambiguous receiver"));
        r.Probe.Kind = VideoKind.Sdr;
        await Assert.ThrowsAnyAsync<IOException>(() => r.Open("second.mp4"));
        await r.Tick(); await r.Video.ReapAsync();
        Assert.Equal(1, r.Player.Starts); Assert.Equal(0, child.Attempts);
        Assert.False(child.Disposed); Assert.Equal(new[] { true }, r.Hdr.Writes);
        await r.Close(); Assert.False(r.Hdr.Enabled);
    }
    [Theory][InlineData(VideoKind.Hdr10)][InlineData(VideoKind.Sdr)]
    public async Task FailedDispatchIsNeverRetriedAndCannotLeakOrPrematurelyDropHdr(VideoKind next)
    {
        var r = new Rig(); await r.Open();
        var child = Assert.Single(r.Player.Children);
        child.OnReplace = () => throw new VideoPlayerStartException(new IOException("Handoff failed"));
        r.Probe.Kind = next;
        await Assert.ThrowsAnyAsync<IOException>(() => r.Open("second.mp4"));
        await r.Tick(); await r.Video.ReapAsync();
        Assert.Equal(1, r.Player.Starts); Assert.Equal(1, child.Attempts); Assert.Empty(child.Replacements);
        Assert.Equal(next == VideoKind.Hdr10, r.Hdr.Enabled);
        await r.Close(); Assert.Equal(new[] { true, false }, r.Hdr.Writes); Assert.Null(r.Journal.Value);
    }
    [Fact] public async Task CancelledReplacementBeforeStopPreservesTheCurrentMovie()
    {
        var r = new Rig(); await r.Open();
        using var cts = new CancellationTokenSource();
        var child = Assert.Single(r.Player.Children);
        child.OnPrepare = (_, token) => { cts.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; };
        r.Probe.Kind = VideoKind.Sdr;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.Video.OpenAsync(Path.GetFullPath("next.mp4"), cts.Token));
        Assert.Equal(0, child.Attempts); Assert.Equal(1, r.Player.Starts); Assert.True(r.Hdr.Enabled);
        await r.Close(); Assert.False(r.Hdr.Enabled);
    }
    [Fact] public async Task FailedSdrToHdrDispatchReleasesOnlyTheNewDemand()
    {
        var r = new Rig(); r.Probe.Kind = VideoKind.Sdr; await r.Open();
        var child = Assert.Single(r.Player.Children);
        child.OnReplace = () => throw new VideoPlayerStartException(new IOException("Receiver lost"));
        r.Probe.Kind = VideoKind.Hdr10;
        await Assert.ThrowsAnyAsync<IOException>(() => r.Open("second.mp4"));
        await r.Tick();
        Assert.Equal(1, child.Attempts); Assert.Equal(1, r.Player.Starts);
        Assert.Equal(new[] { true, false }, r.Hdr.Writes); Assert.Null(r.Journal.Value);
        await r.Close(); Assert.False(r.Hdr.Enabled);
    }
    [Fact] public async Task InitiallyEnabledHdrStaysOnThroughBothKindsOfSwitch()
    {
        var r = new Rig(); r.Hdr.Enabled = true; await r.Open();
        r.Probe.Kind = VideoKind.Sdr; await r.Open("sdr.mp4");
        r.Probe.Kind = VideoKind.Hdr10; await r.Open("hdr.mkv");
        await r.Close();
        Assert.Equal(2, Assert.Single(r.Player.Children).Replacements.Count);
        Assert.True(r.Hdr.Enabled); Assert.Empty(r.Hdr.Writes);
    }
    [Fact] public async Task ManualOverrideSurvivesAnHdrMovieChange()
    {
        var r = new Rig(); await r.Open(); r.Hdr.Enabled = false; await r.Tick();
        Assert.True(r.Engine.ManualOverride); await r.Open("second.mp4");
        Assert.Single(Assert.Single(r.Player.Children).Replacements);
        Assert.False(r.Hdr.Enabled); await r.Close(); Assert.Equal(new[] { true }, r.Hdr.Writes);
    }
    [Fact] public async Task ManualOverrideDuringStabilizationSurvivesFallbackAndFurtherMovies()
    {
        Rig? r = null;
        r = new Rig((_, _) => { r!.Hdr.Enabled = false; return Task.CompletedTask; });
        r.Probe.Kind = VideoKind.Sdr; await r.Open("first.mp4");
        r.Probe.Kind = VideoKind.Hdr10; await r.Open("second.mkv");
        Assert.Contains("VideoHdrFallback", r.Log.Events);
        await r.Open("third.mkv");
        Assert.Equal(2, Assert.Single(r.Player.Children).Replacements.Count);
        await r.Close();
        Assert.Equal(new[] { true }, r.Hdr.Writes);
        Assert.False(r.Hdr.Enabled);
    }
    [Fact] public async Task GameKeepsHdrWhenTheNextMovieIsSdr()
    {
        var r = new Rig(); await r.Open();
        r.Monitor.Values = [new(new(99, 100), r.Game.ExecutablePath, "game")];
        r.Probe.Kind = VideoKind.Sdr; await r.Open("second.mp4");
        Assert.Single(Assert.Single(r.Player.Children).Replacements); Assert.True(r.Hdr.Enabled);
        r.Monitor.Values = []; await r.Tick(); Assert.False(r.Hdr.Enabled);
        await r.Close(); Assert.Equal(new[] { true, false }, r.Hdr.Writes);
    }
    [Fact] public async Task ReconnectedDisplayRestoresTheOriginalStateAfterAnotherHdrMovie()
    {
        var r = new Rig(); await r.Open();
        var now = DateTimeOffset.UtcNow; r.Hdr.Missing = true; await r.Tick(now);
        r.Hdr.Missing = false; await r.Tick(now.AddSeconds(6)); await r.Tick(now.AddSeconds(7));
        Assert.Contains("DisplayReconnected", r.Log.Events); await r.Open("second.mp4");
        Assert.Single(Assert.Single(r.Player.Children).Replacements);
        Assert.False(r.Journal.Value!.Original); Assert.Equal(new[] { true }, r.Hdr.Writes);
        await r.Close(); Assert.Equal(new[] { true, false }, r.Hdr.Writes);
    }
    [Fact] public async Task UnrelatedExistingVlcDoesNotOwnOrBlockSession() { var r = new Rig(); r.Monitor.Values = [new(new(900, 800), Path.GetFullPath("vlc.exe"), "vlc")]; await r.Open(); await r.Close(); Assert.Equal(new[] { true, false }, r.Hdr.Writes); Assert.Equal(1, r.Player.Starts); }
    [Fact] public async Task VideoExitCannotRestoreWhileGameIsRunning()
    {
        var r = new Rig(); await r.Open(); r.Monitor.Values = [new(new(99, 100), r.Game.ExecutablePath, "game")]; await r.Tick(); await r.Close(); Assert.True(r.Hdr.Enabled);
        r.Monitor.Values = []; await r.Tick(); Assert.Equal(new[] { true, false }, r.Hdr.Writes);
    }
    [Fact] public async Task GameExitCannotRestoreWhileVideoIsRunning()
    {
        var r = new Rig(); r.Monitor.Values = [new(new(99, 100), r.Game.ExecutablePath, "game")]; await r.Tick(); await r.Open(); r.Monitor.Values = []; await r.Tick(); Assert.True(r.Hdr.Enabled); await r.Close(); Assert.Equal(new[] { true, false }, r.Hdr.Writes);
    }
    [Fact] public async Task CancelGameLaunchCannotReleaseVideoDemand() { var r = new Rig(); await r.Open(); await r.Engine.CancelLaunchAsync(); Assert.True(r.Hdr.Enabled); await r.Close(); Assert.False(r.Hdr.Enabled); }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task MonitorReconnectDuringOrAfterVideoUsesExistingRecovery(bool closeWhileMissing)
    {
        var r = new Rig(); await r.Open(); r.Hdr.Missing = true; var now = DateTimeOffset.UtcNow; await r.Tick(now);
        if (closeWhileMissing) await r.Close();
        Assert.False(r.Engine.ManualOverride); Assert.False(r.Journal.Value!.Original);
        r.Hdr.Missing = false; await r.Tick(now.AddSeconds(6)); await r.Tick(now.AddSeconds(7));
        if (!closeWhileMissing) await r.Close();
        Assert.Equal(new[] { true, false }, r.Hdr.Writes); Assert.Null(r.Journal.Value);
    }
    [Fact] public async Task DisabledByDefaultAndPassthrough() { Assert.False(new Settings().SmartVideoHdr); var r = new Rig(); r.Settings.SmartVideoHdr = false; await r.Open(); await r.Close(); Assert.Empty(r.Hdr.Writes); Assert.Equal(0, r.Probe.Calls); }
    [Fact] public async Task DisablingFeatureDoesNotAbandonExistingVideoSession() { var r = new Rig(); await r.Open(); r.Settings.SmartVideoHdr = false; await r.Tick(); Assert.True(r.Hdr.Enabled); await r.Close(); Assert.False(r.Hdr.Enabled); }
    [Fact] public async Task PauseDuringPreparationFallsBackWithoutBlockingMovie()
    {
        Rig? r = null; r = new Rig((_, _) => { r!.Settings.Monitoring = false; return Task.CompletedTask; });
        await r.Open(); Assert.Equal(1, r.Player.Starts); Assert.Equal(new[] { true, false }, r.Hdr.Writes);
    }
    [Fact] public async Task CancellationBeforeDispatchReleasesDemand()
    {
        using var cts = new CancellationTokenSource(); var r = new Rig((_, token) => { cts.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.Video.OpenAsync(Path.GetFullPath("movie.mkv"), cts.Token));
        Assert.Equal(0, r.Player.Starts); Assert.Equal(new[] { true, false }, r.Hdr.Writes);
    }
    [Theory]
    [InlineData("PQ", "BT.2020", "10", "", "", VideoKind.Hdr10)]
    [InlineData("HLG", "BT.2020", "10", "", "", VideoKind.Hlg)]
    [InlineData("BT.709", "BT.709", "8", "", "", VideoKind.Sdr)]
    [InlineData("", "", "", "", "", VideoKind.Unknown)]
    [InlineData("PQ", "BT.709", "10", "", "", VideoKind.Unknown)]
    [InlineData("PQ", "BT.2020", "8", "", "", VideoKind.Unknown)]
    [InlineData("PQ", "BT.2020", "10", "Dolby Vision", "", VideoKind.UnsupportedDolbyVision)]
    [InlineData("PQ", "BT.2020", "10", "Dolby Vision", "HDR10", VideoKind.Hdr10)]
    [InlineData("PQ / BT.709", "BT.2020", "10", "", "", VideoKind.Unknown)]
    public void MetadataClassificationIsConservative(string transfer, string primary, string depth, string format, string compatibility, VideoKind expected)
        => Assert.Equal(expected, VideoClassification.Classify(transfer, primary, depth, format, compatibility).Kind);
    [Fact] public void VideoActivationIsBackgroundAndDoesNotLoseUnicode()
    {
        string file = Path.GetFullPath("фильм с пробелами.mkv"); var request = LaunchRequest.Parse(["--open-video", file]); Assert.True(request.Background); Assert.Equal(file, request.VideoPath); Assert.Null(request.GameId);
    }
    [Fact] public void MixedOrIncompleteActivationIsRejected()
    {
        Assert.Throws<ArgumentException>(() => LaunchRequest.Parse(["--open-video"]));
        Assert.Throws<ArgumentException>(() => LaunchRequest.Parse(["--open-video", Path.GetFullPath("movie.mp4"), "--launch-game", Guid.NewGuid().ToString()]));
        Assert.Throws<ArgumentException>(() => VideoPath.Validate("https://example.org/movie.mp4"));
    }
}
