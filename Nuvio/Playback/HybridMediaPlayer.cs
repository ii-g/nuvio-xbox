using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using LibVLCSharp.Platforms.Windows;
using Nuvio.Core;
using Nuvio.Diagnostics;
using Windows.Data.Json;
using Windows.UI.Core;
using Windows.UI.Xaml.Controls;

namespace Nuvio.Playback
{
    /// <summary>
    /// Recovery routing class for a playback failure, shared by both
    /// engines, the hybrid switch and the ViewModel ladder (Round A).
    /// The detailed kind stays in "errorKind"; this class is the only
    /// thing routing decisions read:
    ///   "expired"   — the link itself was rejected (HTTP 401/403):
    ///                 refresh/re-resolve the link before any engine
    ///                 switch or source advance.
    ///   "permanent" — retrying the same engine on the same link cannot
    ///                 help (HTTP 404/410, unsupported decoder/source,
    ///                 no video picture): switch engine or advance
    ///                 immediately.
    ///   "transient" — the failure may pass on its own (open timeout,
    ///                 network error, HTTP 408/428/429/5xx): retry the
    ///                 same engine on the same source first.
    ///   "unknown"   — no usable signal: the legacy ladder order
    ///                 (refresh if credentialed, one same-source retry,
    ///                 then the next source).
    /// HTTP status wins over kind when both are known (decoder
    /// verdicts carry no status, so they classify by kind). Statuses
    /// are integers only; no URL, header
    /// value or query string ever reaches this code.
    /// </summary>
    internal static class PlaybackErrorClassifier
    {
        public const string Expired = "expired";
        public const string Permanent = "permanent";
        public const string Transient = "transient";
        public const string Unknown = "unknown";

        public static string Classify(string errorKind, int httpStatus)
        {
            if (httpStatus == 401 || httpStatus == 403) return Expired;
            if (httpStatus == 404 || httpStatus == 410 || httpStatus == 400) return Permanent;
            if (httpStatus == 408 || httpStatus == 428 || httpStatus == 429 ||
                (httpStatus >= 500 && httpStatus < 600)) return Transient;
            switch (errorKind)
            {
                case "OpenTimeout":
                case "VlcOpenTimeout":
                case "NetworkError":
                case "VlcNetworkError":
                case "VlcPlaybackError":
                case "VlcRecreationTimeout":
                    return Transient;
                case "VideoSizeZero":
                case "DecodingError":
                case "SourceNotSupported":
                case "InvalidSource":
                case "Unavailable":
                case "PlayerNotReady":
                case "VlcDecoderError":
                case "VlcInvalidSource":
                case "VlcStartFailed":
                case "VlcUnavailable":
                case "BothEnginesFailed":
                    return Permanent;
                default:
                    return Unknown;
            }
        }

