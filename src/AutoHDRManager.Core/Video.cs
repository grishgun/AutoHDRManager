namespace AutoHDRManager.Core;

public enum VideoKind { Unknown, Sdr, Hdr10, Hlg, UnsupportedDolbyVision }
public sealed record VideoMetadata(VideoKind Kind, string Reason, string Transfer = "", string Primaries = "", string Depth = "", string HdrFormat = "");
public interface IVideoProbe { Task<VideoMetadata> ReadAsync(string path, CancellationToken token); }
public interface IVideoPlayer
{
    string? Find(string? configuredPath);
    IVideoProcess Start(string executable, string path);
}
public interface IVideoProcess : IDisposable
{
    ProcessIdentity Identity { get; }
    bool HasExited { get; }
    Task PrepareReplacementAsync(bool resetOutput, CancellationToken token);
    void Replace(string path);
}

public static class VideoPath
{
    public static string Validate(string path)
    {
        // No existence check here: an unavailable UNC share must not block the UI or IPC thread.
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32760 || !Path.IsPathFullyQualified(path) ||
            path.IndexOfAny(['\0', '\r', '\n', '"', '*', '?']) >= 0 || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            path.AsSpan(Math.Min(2, path.Length)).Contains(':')) throw new ArgumentException("VideoInvalidPath");
        path = Path.GetFullPath(path);
        if (!new[] { ".mkv", ".mp4" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) throw new ArgumentException("VideoInvalidPath");
        return path;
    }
}

public static class VideoClassification
{
    public static VideoMetadata Classify(string transfer, string primaries, string depth, string hdrFormat, string compatibility)
    {
        bool dv = hdrFormat.Contains("Dolby Vision", StringComparison.OrdinalIgnoreCase);
        if (dv && !compatibility.Contains("HDR10", StringComparison.OrdinalIgnoreCase) && !compatibility.Contains("HLG", StringComparison.OrdinalIgnoreCase))
            return new(VideoKind.UnsupportedDolbyVision, "DolbyVisionWithoutCompatibleBaseLayer", transfer, primaries, depth, hdrFormat);
        var kind = VideoKind.Unknown;
        if (primaries == "BT.2020" && int.TryParse(depth, out int bits) && bits >= 10)
        {
            if (transfer is "PQ" or "SMPTE ST 2084") kind = VideoKind.Hdr10;
            if (transfer is "HLG" or "ARIB STD-B67") kind = VideoKind.Hlg;
        }
        // Missing, mixed or unrecognized transfer information is never labelled confirmed SDR.
        if (!dv && transfer is "BT.709" or "BT.601" or "sRGB" or "BT.470 System M" or "BT.470 System B, BT.470 System G") kind = VideoKind.Sdr;
        return new(kind, kind == VideoKind.Unknown ? "InsufficientOrConflictingMetadata" : "ExplicitTransferMetadata", transfer, primaries, depth, hdrFormat);
    }
}