        /// <summary>True when the URL query carries a credential-shaped
        /// key (expiry/signature/token/auth): a signed link that can
        /// expire and can therefore be refreshed. Key names only, never
        /// values; mirrors PlayerViewModel.UrlLooksCredentialed so the
        /// hybrid layer can tell "refresh first" from "switch engine"
        /// without asking the ViewModel.</summary>
        public static bool UrlLooksCredentialed(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            var queryIndex = url.IndexOf('?');
            if (queryIndex < 0 || queryIndex == url.Length - 1) return false;
            var query = url.Substring(queryIndex + 1);
            var fragmentIndex = query.IndexOf('#');
            if (fragmentIndex >= 0) query = query.Substring(0, fragmentIndex);
            var keys = new[] { "expires", "exp", "signature", "sig", "token", "auth", "x-amz-signature", "policy", "key-pair-id" };
            foreach (var pair in query.Split('&'))
            {
                var equals = pair.IndexOf('=');
                var key = (equals >= 0 ? pair.Substring(0, equals) : pair).Trim().ToLowerInvariant();
                foreach (var credentialed in keys)
                {
                    if (key == credentialed) return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Plays streams with FFmpegInteropX first and falls back to LibVLC for the
    /// same source when FFmpeg cannot play it. FFmpeg is the primary engine
    /// (it decodes the containers and codecs WMF rejects — MKV/HEVC/AV1/DTS —
    /// with D3D11 hardware decoding, straight into a plain MediaPlayer); VLC
    /// is the fallback for the sources FFmpeg rejects.
    ///
    /// The web app sees a single player: both engines raise the same "player.*"
    /// events, and a switch is announced with a "player.engine" event so the page
    /// can tell the user playback moved to VLC. A failed engine is remembered per
    /// source URL, so a source FFmpeg already rejected starts with VLC next time,
    /// and a source both engines rejected is not opened again in this session —
    /// except transient/expired-link failures, which are never remembered, and
    /// any URL the recovery ladder explicitly forgets (ForgetUrl) before a
    /// same-source retry, so that retry genuinely re-tries FFmpeg.
    /// LibVLC is only started when a fallback is actually needed, so consoles
    /// that play everything with FFmpeg never pay VLC's memory cost.
    /// NativeMediaPlayer (WMF) is no longer on the playback path; it stays in
    /// the project, unused, as a reference for the MediaPlayer event plumbing.
    /// </summary>
    internal sealed class HybridMediaPlayer : IDisposable
    {
        private const int MaxRememberedUrls = 200;

        private enum ActiveEngine { None, Ffmpeg, Vlc }

        private readonly FfmpegPlayer _primary = new FfmpegPlayer();
        private VlcPlayer _vlc;
        private VideoView _vlcView;
        private LibVLCSharp.Shared.MediaPlayer _vlcAttachedPlayer;
        private CoreDispatcher _dispatcher;
        private string[] _vlcSwapChainOptions;
        private bool _vlcUnavailable;
        private bool _disposed;

        private ActiveEngine _active = ActiveEngine.None;
        private OpenRequest _currentRequest;
        private string _pageId;
        private double _lastTimeSeconds;
        private bool _fellBack;
        // Round A: the primary failure was surfaced to the ViewModel for
        // an expired-link refresh instead of switching to VLC at once.
        // Guards against a duplicate primary ended re-surfacing, while
        // leaving _fellBack false so TryFallbackToVlcForCurrent can
        // still run the deferred switch if the refresh fails.
        private bool _expiredFailureSurfaced;
        private string _openEngineMode = "auto";

        private readonly HashSet<string> _primaryFailedUrls = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _bothFailedUrls = new HashSet<string>(StringComparer.Ordinal);
        // Conditional VLC recreation gate: an open whose previous stop
        // was poisoned/abandoned needs a fresh LibVLC and waits here
        // until the new player publishes (epoch rise) or 5s pass. Set
        // before the view reload is requested; completed by the
        // MediaPlayerCreated handler in EnsureVlc.
        private TaskCompletionSource<bool> _vlcRecreationGate;
        private long _vlcRecreationGateEpoch;

        public event Action<string, JsonObject> EventRaised;

        /// <summary>
        /// Raised on the UI thread when the VLC layer-2 surface replacement
        /// is requested: the MainPage must unload and reload the VideoView.
        /// Raised only while the VlcPlayer layer-2 flag is on.
        /// </summary>
        public event Action<long, long> VlcVideoSurfaceReloadRequested;

        /// <summary>
        /// Raised on the UI thread when a new film opens on VLC after a
        /// poisoned/abandoned previous stop: the MainPage must unload
        /// and reload the VideoView so the new LibVLC renders into a
        /// fresh swap chain. The open waits for the re-creation (see
        /// OpenWithVlc) instead of playing on the old chain. A clean
        /// previous stop raises nothing: the surface is reused.
        /// </summary>
        public event Action<long> VlcVideoSurfaceReloadForOpenRequested;

        public string Version { get; private set; } = "FFmpegInteropX + LibVLC";

        /// <summary>Binds the FFmpeg surface now; the VLC surface is bound when VLC starts.</summary>
        public void Initialize(MediaPlayerElement mediaView, VideoView vlcView, CoreDispatcher dispatcher)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(HybridMediaPlayer));
            _vlcView = vlcView;
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _primary.EventRaised += OnPrimaryEvent;
            if (mediaView != null) _primary.Initialize(mediaView);
            else _primary.SetUnavailable("the media surface could not be created");
            if (_vlcView != null) _vlcView.Opacity = 0;
        }

        /// <summary>Swap-chain options from the VLC VideoView's Initialized event.</summary>
        public void SetVlcSwapChainOptions(string[] options)
        {
            _vlcSwapChainOptions = options;
            // VLC may already be running (fallback happened before the view
            // reported its options): push them to the live player too, so
            // the stored value is not the only place they take effect.
            if (_vlc != null) _vlc.ApplySwapChainOptions(options);
        }

        /// <summary>
        /// Rebinds the hybrid player to a reloaded VLC VideoView (layer 2):
        /// the old element was unloaded, so the stored view and its
        /// attached player are stale. The FFmpeg surface is untouched.
        /// </summary>
        public void SetVlcView(VideoView vlcView)
        {
            _vlcView = vlcView;
            _vlcAttachedPlayer = null;
            if (_vlcView != null) _vlcView.Opacity = 0;
        }

        /// <summary>Marks the FFmpeg surface unusable (its creation failed).</summary>
        public void SetUnavailable(string reason)
        {
            // Only the primary surface is affected: a later open can still fall
            // back to VLC, whose surface is a separate control.
            _primary.SetUnavailable(reason);
        }

        /// <summary>Marks the VLC surface unusable (its creation failed).</summary>
        public void SetVlcUnavailable(string reason)
        {
            _vlcUnavailable = true;
            if (_vlc != null) _vlc.SetUnavailable(reason);
        }

        /// <summary>Normalizes the requested engine mode: only "ffmpeg" and
        /// "vlc" force an engine; null or anything else means automatic.</summary>
        private static string Mode(OpenRequest request)
        {
            var mode = request == null ? null : request.EngineMode;
            return mode == "ffmpeg" || mode == "vlc" ? mode : "auto";
        }

        /// <summary>True when VLC cannot play this request as asked: an
        /// adaptive playlist with custom headers. VLC fetches the segments
        /// itself and forwards only User-Agent/Referer, so the rest would
        /// be dropped silently — FFmpeg sends them instead (6.5b).</summary>
        private static bool NeedsAdaptiveRedirect(OpenRequest request)
        {
            return request != null && !string.IsNullOrEmpty(request.Url) &&
                StreamAnalysis.IsAdaptiveUrl(request.Url) &&
                request.Headers != null && request.Headers.Count > 0;
        }

        /// <summary>
        /// Forgets every remembered failure for one URL (Round A item 1):
        /// the next open of this exact link starts from FFmpeg again in
        /// automatic mode instead of being refused outright
        /// (_bothFailedUrls) or routed straight to VLC
        /// (_primaryFailedUrls). The ViewModel ladder calls this before
        /// a same-source retry and before a stall reconnect, so a retry
        /// genuinely re-tries the primary engine. Host only in the log;
        /// the URL itself may carry a token.
        /// </summary>
        public void ForgetUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            var forgotPrimary = _primaryFailedUrls.Remove(url);
            var forgotBoth = _bothFailedUrls.Remove(url);
            if (forgotPrimary || forgotBoth)
            {
                Log.Write("Forgot remembered playback failure for host " + HostOf(url) +
                    " (primary=" + forgotPrimary + " both=" + forgotBoth + ")");
            }
        }

        /// <summary>
        /// Engine switch deferred behind an expired-link refresh
        /// (Round A item 1): when the primary failed with an expired
        /// credentialed link, TryFallbackToVlc surfaces the failure to
        /// the ViewModel instead of switching, so the refresh runs
        /// first. If the refresh cannot produce a new link, the
        /// ViewModel calls this to run the switch that was deferred —
        /// refresh precedes the switch, it does not replace it.
        /// Returns false when there is nothing to switch (no current
        /// FFmpeg open, already fell back, forced mode, VLC
        /// unavailable, or an adaptive playlist VLC cannot feed), in
        /// which case the caller advances to the next source as before.
        /// </summary>
        public bool TryFallbackToVlcForCurrent()
        {
            if (_disposed || _active != ActiveEngine.Ffmpeg || _fellBack || !_expiredFailureSurfaced) return false;
            if (_openEngineMode != "auto") return false;
            if (_currentRequest == null || string.IsNullOrEmpty(_currentRequest.Url)) return false;
            if (_vlcUnavailable) return false;
            if (NeedsAdaptiveRedirect(_currentRequest)) return false;
            _fellBack = true;
            Log.Write("Expired-link refresh produced no new link; running the deferred VLC fallback for host " +
                HostOf(_currentRequest.Url) + " at " + Math.Round(_lastTimeSeconds) + "s");
            RaiseEngine("LibVLC", "FFmpeg could not play this source. Trying VLC…");
            try { _primary.Stop(); } catch (Exception ex) { Log.Error("Stopping FFmpeg for a VLC fallback failed", ex); }
            OpenWithVlc(_currentRequest, _lastTimeSeconds, false);
            return true;
        }

        public void Open(OpenRequest request)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(HybridMediaPlayer));
            _currentRequest = request;
            _pageId = request == null ? null : request.Id;
            _lastTimeSeconds = request == null ? 0 : Math.Max(0, request.StartSeconds);
            _fellBack = false;
            _expiredFailureSurfaced = false;
            _openEngineMode = Mode(request);
            if (request == null || string.IsNullOrEmpty(request.Url))
            {
                OpenWithPrimary(request);
                return;
            }
            if (_bothFailedUrls.Contains(request.Url))
            {
                Log.Write("Skipping source both players already failed to play (host " + HostOf(request.Url) + ")");
                // D3: the previous source may still be playing on either
                // engine — stop both before reporting the error, so no old
                // audio plays behind the error box. The engines are stopped
                // directly (not via Stop(), which would also clear the page
                // id the error payload below needs).
                _active = ActiveEngine.None;
                try { _primary.Stop(); } catch (Exception ex) { Log.Error("Stopping FFmpeg for a failed-source error failed", ex); }
                if (_vlc != null)
                {
                    try { _vlc.Stop(); } catch (Exception ex) { Log.Error("Stopping VLC for a failed-source error failed", ex); }
                }
                RaiseState("error", "Neither FFmpeg nor VLC could play this stream.");
                RaiseEnded("error", "Neither FFmpeg nor VLC could play this stream.", "BothEnginesFailed");
                return;
            }
            if (_openEngineMode == "vlc")
            {
                Log.Write("Playback engine forced to VLC (host " + HostOf(request.Url) + ")");
                // A previous open in this player lifetime may still have FFmpeg
                // playing: PlayerViewModel.Start re-opens without stopping the
                // player (its Report("stop") is playback reporting, not a
                // player stop), and OpenWithVlc never stops the primary — so
                // stop it here first, mirroring the VLC stop in OpenWithPrimary.
                try { _primary.Stop(); } catch (Exception ex) { Log.Error("Stopping FFmpeg for a VLC open failed", ex); }
                // 6.5b: an adaptive playlist with custom headers cannot be
                // played by VLC at all (it forwards two headers only), so
                // the forced engine is redirected — the stored setting and
                // _openEngineMode stay "vlc" for the next source.
                if (NeedsAdaptiveRedirect(request))
                {
                    Log.Write("Adaptive playlist with custom headers requested in VLC mode; VLC forwards only User-Agent/Referer — opening with FFmpeg instead (host " + HostOf(request.Url) + ")");
                    RaiseEngine("FFmpegInteropX", "Playing with FFmpeg: VLC can't send this stream's headers.");
                    OpenWithPrimary(request);
                    return;
                }
                OpenWithVlc(request, _lastTimeSeconds, true);
                return;
            }
            if (_openEngineMode == "ffmpeg")
            {
                OpenWithPrimary(request);
                return;
            }
            if (_primaryFailedUrls.Contains(request.Url))
            {
                Log.Write("FFmpeg previously failed for this source; starting with VLC (host " + HostOf(request.Url) + ")");
                // D2: the primary may still be playing another source — this
                // branch skipped the forced-vlc stop above, so stop it first
                // (mirroring that branch) or both engines play at once, with
                // the old audio hidden behind the VLC surface.
                try { _primary.Stop(); } catch (Exception ex) { Log.Error("Stopping FFmpeg for a VLC open failed", ex); }
                // 6.5b: same redirect as the forced-vlc branch — VLC cannot
                // send this playlist's headers, so retry FFmpeg instead.
                if (NeedsAdaptiveRedirect(request))
                {
                    Log.Write("FFmpeg previously failed for this adaptive playlist, but VLC cannot send its headers — retrying FFmpeg (host " + HostOf(request.Url) + ")");
                    RaiseEngine("FFmpegInteropX", "Playing with FFmpeg: VLC can't send this stream's headers.");
                    OpenWithPrimary(request);
                    return;
                }
                OpenWithVlc(request, _lastTimeSeconds, true);
                return;
            }
            OpenWithPrimary(request);
        }

        private void OpenWithPrimary(OpenRequest request)
        {
            _active = ActiveEngine.Ffmpeg;
            if (_vlc != null)
            {
                try { _vlc.Stop(); } catch (Exception ex) { Log.Error("Stopping VLC for an FFmpeg open failed", ex); }
            }
            _primary.Open(request);
        }

        private void OpenWithVlc(OpenRequest request, double startSeconds, bool announce)
        {
            if (request == null || string.IsNullOrEmpty(request.Url))
            {
                RaiseState("error", "This player accepts direct HTTP or HTTPS media links.");
                RaiseEnded("error", "This player accepts direct HTTP or HTTPS media links.", "InvalidSource");
                return;
            }
            if (_vlcUnavailable)
            {
                Log.Write("VLC is unavailable; cannot fall back for host " + HostOf(request.Url));
                RaiseState("error", "FFmpeg could not play this stream, and VLC is unavailable.");
                RaiseEnded("error", "FFmpeg could not play this stream, and VLC is unavailable.", "VlcUnavailable");
                return;
            }
            _active = ActiveEngine.Vlc;
            EnsureVlc();
            // Mirror of the FFmpeg open log: which decoder VLC was asked for.
            // (VlcPlayer itself logs the software case again when it builds
            // its options; this line covers both modes in one place.)
            Log.Write("VLC decoder requested: " + (request.HardwareDecoding ? "D3D11 hardware (hwdec=true)" : "software (hwdec=false)"));
            var vlcRequest = new OpenRequest
            {
                Id = request.Id,
                Url = request.Url,
                StartSeconds = Math.Max(0, startSeconds),
                HardwareDecoding = request.HardwareDecoding,
            };
            if (request.Headers != null)
            {
                foreach (var header in request.Headers) vlcRequest.Headers[header.Key] = header.Value;
            }
            // The actual open runs after the recreation gate below (fire and
            // forget): a gate wait must never block the caller, and the
            // announce belongs to the open that really starts, not to one
            // the gate cancels.
            var _ = OpenVlcAfterRecreationGateAsync(vlcRequest, request, announce);
        }