/// <summary>Serializes open requests; process reaping is called by the existing runtime loop, never a second HDR loop.</summary>
public sealed class VideoLaunchService(HdrEngine engine, IGameProcessMonitor monitor, Func<IReadOnlyList<Game>> games,
    Settings settings, IVideoProbe probe, IVideoPlayer player, IEventLog log, INotificationService notifications,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private sealed record Playback(IVideoProcess Process, string? Path, Guid? Demand, VideoKind Kind, bool Overridden)
    {
        public long Started { get; } = Environment.TickCount64;
    }
    private Playback? running;
    public async Task OpenAsync(string file, CancellationToken token = default)
    {
        file = VideoPath.Validate(file);
        await gate.WaitAsync(token);
        Guid request = Guid.NewGuid();
        Guid? replacedDemand = null;
        bool reserved = false, dispatchAttempted = false;
        try
        {
            if (running?.Process.HasExited == true)
            {
                await engine.TickAsync(await monitor.SnapshotAsync(token), games(), DateTimeOffset.UtcNow, token);
                await ReapCoreAsync();
            }
            if (running != null && Environment.TickCount64 - running.Started < 1000 &&
                StringComparer.OrdinalIgnoreCase.Equals(running.Path, file))
            { log.Write("DuplicateVideoIgnored"); return; }
            string? executable = running == null ? player.Find(settings.VlcPath) ?? throw new InvalidOperationException("VideoVlcMissing") : null;
            var metadata = new VideoMetadata(VideoKind.Unknown, "FeatureDisabled");
            if (settings.SmartVideoHdr)
            {
                try { metadata = await probe.ReadAsync(file, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { metadata = new(VideoKind.Unknown, "ProbeFailed"); log.Write("VideoProbeFailed", new { Error = ex.GetType().Name }); }
            }
            log.Write("VideoMetadata", new { Kind = metadata.Kind.ToString(), metadata.Reason, metadata.Transfer, metadata.Primaries, metadata.Depth, metadata.HdrFormat }); // No movie name/path or viewing history is persisted.
            bool hdr = settings.SmartVideoHdr && metadata.Kind is VideoKind.Hdr10 or VideoKind.Hlg;
            if (running != null)
            {
                bool reset = running.Kind != metadata.Kind || (running.Demand != null) != hdr;
                // A stop timeout leaves the previous file's playback state uncertain.
                if (reset) running = running with { Path = null };
                await running.Process.PrepareReplacementAsync(reset, token);
            }
            if (running != null || hdr)
                await engine.TickAsync(await monitor.SnapshotAsync(token), games(), DateTimeOffset.UtcNow, token);
            var previous = running;
            bool overridden = previous?.Overridden == true || (previous?.Demand != null && engine.ManualOverride);
            if (!hdr && previous?.Demand is Guid old)
            {
                // The old renderer has stopped. Restore before VLC creates the SDR output.
                running = previous with { Demand = null, Overridden = overridden };
                await engine.ReleaseVideoAsync(old);
            }

            ProcessIdentity Dispatch()
            {
                dispatchAttempted = true;
                var process = previous?.Process ?? player.Start(executable!, file);
                if (previous != null) process.Replace(file);
                if (reserved) replacedDemand = previous?.Demand;
                running = new(process, file, reserved ? request : hdr ? previous?.Demand : null, metadata.Kind, overridden);
                return process.Identity;
            }

            if (hdr && !overridden)
            {
                try
                {
                    reserved = true;
                    await engine.PrepareVideoAsync(request, token);
                    await (delay ?? Task.Delay)(TimeSpan.FromSeconds(1), token);
                    await engine.DispatchVideoAsync(request, Dispatch, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) when (!dispatchAttempted)
                {
                    // Only an HDR preparation failure may fall back. Never resend a file on timeout.
                    overridden |= engine.ManualOverride;
                    try { await engine.ReleaseVideoAsync(request); }
                    catch (Exception restoreError) { log.Write("VideoRestoreFailed", new { Error = restoreError.GetType().Name }); }
                    reserved = false;
                    log.Write("VideoHdrFallback", new { Error = ex.GetType().Name });
                    if (settings.Notifications) notifications.Show(Localization.Get("VideoTitle"), Localization.Get("VideoHdrFallback"));
                }
            }
            if (!dispatchAttempted) { token.ThrowIfCancellationRequested(); Dispatch(); }
            log.Write(previous == null ? "VideoStarted" : "VideoReplaced", new { RequestId = request, running!.Process.Identity.Pid, HdrDemand = running.Demand != null });
        }
        finally
        {
            try
            {
                // HDR-to-HDR overlaps reservations until handoff, even if journal persistence fails.
                if (reserved && running?.Demand != request) await engine.ReleaseVideoAsync(request);
                if (replacedDemand is Guid replaced) await engine.ReleaseVideoAsync(replaced);
            }
            finally { gate.Release(); }
        }
    }
    public async Task ReapAsync()
    {
        if (!await gate.WaitAsync(0)) return;
        try { await ReapCoreAsync(); } finally { gate.Release(); }
    }
    private async Task ReapCoreAsync()
    {
        if (running == null || !running.Process.HasExited) return;
        if (running.Demand is Guid id) await engine.ReleaseVideoAsync(id);
        log.Write("VideoExited", new { running.Process.Identity.Pid, RequestId = running.Demand });
        running.Process.Dispose();
        running = null;
    }
    public async Task DrainAsync()
    {
        await gate.WaitAsync();
        try { running?.Process.Dispose(); running = null; }
        finally { gate.Release(); }
    }
}
public sealed class VideoPlayerStartException(Exception inner) : IOException("VideoVlcStartFailed", inner);