        /// <summary>Conditional VLC recreation gate: when a previous VLC
        /// film exists, it is stopped first and the stop's outcome
        /// decides. A clean stop reuses LibVLC, the MediaPlayer and the
        /// surface — no reload, no re-create. Only a poisoned/abandoned
        /// stop (or a surface replacement / recreation already pending
        /// from one) opens the new film on a fresh LibVLC on a fresh
        /// swap chain: asks the MainPage to reload the VideoView and
        /// waits up to 5s for the new player to publish (epoch rise).
        /// The first VLC open skips the gate entirely. A timeout cancels
        /// the open with a visible error instead of playing on the old
        /// chain — the recovery ladder then moves to the next source as
        /// for any other open failure.</summary>
        private async Task OpenVlcAfterRecreationGateAsync(OpenRequest vlcRequest, OpenRequest originalRequest, bool announce)
        {
            try
            {
                if (_vlc != null && _vlc.NeedsStopCheckBeforeOpen &&
                    await StopPreviousVlcAndCheckRecreationAsync(originalRequest))
                {
                    var oldEpoch = _vlc.PlayerEpoch;
                    Log.Write("VLC player recreation requested for new open (oldEpoch=" + oldEpoch + ")");
                    // The probe above already stopped the previous film:
                    // the worker queue is idle when the new swap-chain
                    // options arrive, or the re-create defers to the
                    // next Stop/Open.
                    _vlc.RequestRecreationOnNextOpen();
                    var gate = new TaskCompletionSource<bool>();
                    _vlcRecreationGate = gate;
                    _vlcRecreationGateEpoch = oldEpoch;
                    try
                    {
                        VlcVideoSurfaceReloadForOpenRequested?.Invoke(oldEpoch);
                    }
                    catch (Exception ex)
                    {
                        Log.Error("VLC video surface reload for open failed", ex);
                    }
                    var completed = await Task.WhenAny(gate.Task, Task.Delay(TimeSpan.FromSeconds(5)));
                    // The open may have been superseded while the gate
                    // waited (a Stop or a newer Open replaced the request):
                    // never resurrect it, and never report its timeout as
                    // an error for the newer open.
                    if (_disposed || _active != ActiveEngine.Vlc || !ReferenceEquals(_currentRequest, originalRequest)) return;
                    if (!ReferenceEquals(completed, gate.Task) || _vlcUnavailable)
                    {
                        Log.Write("VLC player recreation did not complete within 5s (pending=" + (_vlcRecreationGate != null) + " epoch=" + _vlc.PlayerEpoch + ")");
                        Log.Write("Previous player is still shutting down (open cancelled after 5s, oldEpoch=" + oldEpoch + ")");
                        _active = ActiveEngine.None;
                        RaiseState("error", "Previous player is still shutting down.");
                        RaiseEnded("error", "Previous player is still shutting down.", "VlcRecreationTimeout");
                        return;
                    }
                    Log.Write("VLC player re-created for new open (oldEpoch=" + oldEpoch + " newEpoch=" + _vlc.PlayerEpoch + ")");
                }
                if (_disposed || _active != ActiveEngine.Vlc || !ReferenceEquals(_currentRequest, originalRequest)) return;
                if (announce)
                {
                    RaiseEngine("LibVLC", "Playing with VLC.");
                }
                _vlc.Open(vlcRequest);
            }
            catch (Exception ex)
            {
                Log.Error("VLC open after recreation gate failed", ex);
                if (!_disposed && _active == ActiveEngine.Vlc && ReferenceEquals(_currentRequest, originalRequest))
                {
                    _active = ActiveEngine.None;
                    RaiseState("error", "VLC could not play this stream.");
                    RaiseEnded("error", "VLC could not play this stream.", "VlcOpenError");
                }
            }
        }

        /// <summary>Stops the previous VLC film and reports whether the
        /// new open must re-create LibVLC/surface instead of reusing
        /// them (see VlcPlayer.StopAndCheckRecreationAsync). The probe
        /// is bounded at 5s: a worker that cannot answer in that time
        /// is treated as suspect and recreation is requested, so reuse
        /// only ever happens on a proven clean stop. A superseded open
        /// reports false; the caller's supersede check then drops it
        /// without opening.</summary>
        private async Task<bool> StopPreviousVlcAndCheckRecreationAsync(OpenRequest originalRequest)
        {
            var oldEpoch = _vlc.PlayerEpoch;
            try
            {
                var probe = _vlc.StopAndCheckRecreationAsync();
                var completed = await Task.WhenAny(probe, Task.Delay(TimeSpan.FromSeconds(5)));
                if (_disposed || _active != ActiveEngine.Vlc || !ReferenceEquals(_currentRequest, originalRequest))
                {
                    return false;
                }
                if (!ReferenceEquals(completed, probe))
                {
                    Log.Write("VLC stop check did not complete within 5s; recreating instead of reusing (oldEpoch=" + oldEpoch + ")");
                    return true;
                }
                if (!probe.Result)
                {
                    Log.Write("VLC player reused for new open (previous stop clean, epoch=" + oldEpoch + ")");
                }
                return probe.Result;
            }
            catch (Exception ex)
            {
                Log.Error("Stopping VLC before the recreation check failed", ex);
                return !_disposed && _active == ActiveEngine.Vlc &&
                    ReferenceEquals(_currentRequest, originalRequest);
            }
        }

        /// <summary>Decisive decoder check (diagnostic only): logs the
        /// actual decoder of whichever engine is currently active, at a
        /// slow-playback moment (the ViewModel's stall trip). No-op when
        /// nothing is playing. Logs only; never changes the decoder.</summary>
        public void LogActiveDecoder(string context)
        {
            try
            {
                if (_active == ActiveEngine.Ffmpeg && _primary != null) _primary.LogDecoder(context);
                else if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.LogDecoderState(context);
            }
            catch (Exception ex)
            {
                Log.Error("Logging the active decoder failed", ex);
            }
        }

        private void EnsureVlc()
        {
            if (_vlc != null) return;
            _vlc = new VlcPlayer(_dispatcher);
            _vlc.EventRaised += OnVlcEvent;
            _vlc.MediaPlayerCreated += mediaPlayer =>
            {
                // Generation guard (conditional recreation): the re-create
                // publishes a new player asynchronously, so a stale event
                // queued behind a newer re-create must never attach the
                // view to the old player.
                if (_vlc == null || !ReferenceEquals(mediaPlayer, _vlc.CurrentPlayer))
                {
                    Log.Write("VLC MediaPlayerCreated ignored for a stale player (expected current player)");
                    return;
                }
                _vlcAttachedPlayer = mediaPlayer;
                if (_vlcView != null) _vlcView.MediaPlayer = mediaPlayer;
                var stop = _vlc.LastAbandonedStop;
                var boundToNew = _vlcView != null && ReferenceEquals(_vlcView.MediaPlayer, mediaPlayer);
                var abandoned = _vlc.LastAbandonedPlayer;
                var boundToOld = abandoned != null && _vlcView != null && ReferenceEquals(_vlcView.MediaPlayer, abandoned);
                Log.Write("VLC VideoView MediaPlayer " + (_vlcView == null ? "not attached (no view)" : "attached") +
                    " (stop=" + stop + " newEpoch=" + _vlc.PlayerEpoch + " viewBoundToNew=" + boundToNew + " viewBoundToOld=" + boundToOld + ")");
                // Conditional recreation gate: the re-create is done once the
                // new player publishes — complete it only for the epoch
                // this gate waited for.
                var gate = _vlcRecreationGate;
                if (gate != null && _vlc.PlayerEpoch > _vlcRecreationGateEpoch)
                {
                    _vlcRecreationGate = null;
                    gate.TrySetResult(true);
                }
            };
            // Layer 1 of step 2a: detach the VideoView from a player whose
            // stop outran StopGrace. Runs on the worker when the request
            // arrives, then on the UI thread (the only thread that may touch
            // the view). The reference guard is the rule: if the view was
            // already rebound to a newer player, it is never touched.
            // The managed detach itself changes no native reference
            // (LibVLCSharp 3.10.1 Attach/Detach are empty); it cuts the
            // managed binding and proves the detach happened in the log.
            _vlc.VideoViewDetachRequested += request =>
            {
                Log.Write("VLC video view detach received (stop=" + request.StopSeq + " epoch=" + request.Epoch + ")");
                try
                {
                    var ignored = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        var started = DateTime.UtcNow;
                        try
                        {
                            if (_vlcView == null)
                            {
                                Log.Write("VLC video view detach skipped (view=null, stop=" + request.StopSeq + " epoch=" + request.Epoch + ")");
                                return;
                            }
                            if (!ReferenceEquals(_vlcView.MediaPlayer, request.AbandonedPlayer))
                            {
                                Log.Write("VLC video view detach skipped (view already bound to another player, stop=" + request.StopSeq + " epoch=" + request.Epoch + ")");
                                return;
                            }
                            Log.Write("VLC stop detach detaching view from abandoned player (stop=" + request.StopSeq + " epoch=" + request.Epoch + " viewBoundToOld=True viewOpacity=" + _vlcView.Opacity.ToString(CultureInfo.InvariantCulture) + ")");
                            _vlcView.MediaPlayer = null;
                            _vlcAttachedPlayer = null;
                            var boundAfter = ReferenceEquals(_vlcView.MediaPlayer, request.AbandonedPlayer);
                            var took = (long)(DateTime.UtcNow - started).TotalMilliseconds;
                            Log.Write("VLC stop detach detached view from abandoned player (stop=" + request.StopSeq + " epoch=" + request.Epoch + " viewBoundToOld=" + boundAfter + " took=" + took + "ms)");
                        }
                        catch (Exception ex)
                        {
                            Log.Error("VLC stop detach failed (stop=" + request.StopSeq + " epoch=" + request.Epoch + ")", ex);
                        }
                        finally
                        {
                            request.Completion.TrySetResult(null);
                        }
                    });
                }
                catch (Exception ex)
                {
                    // The dispatch itself failed: the request is lost, so
                    // complete it here — otherwise the 2s watchdog would
                    // report a late UI thread for a request that never ran.
                    Log.Error("VLC stop detach failed (stop=" + request.StopSeq + " epoch=" + request.Epoch + ")", ex);
                    request.Completion.TrySetResult(null);
                }
            };
            // Layer 2 of step 2a: forward the surface-replacement request to
            // the MainPage, which owns the VideoView element. Never raised
            // while the VlcPlayer layer-2 flag is off.
            _vlc.VideoSurfaceReplaceRequested += (stop, epoch) =>
            {
                Log.Write("VLC video surface replace received (stop=" + stop + " epoch=" + epoch + ")");
                try
                {
                    var ignored = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        try
                        {
                            VlcVideoSurfaceReloadRequested?.Invoke(stop, epoch);
                        }
                        catch (Exception ex)
                        {
                            Log.Error("VLC video surface replace failed", ex);
                        }
                    });
                }
                catch (Exception ex)
                {
                    Log.Error("VLC video surface replace failed", ex);
                }
            };
            _vlc.VideoVisibleChanged += visible =>
            {
                var clearState = "skipped";
                if (_vlcView != null)
                {
                    _vlcView.Opacity = visible ? 1 : 0;
                    if (!visible)
                    {
                        // Opacity 0 only hides the surface: the last frame of
                        // the previous film stays in the swap chain and shows
                        // again as soon as Opacity returns to 1. Clear() wipes
                        // it with an explicit black present (a no-op before
                        // the view loads), so nothing stale is visible between
                        // the stop and the new stream's first frame.
                        try { _vlcView.Clear(); clearState = "invoked"; }
                        catch (Exception ex) { clearState = "failed"; Log.Error("Clearing the VLC video view failed", ex); }
                    }
                }
                // Log the applied state, not the request: this runs inside
                // the player's show invoke (first presented frame), so the
                // opacity here is the real post-show value and the binding
                // check is against the player attached above.
                var bound = _vlcView != null && _vlcAttachedPlayer != null &&
                    ReferenceEquals(_vlcView.MediaPlayer, _vlcAttachedPlayer);
                Log.Write("VLC video view: visible=" + visible +
                    " opacity=" + (_vlcView == null ? "no-view" : _vlcView.Opacity.ToString(CultureInfo.InvariantCulture)) +
                    " bound=" + bound + " clear=" + clearState);
            };
            // Diagnostic probe for the player's stats/ready lines: actual
            // Opacity plus whether the view holds this exact player. Runs
            // on the UI thread only; never throws out of the player.
            _vlc.ViewStateProbe = player =>
            {
                if (_vlcView == null) return "view=null";
                var bound = player != null && ReferenceEquals(_vlcView.MediaPlayer, player);
                return "opacity=" + _vlcView.Opacity.ToString(CultureInfo.InvariantCulture) + " bound=" + bound;
            };
            // Diagnostic probe for the stop watcher: whether the view is
            // bound to a given (abandoned) player. Runs on the UI thread
            // only; never throws out of the player.
            _vlc.ViewBoundToPlayer = player =>
            {
                if (_vlcView == null) return false;
                return player != null && ReferenceEquals(_vlcView.MediaPlayer, player);
            };
            // LibVLC starts on a worker thread inside Initialize; Open() waits
            // for it (up to 20 s) before giving up, so a lazy start here only
            // costs the fallback a short delay the first time it is needed.
            _vlc.Initialize(_vlcSwapChainOptions ?? new string[0]);
            Log.Write("LibVLC started as the fallback player");
        }

        private void OnPrimaryEvent(string type, JsonObject payload)
        {
            if (_disposed || _active != ActiveEngine.Ffmpeg) return;
            if (type == "player.time") UpdateLastTime(payload);
            if (type == "player.state" && GetString(payload, "state") == "error") return; // ended follows with the kind
            if (type == "player.ended" && GetString(payload, "reason") == "error")
            {
                TryFallbackToVlc(payload);
                return;
            }
            EventRaised?.Invoke(type, payload);
        }

        private void OnVlcEvent(string type, JsonObject payload)
        {
            if (_disposed || _active != ActiveEngine.Vlc) return;
            if (type == "player.time") UpdateLastTime(payload);
            if (type == "player.ended" && GetString(payload, "reason") == "error")
            {
                var url = _currentRequest == null ? null : _currentRequest.Url;
                // Only automatic mode remembers failures: a forced-VLC failure
                // must not poison automatic mode (returning to auto would
                // refuse a source VLC alone failed) or vice versa. Round A:
                // a transient or expired-link failure is not remembered
                // either — the link/engine verdict was not proven, and
                // remembering it would refuse the ladder's same-source
                // retry (which also ForgetUrl()s first) and any later
                // user re-open of a link that may work by then.
                var vlcClass = ErrorClassOf(payload);
                if (_openEngineMode == "auto" && !string.IsNullOrEmpty(url) &&
                    vlcClass != PlaybackErrorClassifier.Transient &&
                    vlcClass != PlaybackErrorClassifier.Expired)
                {
                    _bothFailedUrls.Add(url);
                    CapRememberedUrls();
                }
                // D7: stop VLC now that it has failed, instead of leaving it
                // to the next source (up to 1.5s later) — a late-starting VLC
                // could otherwise play audio after the failure was already
                // reported. This is the hybrid-layer equivalent of stopping
                // inside FailVlcOpen itself (VlcPlayer.cs, owned by the VLC
                // worker): the failure is taken here the moment it surfaces.
                StopVlcAfterError();
                // D12: hide the VLC surface on failure, so a frozen old
                // frame does not sit behind the error box. (Not applied to
                // a natural end — reason "eof" never reaches this branch —
                // where the last frame behind the next-episode card is
                // intended. FFmpeg already hides its surface on failure.)
                HideVlcViewAfterError();
            }
            EventRaised?.Invoke(type, payload);
        }

        /// <summary>
        /// D7: stops VLC after its error surfaced. VlcPlayer.Stop only queues
        /// the worker stop and hides the surface synchronously, so it never
        /// blocks this thread; a stop queued behind a stuck open runs when
        /// the open finishes, which is what keeps a late Playing from ever
        /// sounding. VLC raises ended on the UI thread (via RunOnUi), so the
        /// stop is normally direct; if a future raise path ever arrives off
        /// the UI thread it is dispatched instead — it still lands long
        /// before the 1.5s fallback timer can open anything, so it cannot
        /// stop a newer playback.
        /// </summary>
        private void StopVlcAfterError()
        {
            if (_disposed || _vlc == null) return;
            if (_dispatcher.HasThreadAccess)
            {
                try { _vlc.Stop(); } catch (Exception ex) { Log.Error("Stopping VLC after its error failed", ex); }
                return;
            }
            try
            {
                var _ = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (_disposed || _vlc == null) return;
                    try { _vlc.Stop(); } catch (Exception ex) { Log.Error("Stopping VLC after its error failed", ex); }
                });
            }
            catch (Exception ex)
            {
                Log.Error("Stopping VLC after its error failed", ex);
            }
        }

        /// <summary>
        /// D12: hides the VLC surface when VLC fails. The D7 stop above
        /// normally hides it already (its BeginTransition raises
        /// VideoVisibleChanged(false)); this is the explicit guarantee, so
        /// the surface does not depend on that side effect. Same thread rule
        /// as StopVlcAfterError: direct on the UI thread, dispatched
        /// otherwise.
        /// </summary>
        private void HideVlcViewAfterError()
        {
            if (_disposed || _vlcView == null) return;
            if (_dispatcher.HasThreadAccess)
            {
                HideVlcView();
                return;
            }
            try
            {
                var _ = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (!_disposed && _vlcView != null) HideVlcView();
                });
            }
            catch (Exception ex)
            {
                Log.Error("Hiding the VLC video view after its error failed", ex);
            }
        }

        private void HideVlcView()
        {
            _vlcView.Opacity = 0;
            try { _vlcView.Clear(); } catch (Exception ex) { Log.Error("Clearing the VLC video view failed", ex); }
        }

        private void TryFallbackToVlc(JsonObject primaryEnded)
        {
            // A forced-FFmpeg open never falls back: report the failure as-is,
            // and record nothing — a forced failure must not poison automatic
            // mode (returning to auto would start with VLC for a source
            // FFmpeg alone failed). No silent fallback to VLC either: the
            // explicit failure is the point of the forced mode.
            if (_openEngineMode == "ffmpeg")
            {
                EventRaised?.Invoke("player.ended", primaryEnded);
                return;
            }
            // Nothing to fall back to without a URL (e.g. an empty link the
            // primary player already rejected): report the failure as-is.
            if (_currentRequest == null || string.IsNullOrEmpty(_currentRequest.Url))
            {
                EventRaised?.Invoke("player.ended", primaryEnded);
                return;
            }
            if (_fellBack || _expiredFailureSurfaced)
            {
                EventRaised?.Invoke("player.ended", primaryEnded);
                return;
            }
            var url = _currentRequest == null ? null : _currentRequest.Url;
            var kind = GetString(primaryEnded, "errorKind");
            var httpStatus = GetInt(primaryEnded, "httpStatus");
            var errorClass = ErrorClassOf(primaryEnded);
            // Round A item 1: an expired credentialed link is refreshed
            // BEFORE any engine switch — VLC would only hit the same
            // dead link, and switching first also remembered the URL
            // against FFmpeg, so the refreshed retry started on VLC.
            // Surface the failure (kind/class/status intact) to the
            // ViewModel ladder, which owns the refresh; if the refresh
            // produces no new link it calls TryFallbackToVlcForCurrent
            // to run this switch then. A 401/403 on a link with no
            // credential shape is not surfaced: there is nothing to
            // refresh, and the rejection may be engine-specific
            // (headers/User-Agent), so VLC still gets its attempt.
            // Nothing is remembered: the verdict is about the link,
            // not about FFmpeg.
            if (errorClass == PlaybackErrorClassifier.Expired &&
                PlaybackErrorClassifier.UrlLooksCredentialed(url))
            {
                _expiredFailureSurfaced = true;
                Log.Write("FFmpeg playback failed (" + (kind ?? "unknown") + ", class=expired, http=" + httpStatus +
                    ") for host " + HostOf(url) + "; surfacing for expired-link refresh before any engine switch");
                try { _primary.Stop(); } catch (Exception ex) { Log.Error("Stopping FFmpeg for an expired-link refresh failed", ex); }
                EventRaised?.Invoke("player.ended", primaryEnded);
                return;
            }
            _fellBack = true;
            // Only automatic mode remembers a primary failure (see
            // above), and only a permanent/unknown one: a transient
            // failure (timeout, 428/429/5xx, network) must not route
            // the ladder's same-source retry straight to VLC — the
            // retry is meant to re-try FFmpeg first (ForgetUrl in the
            // ladder is the second half of that guarantee).
            if (_openEngineMode == "auto" && !string.IsNullOrEmpty(url) &&
                errorClass != PlaybackErrorClassifier.Transient &&
                errorClass != PlaybackErrorClassifier.Expired)
            {
                _primaryFailedUrls.Add(url);
                CapRememberedUrls();
            }
            Log.Write("FFmpeg playback failed (" + (kind ?? "unknown") + ", class=" + errorClass +
                (httpStatus > 0 ? ", http=" + httpStatus : string.Empty) + ") for host " + HostOf(url) +
                "; falling back to VLC at " + Math.Round(_lastTimeSeconds) + "s");
            if (_vlcUnavailable)
            {
                EventRaised?.Invoke("player.ended", primaryEnded);
                return;
            }
            // 6.5b: FFmpeg just failed this source — a VLC attempt on an
            // adaptive playlist with custom headers would be pointless
            // (VLC forwards only User-Agent/Referer, and the same source
            // already failed with the engine that sends them). Warn loudly
            // and end without a retry instead of a second silent failure.
            // The primary kind/class/status ride along so the ladder
            // still routes by them instead of by a bare message.
            if (NeedsAdaptiveRedirect(_currentRequest))
            {
                Log.Write("Skipping VLC fallback for adaptive playlist with custom headers (FFmpeg already failed; VLC forwards only User-Agent/Referer) — host " + HostOf(url));
                RaiseEnded("error", GetString(primaryEnded, "message"), kind, httpStatus);
                return;
            }
            RaiseEngine("LibVLC", "FFmpeg could not play this source. Trying VLC…");
            // G1: the primary may still be sounding after its failure path
            // (OnMediaFailed detaches without pausing) — stop it explicitly
            // so only VLC can sound after the fallback. This is the one
            // path into OpenWithVlc that never stopped the primary: the
            // forced-vlc and previously-failed branches both do.
            try { _primary.Stop(); } catch (Exception ex) { Log.Error("Stopping FFmpeg for a VLC fallback failed", ex); }
            OpenWithVlc(_currentRequest, _lastTimeSeconds, false);
        }

        private void CapRememberedUrls()
        {
            if (_primaryFailedUrls.Count > MaxRememberedUrls) _primaryFailedUrls.Clear();
            if (_bothFailedUrls.Count > MaxRememberedUrls) _bothFailedUrls.Clear();
        }

        private void UpdateLastTime(JsonObject payload)
        {
            var value = payload.GetNamedValue("time", JsonValue.CreateNullValue());
            if (value.ValueType == JsonValueType.Number) _lastTimeSeconds = Math.Max(0, value.GetNumber());
        }

        private void RaiseEngine(string engine, string message)
        {
            var payload = new JsonObject();
            payload.SetNamedValue("engine", JsonValue.CreateStringValue(engine));
            payload.SetNamedValue("message", JsonValue.CreateStringValue(message));
            Raise("player.engine", payload);
        }

        private void RaiseState(string state, string message)
        {
            var payload = new JsonObject();
            payload.SetNamedValue("state", JsonValue.CreateStringValue(state));
            if (message != null) payload.SetNamedValue("message", JsonValue.CreateStringValue(message));
            Raise("player.state", payload);
        }

        private void RaiseEnded(string reason, string message, string errorKind = null, int httpStatus = 0)
        {
            var payload = new JsonObject();
            payload.SetNamedValue("reason", JsonValue.CreateStringValue(reason));
            if (message != null) payload.SetNamedValue("message", JsonValue.CreateStringValue(message));
            // Round A item 2: classification rides every error ended, so
            // PlayerService and the ViewModel ladder route by class
            // instead of by message text.
            if (reason == "error" && !string.IsNullOrEmpty(errorKind))
            {
                payload.SetNamedValue("errorKind", JsonValue.CreateStringValue(errorKind));
                payload.SetNamedValue("errorClass",
                    JsonValue.CreateStringValue(PlaybackErrorClassifier.Classify(errorKind, httpStatus)));
                if (httpStatus > 0)
                    payload.SetNamedValue("httpStatus", JsonValue.CreateNumberValue(httpStatus));
            }
            Raise("player.ended", payload);
        }

        /// <summary>The routing class of an engine ended payload: the
        /// engine's own "errorClass" when present, else classified here
        /// from kind+status (older payload shapes stay routable).</summary>
        private static string ErrorClassOf(JsonObject payload)
        {
            var errorClass = GetString(payload, "errorClass");
            if (!string.IsNullOrEmpty(errorClass)) return errorClass;
            return PlaybackErrorClassifier.Classify(
                GetString(payload, "errorKind"), GetInt(payload, "httpStatus"));
        }

        private void Raise(string type, JsonObject payload)
        {
            payload.SetNamedValue("id", _pageId == null ? JsonValue.CreateNullValue() : JsonValue.CreateStringValue(_pageId));
            EventRaised?.Invoke(type, payload);
        }

        private static string GetString(JsonObject payload, string name)
        {
            var value = payload.GetNamedValue(name, JsonValue.CreateNullValue());
            return value.ValueType == JsonValueType.String ? value.GetString() : null;
        }

        private static int GetInt(JsonObject payload, string name)
        {
            var value = payload.GetNamedValue(name, JsonValue.CreateNullValue());
            return value.ValueType == JsonValueType.Number ? (int)value.GetNumber() : 0;
        }

        // Host only, never the path or query: stream URLs may carry tokens.
        private static string HostOf(string url)
        {
            Uri uri;
            return url != null && Uri.TryCreate(url, UriKind.Absolute, out uri) ? uri.Host : "unknown";
        }

        public void Stop()
        {
            _active = ActiveEngine.None;
            _currentRequest = null;
            _pageId = null;
            // Each stop is guarded on its own: a throw in the FFmpeg stop
            // used to skip the VLC stop below, leaving the other engine
            // sounding after Stop() returned.
            try { _primary.Stop(); } catch (Exception ex) { Log.Error("Stopping FFmpeg failed", ex); }
            if (_vlc != null)
            {
                try { _vlc.Stop(); } catch (Exception ex) { Log.Error("Stopping VLC failed", ex); }
            }
        }

        public void SetPaused(bool paused)
        {
            if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.SetPaused(paused);
            else _primary.SetPaused(paused);
        }

        public void TogglePause()
        {
            if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.TogglePause();
            else _primary.TogglePause();
        }

        public void Seek(double seconds)
        {
            if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.Seek(seconds);
            else _primary.Seek(seconds);
        }

        public void SetVolume(int volume)
        {
            if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.SetVolume(volume);
            else _primary.SetVolume(volume);
        }

        public void SetMute(bool muted)
        {
            if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.SetMute(muted);
            else _primary.SetMute(muted);
        }

        public void SetRate(double rate)
        {
            if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.SetRate(rate);
            else _primary.SetRate(rate);
        }

        public void SetAudioTrack(int trackId)
        {
            if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.SetAudioTrack(trackId);
            else _primary.SetAudioTrack(trackId);
        }

        public void SetSubtitleTrack(int trackId)
        {
            if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.SetSubtitleTrack(trackId);
            else _primary.SetSubtitleTrack(trackId);
        }

        public void SetSubtitleDelay(long milliseconds)
        {
            if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.SetSubtitleDelay(milliseconds);
            else _primary.SetSubtitleDelay(milliseconds);
        }

        public void SetAudioDelay(long milliseconds)
        {
            if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.SetAudioDelay(milliseconds);
            else _primary.SetAudioDelay(milliseconds);
        }

        public void SetAspect(string mode)
        {
            if (_active == ActiveEngine.Vlc && _vlc != null) _vlc.SetAspect(mode);
            else _primary.SetAspect(mode);
        }

        public void SetViewSize(double width, double height)
        {
            _primary.SetViewSize(width, height);
            if (_vlc != null) _vlc.SetViewSize(width, height);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _active = ActiveEngine.None;
            _primary.EventRaised -= OnPrimaryEvent;
            _primary.Dispose();
            if (_vlc != null)
            {
                _vlc.EventRaised -= OnVlcEvent;
                _vlc.Dispose();
                _vlc = null;
            }
            _vlcAttachedPlayer = null;
            _vlcView = null;
        }
    }
}
