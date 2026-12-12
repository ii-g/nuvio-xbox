using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Nuvio.Core;
using Nuvio.Diagnostics;
using Nuvio.Models;
using Nuvio.Services;
using Windows.ApplicationModel.Resources;
using Windows.UI.Core;
using Windows.UI.Xaml;

namespace Nuvio.ViewModels
{
    /// <summary>One row of the subtitles choice menu.</summary>
    internal enum SubtitleMenuKind
    {
        Header,
        Off,
        Track,
        Addon,
        Delay,
    }

    internal sealed class SubtitleMenuItem
    {
        public SubtitleMenuKind Kind { get; set; }
        public string Label { get; set; }
        public string Description { get; set; }
        public bool IsSelected { get; set; }
        public int TrackId { get; set; }
        public SubtitleItem Sub { get; set; }
    }

    /// <summary>One row of the audio choice menu.</summary>
    internal sealed class AudioMenuItem
    {
        public string Label { get; set; }
        public string Description { get; set; }
        public bool IsSelected { get; set; }
        public int TrackId { get; set; }
    }

    /// <summary>One row of the speed choice menu.</summary>
    internal sealed class SpeedMenuItem
    {
        public string Label { get; set; }
        public double Value { get; set; }
        public bool IsSelected { get; set; }
    }

    /// <summary>One row of the aspect-ratio choice menu.</summary>
    internal sealed class AspectMenuItem
    {
        public string Label { get; set; }
        public string Value { get; set; }
        public bool IsSelected { get; set; }
    }

    /// <summary>One row of the sources choice menu (original list order).</summary>
    internal sealed class SourceMenuItem
    {
        public string Label { get; set; }
        public string Description { get; set; }
        public string Badge { get; set; }
        public bool IsSelected { get; set; }
        public int Index { get; set; }
    }

    /// <summary>One row of the subtitle-delay menu.</summary>
    internal sealed class DelayMenuItem
    {
        public string Label { get; set; }
        public string Description { get; set; }
        public double Step { get; set; }
    }

    /// <summary>One row of the episodes choice menu (same season only).</summary>
    internal sealed class EpisodeMenuItem
    {
        public string Label { get; set; }
        public string Description { get; set; }
        public bool IsSelected { get; set; }
        public Video Video { get; set; }
    }

    /// <summary>
    /// Player: the full playback state machine, ported from web/js/views/player.js.
    /// No UI types except DispatcherTimer; constructed on the UI thread. The page
    /// owns the XAML, the ContentDialog menus and focus; this class owns state,
    /// timers, fallback/stall logic, progress, subtitles and next-episode flow.
    /// Playback goes through PlayerService only — never through the engines.
    /// </summary>
    internal sealed class PlayerViewModel : ViewModelBase
    {
        private const int OpenTimeoutSeconds = 35;
        private const int HideControlsMs = 4000;
        // Hide retries per arm: a tick that finds the player transiently
        // not hideable (still loading, or rebuffering on the way to
        // playing) re-arms instead of dying, so the hide lands one
        // interval after the player becomes hideable. 7 retries cover
        // 4s + 7 x 4s = 32s from the arm, inside the 35s open timeout:
        // a player that never becomes ready never re-arms forever.
        private const int HideRetryMax = 7;
        private const int SaveEveryMs = 5000;
        private const int MaxConsecutiveFailures = 3;
        private const int FallbackDelayMs = 1500;
        private const int StallCheckMs = 5000;
        private const int StallTimeoutMs = 15000;
        // A backward seek leaves the forward-only read-ahead window and
        // must reconnect over the network; slow endpoints can need
        // 13-15s for that. Give the seek this long (or until playback
        // passes the target) before stall accumulation resumes.
        private const int StallSeekGraceMs = 30000;
        // F2: a later stall is a new incident, not the second consecutive
        // one, after this much continuous healthy playback — then the
        // counter resets (see OnStallTimerTick).
        private const int StallStableResetMs = 60000;
        private const int SeekStepSeconds = 10;
        private const int ScrubCommitMs = 700;

        private static readonly double[] Speeds = { 0.5, 0.75, 1, 1.25, 1.5, 2 };
        private static readonly string[][] Aspects =
        {
            new[] { "fit", "Fit" },
            new[] { "fill", "Fill (crop)" },
            new[] { "stretch", "Stretch" },
            new[] { "16:9", "16:9" },
            new[] { "4:3", "4:3" },
            new[] { "21:9", "21:9" },
        };
        private static readonly double[] DelaySteps = { -2, -1, -0.5, -0.25, -0.1, 0, 0.1, 0.25, 0.5, 1, 2 };

        private sealed class NextInfo
        {
            public bool AtEnd;
            public int Countdown;
            public Video Video;
            public Meta FullMeta;
        }

        private sealed class NextTarget
        {
            public Meta Full;
            public Video Next;
        }

        private readonly PlayerService _player;
        private readonly StremioService _stremio;
        private readonly ProgressService _progress;
        private readonly AppSettings _settings;
        private readonly NavigationService _navigation;
        private readonly SubtitleService _subtitles;
        private readonly CoreDispatcher _dispatcher;
        private readonly ResourceLoader _strings = ResourceLoader.GetForViewIndependentUse("Resources");

        private readonly DispatcherTimer _openTimer = new DispatcherTimer();
        private readonly DispatcherTimer _hideTimer = new DispatcherTimer();
        private int _hideRetries;
        private readonly DispatcherTimer _stallTimer = new DispatcherTimer();
        private readonly DispatcherTimer _scrubTimer = new DispatcherTimer();
        private readonly DispatcherTimer _fallbackTimer = new DispatcherTimer();
        private readonly DispatcherTimer _nextTimer = new DispatcherTimer();

        private bool _initialised;
        private bool _restart;
        private bool _fallbackToStreams;
        private string _contentId;
        private int? _season;
        private int? _episode;
        private string _videoId;
        private List<StreamItem> _playbackSources = new List<StreamItem>();
        private List<StreamItem> _sources = new List<StreamItem>();
        private Meta _fullMeta;

        private string _playState = "opening";
        private bool _ready;
        private double _duration;
        private double _lastTime;
        private DateTime _lastTimeAt = DateTime.UtcNow;
        private DateTime _lastSavedAt = DateTime.UtcNow;
        private double _rate = 1;
        private string _aspect = "fit";
        private int _bufferingPercent;
        private PlayerTracks _tracks;
        private bool _tracksInitialised;
        private List<SubtitleItem> _addonSubtitles = new List<SubtitleItem>();
        private bool _addonSubtitlesLoaded;
        private Task _addonSubtitlesTask;
        private SubtitleItem _activeAddonSub;
        private List<SubtitleCue> _activeCues;
        private double _subtitleDelay;
        private bool _subtitleChosen;
        private string _currentSubtitleText = string.Empty;
        private bool _ended;
        private bool _failed;
        private bool _closed;
        private bool _suppressEngineStop;
        private int _consecutiveFailures;
        private int _stallReconnects;
        // F2: stall sampling — the last position the stall timer saw, when it
        // saw it, and how much wall time has passed with too little progress.
        private double _stallCheckPosition = double.NaN;
        private DateTime _stallCheckAt = DateTime.UtcNow;
        private double _stallSlowMs;
        // F2: wall time of continuous healthy playback since the last slow
        // sample, and whether the current open is a stall reconnect (set by
        // OnStallTimerTick just before it calls Start; Start consumes it).
        private double _stallHealthyMs;
        private bool _stallReconnectPending;
        // Seek grace for the stall detector: while UtcNow is before
        // _stallSeekGraceUntil and position has not passed the seek
        // target, samples only re-baseline — they never accumulate
        // as slow. Cleared on a new open and once the target passes.
        private DateTime _stallSeekGraceUntil = DateTime.MinValue;
        private double _stallSeekTarget = double.NaN;
        private bool _fallbackNoticeShown;
        private bool _sessionStarted;
        private StreamItem _fallbackTarget;
        // Link-fetching recovery (6.2/6.4): one expired-link refresh in
        // flight at a time; the URL that already spent its one same-source
        // retry; the URL whose one refresh already ran. All three reset
        // when an open succeeds (a later failure is a new episode).
        private bool _refreshInFlight;
        private string _sameSourceRetriedUrl;
        private string _refreshedUrl;
        // Round A: the in-flight refresh was started for an
        // expired-class failure that Hybrid surfaced BEFORE switching
        // engines, so a refresh failure still owes the deferred VLC
        // switch. _fallbackFailureCredit: that deferred switch is
        // the same failure episode, so its failure must not consume
        // a second ladder slot. _playingForCurrentOpen /
        // _openTimerRearmedForPlayback: the ready gate can hold
        // ready while playback advances at 0x0; the open timer
        // re-arms once for that instead of pre-empting the size
        // guard (a stale PlayState from the previous source must
        // not count, hence the per-open flag).
        private bool _expiredRefreshPending;
        private bool _fallbackFailureCredit;
        private bool _playingForCurrentOpen;
        private bool _openTimerRearmedForPlayback;
        private NextInfo _nextInfo;
        private bool _nextDismissed;
        private double? _scrubTarget;
        private int _scrubRepeat;
        private bool _controlsVisible = true;

        private string _sourceLabel = string.Empty;
        private string _loadingText;
        private bool _hasNextSource;
        private Video _nextVideo;
        private string _nextThumbnail;
        private string _nextTitle = string.Empty;
        private int _nextCountdown;
        private string _nextLabel = string.Empty;
        private bool _isNextVisible;
        private string _titleText = string.Empty;
        private string _episodeText = string.Empty;
        private string _positionText = "0:00";
        private string _remainingText = string.Empty;
        private double _fraction;
        private string _scrubPreviewText = "0:00";
        private bool _isScrubbing;
        private string _playPauseGlyph = "\uE768";
        private string _rateText = "1×";
        private string _episodesMenuTitle = string.Empty;

        private double _subtitleFontSize;
        private string _subtitleColorHex;
        private string _subtitleBackground;
        private int _subtitleOffsetPercent;

        /// <summary>Raised with the toast text; the page forwards it to the shell.</summary>
        public event Action<string> ToastRequested;
        /// <summary>Raised before a programmatic navigation (Exit, next
        /// episode, error fallback) so the page can hide an open menu dialog
        /// first: navigating while a ContentDialog is open orphans the dialog
        /// over the next page, and its buttons would call into a disposed
        /// ViewModel. The page hides the dialog synchronously; navigation
        /// then proceeds immediately.</summary>
        public event Action CloseDialogsRequested;
        /// <summary>Raised with a focus hint: "play", "seek", "back", "next", "error".</summary>
        public event Action<string> FocusRequested;
        /// <summary>Raised with the flash glyph ("\uE768" play / "\uE769" pause).</summary>
        public event Action<string> FlashRequested;
        /// <summary>Raised when the subtitle-delay menu must open (again) after a choice.</summary>
        public event EventHandler DelayMenuRequested;

        public PlayerViewModel(PlayerService player, StremioService stremio, ProgressService progress, AppSettings settings, NavigationService navigation)
        {
            _player = player;
            _stremio = stremio;
            _progress = progress;
            _settings = settings;
            _navigation = navigation;
            _subtitles = new SubtitleService(stremio);
            _dispatcher = Window.Current.Dispatcher;

            _loadingText = S("PlayerOpeningStream", "Opening stream…");
            ReadSubtitleStyle();

            _openTimer.Tick += OnOpenTimerTick;
            _hideTimer.Tick += OnHideTimerTick;
            _stallTimer.Tick += OnStallTimerTick;
            _stallTimer.Interval = TimeSpan.FromMilliseconds(StallCheckMs);
            _stallTimer.Start();
            _scrubTimer.Tick += OnScrubTimerTick;
            _fallbackTimer.Tick += OnFallbackTimerTick;
            _nextTimer.Tick += OnNextTimerTick;

            // NOTE (contract): PlayerService carries the payload events for the
            // primitive values as Action<T> — EventHandler<string/int/double>
            // cannot compile (T must derive from EventArgs). PlayerTracks is
            // not EventArgs-derived either, so TracksChanged is Action too.
            // The remaining custom-type events stay EventHandler<T> with
            // EventArgs-derived payloads.
            _player.StateChanged += OnPlayerStateChanged;
            _player.TimeUpdated += OnPlayerTimeUpdated;
            _player.DurationChanged += OnPlayerDurationChanged;
            _player.BufferingChanged += OnPlayerBufferingChanged;
            _player.TracksChanged += OnPlayerTracksChanged;
            _player.Ready += OnPlayerReady;
            _player.Ended += OnPlayerEnded;
            _player.EngineSwitched += OnPlayerEngineSwitched;
            AppEvents.SettingsChanged += OnSettingsChanged;
        }

        // ---------- Public state (bound by the page) ----------

        public Meta Meta { get; private set; }
        public Video Video { get; private set; }
        public bool IsSeries { get; private set; }
        public StreamItem Stream { get; private set; }
        /// <summary>Debrid service (M6), set by the page from MainPage.Current.Debrid. Null until set.</summary>
        public DebridService Debrid { get; set; }
        public List<StreamItem> Sources { get { return _sources; } }
        public bool HasMultipleSources { get { return _sources.Count > 1; } }

        public string PlayState
        {
            get { return _playState; }
            private set
            {
                if (SetProperty(ref _playState, value)) RaisePropertyChanged(nameof(IsPlaying));
            }
        }

        public bool IsPlaying { get { return _playState == "playing"; } }

        public bool Ready
        {
            get { return _ready; }
            private set
            {
                if (SetProperty(ref _ready, value)) RaisePropertyChanged(nameof(IsLoadingVisible));
            }
        }

        public double Duration
        {
            get { return _duration; }
            private set { SetProperty(ref _duration, value); }
        }

        /// <summary>Last position reported by the engine (seconds).</summary>
        public double LastTime { get { return _lastTime; } }

        public double Rate
        {
            get { return _rate; }
            private set { SetProperty(ref _rate, value); }
        }

        public string RateText
        {
            get { return _rateText; }
            private set { SetProperty(ref _rateText, value); }
        }

        public string Aspect
        {
            get { return _aspect; }
            private set { SetProperty(ref _aspect, value); }
        }

        public int BufferingPercent
        {
            get { return _bufferingPercent; }
            private set { SetProperty(ref _bufferingPercent, value); }
        }

        public PlayerTracks Tracks
        {
            get { return _tracks; }
            private set { SetProperty(ref _tracks, value); }
        }

        public bool TracksInitialised
        {
            get { return _tracksInitialised; }
            private set { SetProperty(ref _tracksInitialised, value); }
        }

        public List<SubtitleItem> AddonSubtitles
        {
            get { return _addonSubtitles; }
            private set { SetProperty(ref _addonSubtitles, value); }
        }

        public bool AddonSubtitlesLoaded
        {
            get { return _addonSubtitlesLoaded; }
            private set { SetProperty(ref _addonSubtitlesLoaded, value); }
        }

        public SubtitleItem ActiveAddonSub
        {
            get { return _activeAddonSub; }
            private set { SetProperty(ref _activeAddonSub, value); }
        }

        public double SubtitleDelay
        {
            get { return _subtitleDelay; }
            private set { SetProperty(ref _subtitleDelay, value); }
        }

        public string CurrentSubtitleText
        {
            get { return _currentSubtitleText; }
            private set { SetProperty(ref _currentSubtitleText, value); }
        }

        /// <summary>2.4rem at 100% (web --sub-size), 1rem = 8 epx on Xbox.</summary>
        public double SubtitleFontSize { get { return _subtitleFontSize; } }
        public string SubtitleColorHex { get { return _subtitleColorHex; } }
        /// <summary>"none" | "shadow" | "box" (web .player-subs[data-background]).</summary>
        public string SubtitleBackground { get { return _subtitleBackground; } }
        public int SubtitleOffsetPercent { get { return _subtitleOffsetPercent; } }

        public string SourceLabel
        {
            get { return _sourceLabel; }
            private set { SetProperty(ref _sourceLabel, value); }
        }

        public string LoadingText
        {
            get { return _loadingText; }
            private set { SetProperty(ref _loadingText, value); }
        }

        /// <summary>Loading overlay: opening, not ready, no error box.</summary>
        public bool IsLoadingVisible { get { return !Ready && !HasError; } }

        public bool HasNextSource
        {
            get { return _hasNextSource; }
            private set { SetProperty(ref _hasNextSource, value); }
        }

        public Video NextVideo
        {
            get { return _nextVideo; }
            private set { SetProperty(ref _nextVideo, value); }
        }

        public string NextThumbnail
        {
            get { return _nextThumbnail; }
            private set { SetProperty(ref _nextThumbnail, value); }
        }

        public string NextTitle
        {
            get { return _nextTitle; }
            private set { SetProperty(ref _nextTitle, value); }
        }

        public int NextCountdown
        {
            get { return _nextCountdown; }
            private set
            {
                if (SetProperty(ref _nextCountdown, value))
                {
                    NextLabel = string.Format(CultureInfo.InvariantCulture,
                        S("PlayerNextEpisodeLabel", "Next Episode · {0}s"), value);
                }
            }
        }

        public string NextLabel
        {
            get { return _nextLabel; }
            private set { SetProperty(ref _nextLabel, value); }
        }

        public bool IsNextVisible
        {
            get { return _isNextVisible; }
            private set { SetProperty(ref _isNextVisible, value); }
        }

        public string TitleText
        {
            get { return _titleText; }
            private set { SetProperty(ref _titleText, value); }
        }

        public string EpisodeText
        {
            get { return _episodeText; }
            private set { SetProperty(ref _episodeText, value); }
        }

        public string LoadingLogoUrl { get { return Meta != null ? Meta.Logo : null; } }
        public string BackdropUrl { get { return Meta != null ? Meta.Background : null; } }

        public string PositionText
        {
            get { return _positionText; }
            private set { SetProperty(ref _positionText, value); }
        }

        public string RemainingText
        {
            get { return _remainingText; }
            private set { SetProperty(ref _remainingText, value); }
        }

        public double Fraction
        {
            get { return _fraction; }
            private set { SetProperty(ref _fraction, value); }
        }

        public string ScrubPreviewText
        {
            get { return _scrubPreviewText; }
            private set { SetProperty(ref _scrubPreviewText, value); }
        }

        public bool IsScrubbing
        {
            get { return _isScrubbing; }
            private set { SetProperty(ref _isScrubbing, value); }
        }

        public bool HasScrubTarget { get { return _scrubTarget.HasValue; } }

        /// <summary>Play icon when paused, pause icon when playing (web setIcon).</summary>
        public string PlayPauseGlyph
        {
            get { return _playPauseGlyph; }
            private set { SetProperty(ref _playPauseGlyph, value); }
        }

        public string EpisodesMenuTitle
        {
            get { return _episodesMenuTitle; }
            private set { SetProperty(ref _episodesMenuTitle, value); }
        }

        public bool ControlsVisible
        {
            get { return _controlsVisible; }
            private set { SetProperty(ref _controlsVisible, value); }
        }

        /// <summary>Set by the page while any ContentDialog menu is open; blocks auto-hide.</summary>
        public bool MenuOpen { get; set; }

        public bool Closed { get { return _closed; } }

        private string S(string key, string fallback)
        {
            var text = _strings.GetString(key);
            return string.IsNullOrEmpty(text) ? fallback : text;
        }

        public void RequestToast(string message)
        {
            var handler = ToastRequested;
            if (handler != null) handler(message);
        }

        /// <summary>D4: asks the page to hide any open menu dialog before a
        /// programmatic navigation. A no-op when no dialog is open.</summary>
        private void CloseDialogsBeforeNavigation()
        {
            var handler = CloseDialogsRequested;
            if (handler != null) handler();
        }

        private void RaiseFocus(string hint)
        {
            var handler = FocusRequested;
            if (handler != null) handler(hint);
        }

        private void RaiseFlash(string glyph)
        {
            var handler = FlashRequested;
            if (handler != null) handler(glyph);
        }

        private void RaiseDelayMenuRequested()
        {
            var handler = DelayMenuRequested;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        // ---------- Init / start ----------

        public void Init(PlayerNavigation param)
        {
            if (_initialised || param == null || param.Meta == null || param.Stream == null) return;
            _initialised = true;
            Meta = param.Meta;
            Video = param.Video;
            _restart = param.Restart;
            _fallbackToStreams = param.FallbackToStreams;
            TitleText = Meta.Name ?? string.Empty;
            RaisePropertyChanged(nameof(LoadingLogoUrl));
            RaisePropertyChanged(nameof(BackdropUrl));

            var video = param.Video;
            _contentId = Meta.Id;
            _videoId = Meta.Id;
            int? season = null;
            int? episode = null;
            if (video != null)
            {
                _videoId = video.Id ?? Meta.Id;
                if (Meta.Type != "movie")
                {
                    EpisodeText = JoinNonEmpty(" · ", Formatting.FormatEpisodeCode(video.Season, video.Episode),
                        !string.IsNullOrEmpty(video.Name) ? video.Name : video.Title);
                }
                if (Meta.Type != "movie")
                {
                    season = video.Season;
                    episode = video.Episode;
                    // Video.Season/Episode are non-nullable ints (0 when unset);
                    // a colon id with both at 0 means the numbers were never
                    // parsed (web: video.season == null) — parse the id.
                    if (video.Season == 0 && video.Episode == 0
                        && !string.IsNullOrEmpty(video.Id) && video.Id.IndexOf(':') >= 0)
                    {
                        var parsed = ProgressService.ParseVideoId(video.Id, Meta.Type);
                        if (parsed.Season.HasValue)
                        {
                            season = parsed.Season;
                            episode = parsed.Episode;
                            _contentId = parsed.ContentId;
                        }
                    }
                }
            }
            _season = season;
            _episode = episode;
            IsSeries = Meta.Type != "movie" && video != null && season.HasValue;
            RaisePropertyChanged(nameof(IsSeries));

            var list = param.Streams ?? new List<StreamItem> { param.Stream };
            _sources = list;
            RaisePropertyChanged(nameof(Sources));
            RaisePropertyChanged(nameof(HasMultipleSources));
            _playbackSources = BuildPlaybackSources(list);

            var startAt = _restart || !_settings.GetBool("resumePlayback", true)
                ? 0
                : _progress.ResumeSeconds(_contentId, _season, _episode);
            // 6.1: the saved duration may be shorter than the saved
            // position (a stale or corrupt entry), so clamp the resume
            // point to the known duration instead of asking for a seek
            // past the end of the file. The stream itself clamps the
            // final seek as well — this only keeps the request honest.
            var entry = _progress.GetProgress(_contentId, _season, _episode);
            if (startAt > 0 && entry != null && entry.Duration > 0)
            {
                var limit = entry.Duration / 1000.0 - 1;
                if (startAt > limit)
                {
                    Log.Write("Resume point clamped from " + startAt.ToString("F1", CultureInfo.InvariantCulture) + "s to " + Math.Max(0, limit).ToString("F1", CultureInfo.InvariantCulture) + "s (known duration " + (entry.Duration / 1000.0).ToString("F1", CultureInfo.InvariantCulture) + "s)");
                    startAt = Math.Max(0, limit);
                }
            }
            if (startAt > 0)
            {
                RequestToast(string.Format(CultureInfo.InvariantCulture,
                    S("PlayerResumingFrom", "Resuming from {0}"), Formatting.FormatClock(startAt)));
            }
            Start(param.Stream, startAt);
            ShowControls(null);
        }

        /// <summary>Chosen stream first, the rest lightest-first by PlaybackScore.</summary>
        private static List<StreamItem> BuildPlaybackSources(List<StreamItem> list)
        {
            if (list.Count <= 1) return new List<StreamItem>(list);
            var rest = new List<StreamEntry>();
            for (var i = 1; i < list.Count; i++)
            {
                rest.Add(new StreamEntry
                {
                    Stream = list[i],
                    Info = StreamAnalysis.DescribeStream(list[i], list[i].AddonName ?? ""),
                    // SortForPlayback only reads Stream/Info; the serving
                    // addon is known here by URL/name only, not as an Addon.
                    Addon = null,
                    Order = i,
                });
            }
            var sorted = StreamAnalysis.SortForPlayback(rest);
            var result = new List<StreamItem> { list[0] };
            foreach (var entry in sorted) result.Add(entry.Stream);
            return result;
        }

        public void Start(StreamItem target, double at)
        {
            StopTimer(_openTimer);
            StopTimer(_fallbackTimer);
            _failed = false;
            Report("stop");
            Stream = target;
            Ready = false;
            _ended = false;
            TracksInitialised = false;
            BufferingPercent = 0;
            ErrorMessage = null;
            LoadingText = S("PlayerOpeningStream", "Opening stream…");
            var info = StreamAnalysis.DescribeStream(target, target.AddonName ?? "");
            SourceLabel = JoinNonEmpty(" · ", target.AddonName, info != null ? info.Resolution : null);
            // 6.1: never ask for a start past the known duration — a seek
            // past the end of the file is what produced the 416s in log 36.
            // Duration belongs to this video (a new video gets a new
            // ViewModel), so the clamp cannot borrow another film's length.
            if (Duration > 1 && at > Duration - 1)
            {
                Log.Write("Start position clamped from " + at.ToString("F1", CultureInfo.InvariantCulture) + "s to " + (Duration - 1).ToString("F1", CultureInfo.InvariantCulture) + "s (known duration " + Duration.ToString("F1", CultureInfo.InvariantCulture) + "s)");
                at = Duration - 1;
            }
            _lastTime = at;
            _lastTimeAt = DateTime.UtcNow;
            _lastSavedAt = DateTime.UtcNow;
            _playingForCurrentOpen = false;
            _openTimerRearmedForPlayback = false;
            _fallbackFailureCredit = false;
            // F2: a new open restarts the stall baseline (the old position
            // belongs to the previous source).
            _stallCheckPosition = double.NaN;
            _stallSlowMs = 0;
            _stallSeekGraceUntil = DateTime.MinValue;
            _stallSeekTarget = double.NaN;
            // Stall counter: a reconnect after a stall keeps the counter (so
            // a second stall escalates to the next source); any other open
            // resets it — a user re-open is a fresh viewing, not a
            // consecutive stall.
            if (_stallReconnectPending) _stallReconnectPending = false;
            else
            {
                _stallReconnects = 0;
                _stallHealthyMs = 0;
            }
            _player.Open(target, at);
            _openTimer.Interval = TimeSpan.FromSeconds(OpenTimeoutSeconds);
            _openTimer.Start();
            _player.SetAspect(Aspect);
            if (Rate != 1) _player.SetRate(Rate);
            RaisePropertyChanged(nameof(IsLoadingVisible));
            RenderTimeline();
        }

        // ---------- Engine events ----------

        private void Dispatch(Action action)
        {
            if (_dispatcher.HasThreadAccess) action();
            else
            {
                var _ = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action());
            }
        }

        private void OnPlayerStateChanged(string state)
        {
            Dispatch(() => HandleStateChanged(state));
        }

        private void HandleStateChanged(string state)
        {
            if (_failed || _closed) return;
            var was = PlayState;
            PlayState = state;
            if (state == "playing") _playingForCurrentOpen = true;
            if (state == "playing" || state == "paused")
            {
                _lastTimeAt = DateTime.UtcNow;
                PlayPauseGlyph = state == "playing" ? "\uE769" : "\uE768";
                if (state == "paused")
                {
                    ShowControls(null);
                    Save(true);
                    Report("pause");
                }
                else
                {
                    ScheduleHide();
                    if (was == "paused") Report("resume");
                }
            }
            if (state == "buffering") LoadingText = S("PlayerReconnecting", "Reconnecting…");
            UpdateLoading();
            if (ControlsVisible) RenderTimeline();
            RenderSubtitles();
        }

        private void OnPlayerTimeUpdated(object sender, PlayerTimeEventArgs e)
        {
            Dispatch(() =>
            {
                if (_closed) return;
                _lastTime = e.Time;
                _lastTimeAt = DateTime.UtcNow;
                if (e.Duration > 0 && Duration <= 0) Duration = e.Duration;
                MaybeOfferNext();
                MaybeSave();
                if (ControlsVisible) RenderTimeline();
                RenderSubtitles();
            });
        }

        private void OnPlayerDurationChanged(double duration)
        {
            Dispatch(() =>
            {
                if (!_closed) Duration = duration;
            });
        }

        private void OnPlayerBufferingChanged(int percent)
        {
            Dispatch(() =>
            {
                if (_closed) return;
                BufferingPercent = percent;
                UpdateLoading();
            });
        }

        private void OnPlayerTracksChanged(PlayerTracks tracks)
        {
            Dispatch(() =>
            {
                if (_closed) return;
                Tracks = tracks;
                var audio = tracks != null && tracks.Audio != null ? tracks.Audio : new List<PlayerTrack>();
                var subs = tracks != null && tracks.Subtitles != null ? tracks.Subtitles : new List<PlayerTrack>();
                if (!TracksInitialised && (audio.Count > 0 || subs.Count > 0))
                {
                    TracksInitialised = true;
                    ApplyTrackPreferences();
                }
            });
        }

        private void OnPlayerReady(object sender, EventArgs e)
        {
            Dispatch(() =>
            {
                if (_failed || _closed) return;
                StopTimer(_openTimer);
                Ready = true;
                // 6.7: an open that lands after failures closes the
                // episode — say so, and clear the per-episode retry and
                // refresh markers so a later failure starts fresh.
                if (_consecutiveFailures > 0)
                {
                    Log.Write("Recovery: open succeeded after " + _consecutiveFailures + " consecutive failure(s)");
                }
                _consecutiveFailures = 0;
                _sameSourceRetriedUrl = null;
                _refreshedUrl = null;
                _expiredRefreshPending = false;
                _fallbackFailureCredit = false;
                // Stall counter is NOT reset here: OnPlayerReady fires for a
                // stall reconnect too, and resetting it made every stall
                // look like the first one forever (log 37: two reconnects
                // to the same URL, TryNextSource never reached). Start()
                // owns the reset instead — reconnects keep the counter,
                // other opens reset it.
                // F2: readiness restarts the stall baseline as well (a
                // re-open after a stall must not inherit the old sample).
                _stallCheckPosition = double.NaN;
                _stallSlowMs = 0;
                Report("start");
                UpdateLoading();
                RenderTimeline();
                RenderSubtitles();
                RaiseFocus("play");
                ScheduleHide();
                if (_settings.GetBool("autoSelectSubtitles", false))
                {
                    var _ = LoadAddonSubtitlesAsync(false);
                }
            });
        }

        private void OnPlayerEnded(object sender, PlayerEndedEventArgs e)
        {
            Dispatch(() =>
            {
                if (_closed) return;
                if (e.Reason == "eof")
                {
                    _ended = true;
                    Save(true, finished: true);
                    Report("stop");
                    if (IsSeries && _settings.GetBool("autoplayNext", true) && !_nextDismissed)
                    {
                        var _ = StartNextCountdownAsync(true);
                    }
                    else
                    {
                        Exit();
                    }
                    return;
                }
                TryNextSource(e.Message, failureKind: e.ErrorKind ?? "ended",
                    errorClass: e.ErrorClass, httpStatus: e.HttpStatus);
            });
        }

        private void OnPlayerEngineSwitched(object sender, PlayerEngineEventArgs e)
        {
            Dispatch(() =>
            {
                if (_closed) return;
                // Round A item 4: an engine switch starts a new open
                // with its own guard (FFmpeg 30s, then VLC 30s), so
                // the 35s ViewModel open timeout re-arms here instead
                // of pre-empting VLC ~5s after the switch and opening
                // the next source while VLC is still opening. Only
                // while not ready: a mid-playback switch is not an
                // open, and Ready already stopped the timer.
                if (!Ready && !_failed)
                {
                    StopTimer(_openTimer);
                    _openTimer.Interval = TimeSpan.FromSeconds(OpenTimeoutSeconds);
                    _openTimer.Start();
                    Log.Write("Recovery: open timeout re-armed on engine switch to " + e.Engine);
                }
                if (e.Engine == "LibVLC")
                {
                    RequestToast(string.IsNullOrEmpty(e.Message)
                        ? S("PlayerSwitchedToVlc", "Switched to VLC playback.")
                        : e.Message);
                }
            });
        }

        private void OnSettingsChanged(object sender, SettingsChangedEventArgs e)
        {
            Dispatch(() =>
            {
                ReadSubtitleStyle();
                RaisePropertyChanged(nameof(SubtitleFontSize));
                RaisePropertyChanged(nameof(SubtitleColorHex));
                RaisePropertyChanged(nameof(SubtitleBackground));
                RaisePropertyChanged(nameof(SubtitleOffsetPercent));
            });
        }

        private void ReadSubtitleStyle()
        {
            _subtitleFontSize = 19.2 * _settings.GetInt("subtitleSize", 100) / 100.0;
            _subtitleColorHex = _settings.GetString("subtitleColor", "#ffffff");
            _subtitleBackground = _settings.GetString("subtitleBackground", "none");
            _subtitleOffsetPercent = _settings.GetInt("subtitleOffset", 8);
        }

        private void UpdateLoading()
        {
            if (_failed) return;
            // BufferingPercent is the fraction buffered ahead for the current
            // segment, not the fraction of the whole file: it rarely reaches
            // 100% while playing, so it must not drive the spinner. Show the
            // percentage only while opening.
            if (!Ready && BufferingPercent > 0 && BufferingPercent < 100)
            {
                LoadingText = string.Format(CultureInfo.InvariantCulture,
                    S("PlayerBuffering", "Buffering… {0}%"), BufferingPercent);
            }
        }

        // ---------- Fallback / stall ----------

        private void OnOpenTimerTick(object sender, object e)
        {
            StopTimer(_openTimer);
            if (_closed || Ready || _failed) return;
            // Round A item 5: playback is advancing but the ready
            // gate is held at 0x0 — the engine's 30s size guard owns
            // the outcome (ready on size, or VideoSizeZero to VLC,
            // whose switch re-arms this timer). Re-arm once instead
            // of consuming a ladder slot under the guard; the second
            // expiry still ladders, so nothing hangs forever.
            if (_playingForCurrentOpen && !_openTimerRearmedForPlayback)
            {
                _openTimerRearmedForPlayback = true;
                _openTimer.Interval = TimeSpan.FromSeconds(OpenTimeoutSeconds);
                _openTimer.Start();
                Log.Write("Recovery: open timeout re-armed once (playback advancing, ready gate held)");
                return;
            }
            TryNextSource(S("PlayerNoResponse",
                "The player did not respond. Check the stream link or network, then retry or choose another source."),
                failureKind: "timeout", errorClass: "transient");
        }

        private void OnFallbackTimerTick(object sender, object e)
        {
            StopTimer(_fallbackTimer);
            if (_closed || _failed || _fallbackTarget == null) return;
            var target = _fallbackTarget;
            _fallbackTarget = null;
            Start(target, Ready ? CurrentTime() : _lastTime);
        }

        private void OnStallTimerTick(object sender, object e)
        {
            if (_closed || _failed || !Ready || PlayState != "playing")
            {
                // No baseline while not playing: a pause (or a fresh open)
                // must not count its frozen position as a stall.
                _stallCheckPosition = double.NaN;
                _stallSlowMs = 0;
                return;
            }
            // F2: measure position progress, not event arrival. The old check
            // ((UtcNow - _lastTimeAt) < 15s) could never fire during slow
            // playback: player.time events arrive steadily (~40/10s) even at
            // 0.089x, so _lastTimeAt was always fresh. _lastTime is the last
            // reported position (never wall-clock extrapolated, unlike
            // CurrentTime()), so its delta over wall time is the true rate.
            var now = DateTime.UtcNow;
            var position = _lastTime;
            // Seek grace: a seek still in flight (position has not
            // passed the target) only re-baselines. Without this the
            // first post-seek sample compared against the pre-seek
            // position, counted the whole interval as slow, and the
            // detector reconnected ~12s after a backward seek —
            // pre-empting a network reconnect that needs 13-15s on
            // slow endpoints.
            if (now < _stallSeekGraceUntil &&
                (double.IsNaN(_stallSeekTarget) || position < _stallSeekTarget + 0.5))
            {
                _stallCheckPosition = position;
                _stallCheckAt = now;
                _stallSlowMs = 0;
                return;
            }
            _stallSeekGraceUntil = DateTime.MinValue;
            _stallSeekTarget = double.NaN;
            if (double.IsNaN(_stallCheckPosition))
            {
                _stallCheckPosition = position;
                _stallCheckAt = now;
                return;
            }
            var wallMs = (now - _stallCheckAt).TotalMilliseconds;
            var progressSeconds = position - _stallCheckPosition;
            _stallCheckPosition = position;
            _stallCheckAt = now;
            if (wallMs <= 0) return;
            // A backward jump the seek path did not announce (engine
            // repositioning, resume correction) is a new baseline,
            // not slow playback: never accumulate it as a stall.
            if (progressSeconds < -0.5)
            {
                _stallSlowMs = 0;
                _stallHealthyMs = 0;
                return;
            }
            // Half the requested rate: a 1x stream crawling at 0.089x trips
            // it, while a deliberate 0.5x speed does not.
            var expected = Rate > 0 ? Rate : 1;
            if (progressSeconds / (wallMs / 1000.0) >= 0.5 * expected)
            {
                _stallSlowMs = 0;
                // Stable playback: after 60s at full rate, a later stall is
                // a new incident — reset the counter so it does not escalate
                // on a stall an hour later for an unrelated cause.
                _stallHealthyMs += wallMs;
                if (_stallHealthyMs >= StallStableResetMs)
                {
                    _stallReconnects = 0;
                    _stallHealthyMs = 0;
                    Log.Write("Stall counter reset after 60s stable playback");
                }
                return;
            }
            _stallSlowMs += wallMs;
            _stallHealthyMs = 0;
            if (_stallSlowMs < StallTimeoutMs) return;
            _stallSlowMs = 0;
            // Decisive decoder check: snapshot the actual decoder at the
            // stall moment, so a mid-film switch shows in the next log.
            // (FFmpeg's own SLOW line already carries one; this is the
            // stall detector's own snapshot — the only one VLC ever gets,
            // since VLC has no slow-rate logging of its own.)
            _player.LogActiveDecoder("stall");
            if (_stallReconnects < 1)
            {
                _stallReconnects++;
                LoadingText = S("PlayerReconnecting", "Reconnecting…");
                RequestToast(S("PlayerStalledReconnecting", "Stream stalled. Reconnecting…"));
                _stallReconnectPending = true;
                // Round A item 1: forget remembered failures first,
                // so the reconnect re-tries FFmpeg in auto instead of
                // being refused or routed straight to VLC.
                if (Stream != null) _player.ForgetUrl(Stream.Url);
                // Reconnect from the last reported position, not
                // CurrentTime(): extrapolation runs past the frozen
                // position by the whole stall duration.
                Start(Stream, _lastTime);
            }
            else
            {
                // The stall already reconnected once: a same-source retry
                // here would be a third attempt at a stalling link.
                TryNextSource(S("PlayerStalledTryNext", "The stream stalled. Trying the next available source."),
                    allowSameSourceRetry: false, failureKind: "stall");
            }
        }

        /// <summary>Recovery ladder (6.2/6.4/6.7 + Round A items 1-2):
        /// one entry point for every open failure. The counter
        /// increments once here and only here, so every step below
        /// consumes one of the 3 slots — except the deferred VLC
        /// switch after a failed expired-link refresh, which is the
        /// same episode the refresh already counted
        /// (_fallbackFailureCredit). Routing is by error class:
        ///   expired   — refresh/re-resolve the link first; if that
        ///               cannot run or produces nothing, the deferred
        ///               engine switch runs, then the next source.
        ///   permanent — switch/advance immediately: no refresh, no
        ///               same-source retry on a proven-dead link or
        ///               unsupported decoder.
        ///   transient — retry the same source (same engine, via
        ///               ForgetUrl) first, then refresh, then advance.
        ///               OpenTimeout is the exception: the open just
        ///               spent its full 30s guard, so a same-source
        ///               retry replays the identical wait; it goes
        ///               straight to refresh/advance instead.
        ///   unknown   — legacy order: refresh if credentialed, one
        ///               same-source retry, then the next source.
        /// A stall failure skips the retry — the stall already
        /// reconnected once.</summary>
        private void TryNextSource(string reason, bool allowSameSourceRetry = true, string failureKind = "ended",
            string errorClass = null, int httpStatus = 0)
        {
            if (_closed || _failed) return;
            Log.Write("Recovery: TryNextSource (" + failureKind + ", class=" + (errorClass ?? "unknown") +
                (httpStatus > 0 ? ", http=" + httpStatus : string.Empty) +
                ") failures=" + _consecutiveFailures + " host=" + HostOf(Stream != null ? Stream.Url : null));
            if (_fallbackFailureCredit)
            {
                _fallbackFailureCredit = false;
                Log.Write("Recovery: deferred engine-switch failure shares the expired-link episode; no extra ladder slot");
            }
            else
            {
                _consecutiveFailures++;
            }
            if (_consecutiveFailures >= MaxConsecutiveFailures)
            {
                _player.Stop();
                ShowError((string.IsNullOrEmpty(reason) ? S("PlayerStreamCouldNotBePlayed", "This stream could not be played.") : reason)
                    + " " + string.Format(CultureInfo.InvariantCulture,
                        S("PlayerTriedSources", "Tried {0} sources without success."), _consecutiveFailures));
                return;
            }
            if (errorClass == "expired")
            {
                if (TryStartLinkRefresh(expiredClass: true)) return;
                if (TryDeferredEngineFallback()) return;
                ScheduleNextSource(reason);
                return;
            }
            if (errorClass == "permanent")
            {
                ScheduleNextSource(reason);
                return;
            }
            if (errorClass == "transient")
            {
                var openTimeout = failureKind == "OpenTimeout" ||
                    failureKind == "VlcOpenTimeout" || failureKind == "timeout";
                if (openTimeout)
                    Log.Write("Recovery: open timeout; skipping same-source retry");
                else if (allowSameSourceRetry && TryStartSameSourceRetry()) return;
                if (TryStartLinkRefresh(expiredClass: false)) return;
                ScheduleNextSource(reason);
                return;
            }
            if (TryStartLinkRefresh(expiredClass: false)) return;
            if (allowSameSourceRetry && TryStartSameSourceRetry()) return;
            ScheduleNextSource(reason);
        }

        /// <summary>Runs the VLC switch Hybrid deferred behind the
        /// expired-link refresh. On success the switch's own failure
        /// shares this episode's ladder slot (see TryNextSource).</summary>
        private bool TryDeferredEngineFallback()
        {
            if (!_player.TryFallbackToVlc()) return false;
            _fallbackFailureCredit = true;
            Log.Write("Recovery: running deferred engine switch after expired-link refresh");
            return true;
        }

        /// <summary>6.4: schedules one retry of the same source after the
        /// normal 1.5s fallback delay, reusing the fallback timer. Returns
        /// false when the retry does not apply (no current source, or this
        /// URL already spent its one retry). The stall counter is preserved
        /// across the retry (see OnFallbackTimerTick → Start).</summary>
        private bool TryStartSameSourceRetry()
        {
            var current = Stream;
            if (current == null || string.IsNullOrEmpty(current.Url)) return false;
            if (string.Equals(_sameSourceRetriedUrl, current.Url, StringComparison.Ordinal)) return false;
            _sameSourceRetriedUrl = current.Url;
            _stallReconnectPending = true;
            // Round A item 1: forget remembered engine failures, so
            // the retry genuinely re-tries FFmpeg in auto instead of
            // being refused (both-failed) or routed straight to VLC
            // (primary-failed) without opening anything.
            _player.ForgetUrl(current.Url);
            Log.Write("Recovery: retrying same source once in " + FallbackDelayMs + "ms (host " + HostOf(current.Url) + ")");
            _fallbackTarget = current;
            _fallbackTimer.Interval = TimeSpan.FromMilliseconds(FallbackDelayMs);
            _fallbackTimer.Start();
            return true;
        }

        /// <summary>Tail of TryNextSource: moves to the next playable
        /// source after the current one. Used directly by the refresh
        /// failure path — no second counter increment.</summary>
        private void ScheduleNextSource(string reason)
        {
            var currentIndex = _playbackSources.FindIndex(s => s.Url == Stream.Url);
            var next = _playbackSources.Skip(currentIndex + 1).FirstOrDefault(s => StreamAnalysis.IsPlayable(s));
            if (next == null)
            {
                _player.Stop();
                ShowError(string.IsNullOrEmpty(reason)
                    ? S("PlayerStreamCouldNotBePlayed", "This stream could not be played.")
                    : reason);
                return;
            }
            Save(true);
            if (!_fallbackNoticeShown)
            {
                _fallbackNoticeShown = true;
                RequestToast(S("PlayerSourceFailed", "This source failed. Trying the next available source."));
            }
            Log.Write("Recovery: moving to next source (host " + HostOf(next.Url) + ")");
            // A different source is a fresh stall context: the retry's
            // preserved counter must not leak into it.
            _stallReconnectPending = false;
            _fallbackTarget = next;
            _fallbackTimer.Interval = TimeSpan.FromMilliseconds(FallbackDelayMs);
            _fallbackTimer.Start();
        }

        /// <summary>6.2b: starts one expired-link refresh for the current
        /// source. Returns true when the refresh owns the outcome (started,
        /// or one is already in flight) — the caller must not schedule
        /// anything else. Returns false when no refresh applies (no signed
        /// link, or this URL already refreshed once — the once-per-URL
        /// guard). Round A: a Debrid-resolved torrent link also
        /// qualifies even without credential-shaped query keys: it
        /// came from the 15-minute resolve cache, so re-resolving is
        /// the refresh. expiredClass marks a refresh Hybrid deferred
        /// an engine switch behind (see TryDeferredEngineFallback).</summary>
        private bool TryStartLinkRefresh(bool expiredClass)
        {
            var current = Stream;
            if (current == null || string.IsNullOrEmpty(current.Url)) return false;
            var debridResolved = !string.IsNullOrEmpty(current.InfoHash) && Debrid != null;
            if (!UrlLooksCredentialed(current.Url) && !debridResolved) return false;
            if (string.Equals(_refreshedUrl, current.Url, StringComparison.Ordinal)) return false;
            if (_refreshInFlight) return true;
            _refreshInFlight = true;
            _expiredRefreshPending = expiredClass;
            _refreshedUrl = current.Url;
            Log.Write("Recovery: refreshing expired link (host " + HostOf(current.Url) + ")");
            var _ = RefreshExpiredLinkAsync(current, Ready ? CurrentTime() : _lastTime);
            return true;
        }

        /// <summary>6.2b: drops the addon's cached stream list, re-fetches
        /// it, matches the same result, and re-opens it from the saved
        /// position. Any failure — no addon, no match, a torrent that
        /// cannot be re-resolved — falls through without consuming
        /// another counter slot: to the deferred engine switch when
        /// this refresh preceded one (Round A item 1), else to the
        /// next source.</summary>
        private async Task RefreshExpiredLinkAsync(StreamItem failed, double resumeAt)
        {
            // Captured, not read at failure time: the finally below
            // can run before the dispatched failure handler.
            var expiredRefresh = _expiredRefreshPending;
            try
            {
                // Round A item 1: drop the Debrid resolve-cache entry
                // for the failed item up front, so the dead link
                // cannot be served again even if this refresh fails
                // before re-resolving. (ResolveTorrentFreshAsync also
                // drops and rewrites its own entry.)
                if (Debrid != null) Debrid.ForgetCachedResolve(failed, _season, _episode);
                // 6.2a: drop the cached list first, so the fetch below
                // re-asks the addon instead of returning the same expired
                // links. (A Handler addon has no transport URL and no cache
                // entry; InvalidateStreams no-ops for it.)
                StremioService.InvalidateStreams(Meta.Type, _videoId, failed.AddonUrl);
                Log.Write("Recovery: stream cache invalidated for the failed source's addon");
                var addon = _stremio.EnabledAddons().FirstOrDefault(a => a.TransportUrl == failed.AddonUrl);
                if (addon == null)
                {
                    Log.Write("Recovery: link refresh found no addon for the failed source");
                    Dispatch(() => { if (!_closed) RefreshFailed(expiredRefresh); });
                    return;
                }
                var fresh = await _stremio.FetchStreamsAsync(addon, Meta.Type, _videoId).ConfigureAwait(false);
                if (_closed) return;
                var match = fresh != null ? fresh.FirstOrDefault(s => MatchesRefreshed(s, failed)) : null;
                if (match == null)
                {
                    Log.Write("Recovery: link refresh found no matching source");
                    Dispatch(() => { if (!_closed) RefreshFailed(expiredRefresh); });
                    return;
                }
                // A torrent result must be re-resolved against the provider
                // (the cached direct link just failed); a direct link is
                // used as returned. Only when a debrid account is connected
                // — without one, a torrent match cannot be played.
                if (!string.IsNullOrEmpty(match.InfoHash))
                {
                    var resolved = await TryResolveRefreshedTorrentAsync(match).ConfigureAwait(false);
                    if (_closed) return;
                    if (resolved == null)
                    {
                        Log.Write("Recovery: link refresh could not re-resolve the torrent");
                        Dispatch(() => { if (!_closed) RefreshFailed(expiredRefresh); });
                        return;
                    }
                    match = resolved;
                }
                Log.Write("Recovery: link refreshed (host " + HostOf(match.Url) + "); resuming at " + resumeAt.ToString("F1", CultureInfo.InvariantCulture) + "s");
                var refreshed = match;
                Dispatch(() =>
                {
                    if (_closed) return;
                    ReplaceSourceInPlace(failed, refreshed);
                    // Same source re-opened: keep the stall counter, as
                    // the same-source retry does.
                    _stallReconnectPending = true;
                    _expiredRefreshPending = false;
                    // The refreshed link may be the same URL string;
                    // forget remembered failures for both spellings so
                    // it re-tries FFmpeg instead of starting on VLC.
                    _player.ForgetUrl(failed.Url);
                    _player.ForgetUrl(refreshed.Url);
                    Start(refreshed, resumeAt);
                });
            }
            catch (Exception ex)
            {
                Log.Error("Link refresh failed", ex);
                Dispatch(() => { if (!_closed) RefreshFailed(expiredRefresh); });
            }
            finally
            {
                _refreshInFlight = false;
            }
        }

        /// <summary>Refresh produced no new link: run the engine
        /// switch the refresh preceded (expired-class failures only),
        /// else advance to the next source. No extra counter slot
        /// either way. UI thread (via Dispatch).</summary>
        private void RefreshFailed(bool expiredRefresh)
        {
            _expiredRefreshPending = false;
            if (expiredRefresh && TryDeferredEngineFallback()) return;
            ScheduleNextSource(null);
        }

        /// <summary>6.2b: does a freshly fetched result describe the same
        /// source that just failed? Torrents match on infoHash+fileIdx
        /// (playability is not required — the match may need re-resolving);
        /// direct links match on the stable filename, then binge group+name.</summary>
        private static bool MatchesRefreshed(StreamItem candidate, StreamItem failed)
        {
            if (candidate == null || failed == null) return false;
            if (!string.IsNullOrEmpty(failed.InfoHash) || !string.IsNullOrEmpty(candidate.InfoHash))
            {
                return string.Equals(candidate.InfoHash, failed.InfoHash, StringComparison.Ordinal) &&
                    candidate.FileIdx == failed.FileIdx;
            }
            if (!StreamAnalysis.IsPlayable(candidate)) return false;
            var candidateFilename = candidate.BehaviorHints != null ? candidate.BehaviorHints.Filename : null;
            var failedFilename = failed.BehaviorHints != null ? failed.BehaviorHints.Filename : null;
            if (!string.IsNullOrEmpty(candidateFilename) && !string.IsNullOrEmpty(failedFilename))
            {
                return string.Equals(candidateFilename, failedFilename, StringComparison.Ordinal);
            }
            var candidateGroup = candidate.BehaviorHints != null ? candidate.BehaviorHints.BingeGroup : null;
            var failedGroup = failed.BehaviorHints != null ? failed.BehaviorHints.BingeGroup : null;
            return !string.IsNullOrEmpty(candidateGroup) && string.Equals(candidateGroup, failedGroup, StringComparison.Ordinal) &&
                string.Equals(candidate.Name, failed.Name, StringComparison.Ordinal);
        }

        /// <summary>6.2b: re-resolves a refreshed torrent result without
        /// touching the debrid cache. Returns null when no debrid service
        /// is attached or the resolve fails — the caller moves on.</summary>
        private async Task<StreamItem> TryResolveRefreshedTorrentAsync(StreamItem torrent)
        {
            var debrid = Debrid;
            if (debrid == null) return null;
            try
            {
                var resolved = await debrid.ResolveTorrentFreshAsync(torrent, _season, _episode).ConfigureAwait(false);
                if (resolved == null || string.IsNullOrEmpty(resolved.Url)) return null;
                return CopyStreamItem(torrent, resolved);
            }
            catch (Exception ex)
            {
                Log.Error("Re-resolving refreshed torrent failed", ex);
                return null;
            }
        }

        /// <summary>Builds the playable item for a re-resolved torrent:
        /// the torrent's identity and headers, the fresh direct link, the
        /// resolved name, and the resolved size. The hints are cloned
        /// first so the shared instance is never mutated.</summary>
        private static StreamItem CopyStreamItem(StreamItem torrent, DebridResolved resolved)
        {
            var hints = torrent.BehaviorHints != null
                ? new StreamBehaviorHints
                {
                    Filename = torrent.BehaviorHints.Filename,
                    VideoSize = resolved.Size ?? torrent.BehaviorHints.VideoSize,
                    VideoHash = torrent.BehaviorHints.VideoHash,
                    BingeGroup = torrent.BehaviorHints.BingeGroup,
                    ProxyRequestHeaders = torrent.BehaviorHints.ProxyRequestHeaders,
                }
                : (resolved.Size.HasValue ? new StreamBehaviorHints { VideoSize = resolved.Size } : null);
            return new StreamItem
            {
                Url = resolved.Url,
                Name = !string.IsNullOrEmpty(resolved.Filename) ? resolved.Filename : torrent.Name,
                Title = torrent.Title,
                Description = torrent.Description,
                InfoHash = torrent.InfoHash,
                FileIdx = torrent.FileIdx,
                Sources = torrent.Sources,
                YtId = torrent.YtId,
                ExternalUrl = torrent.ExternalUrl,
                Subtitles = torrent.Subtitles,
                BehaviorHints = hints,
                Jellyfin = torrent.Jellyfin,
                AddonUrl = torrent.AddonUrl,
                AddonName = torrent.AddonName,
            };
        }

        /// <summary>6.2b: swaps the failed source for its refreshed twin
        /// at the same position in both lists — TryNextSource matches by
        /// URL, so appending instead would break its FindIndex.</summary>
        private void ReplaceSourceInPlace(StreamItem failed, StreamItem refreshed)
        {
            var playbackIndex = _playbackSources.FindIndex(s => s.Url == failed.Url);
            if (playbackIndex >= 0) _playbackSources[playbackIndex] = refreshed;
            var index = _sources.FindIndex(s => s.Url == failed.Url);
            if (index >= 0) _sources[index] = refreshed;
            if (Stream == failed) Stream = refreshed;
        }

        /// <summary>6.2b: a shape check on query key names only (never
        /// values): expiry/signature/token/auth keys suggest a signed link
        /// that can expire — and can therefore be refreshed.</summary>
        private static bool UrlLooksCredentialed(string url)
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

        // Host only, never the path or query: stream URLs may carry tokens.
        private static string HostOf(string url)
        {
            Uri uri;
            return url != null && Uri.TryCreate(url, UriKind.Absolute, out uri) ? uri.Host : "unknown";
        }

        private void ShowError(string message)
        {
            // 6.7: the terminal step of the ladder — the count that ended it.
            Log.Write("Recovery: giving up after " + _consecutiveFailures + " consecutive failure(s)");
            _failed = true;
            StopTimer(_openTimer);
            StopTimer(_fallbackTimer);
            Ready = false;
            RaisePropertyChanged(nameof(IsLoadingVisible));
            if (_fallbackToStreams)
            {
                RequestToast(S("PlayerLinkNoLongerWorks", "That link no longer works. Pick a source."));
                // D4: hide any open dialog before navigating back to streams.
                CloseDialogsBeforeNavigation();
                _navigation.PlayVideo(Meta, Video);
                return;
            }
            var index = _playbackSources.FindIndex(s => s.Url == Stream.Url);
            HasNextSource = _playbackSources.Skip(index + 1).Any(s => StreamAnalysis.IsPlayable(s));
            ErrorMessage = message;
            RaiseFocus("error");
        }

        /// <summary>Error box: Try next source.</summary>
        public void TryNextFromError()
        {
            if (!HasError) return;
            var index = _playbackSources.FindIndex(s => s.Url == Stream.Url);
            var next = _playbackSources.Skip(index + 1).FirstOrDefault(s => StreamAnalysis.IsPlayable(s));
            if (next == null) return;
            Start(next, _lastTime);
        }

        /// <summary>Error box: Retry the same source.</summary>
        public void RetryFromError()
        {
            if (!HasError) return;
            // A user retry is a same-source retry: forget remembered
            // failures so it genuinely re-opens instead of being
            // refused by the both-failed memory.
            if (Stream != null) _player.ForgetUrl(Stream.Url);
            Start(Stream, _lastTime);
        }

        // ---------- Progress / reporting ----------

        /// <summary>While playing+ready, extrapolates from the last time event.</summary>
        public double CurrentTime()
        {
            if (PlayState == "playing" && Ready)
            {
                var extrapolated = _lastTime + (DateTime.UtcNow - _lastTimeAt).TotalSeconds * Rate;
                return Duration > 0 ? Math.Min(Duration, extrapolated) : extrapolated;
            }
            return _lastTime;
        }

        private void MaybeSave()
        {
            if ((DateTime.UtcNow - _lastSavedAt).TotalMilliseconds > SaveEveryMs)
            {
                Save();
                Report("progress");
            }
        }

        public void Save(bool force = false, bool finished = false)
        {
            if (Duration <= 0 || (!Ready && !force)) return;
            var position = finished ? Duration : CurrentTime();
            if (position < 5 && !finished) return;
            _lastSavedAt = DateTime.UtcNow;
            var stream = Stream;
            _progress.SaveProgress(new ProgressEntry
            {
                ContentId = _contentId,
                ContentType = Meta != null ? Meta.Type : null,
                VideoId = _videoId,
                Season = _season,
                Episode = _episode,
                Position = (long)Math.Round(position * 1000),
                Duration = (long)Math.Round(Duration * 1000),
                Title = Meta != null ? Meta.Name : null,
                Poster = Meta != null ? Meta.Poster : null,
                Background = Meta != null ? Meta.Background : null,
                Logo = Meta != null ? Meta.Logo : null,
                EpisodeTitle = Video != null ? (Video.Name ?? Video.Title) : null,
                Thumbnail = Video != null ? Video.Thumbnail : null,
                Stream = stream == null ? null : new StreamItem
                {
                    Url = stream.Url,
                    Name = stream.Name,
                    Title = stream.Title ?? stream.Description,
                    AddonUrl = stream.AddonUrl,
                    AddonName = stream.AddonName,
                    BehaviorHints = stream.BehaviorHints,
                    Jellyfin = stream.Jellyfin,
                },
            }, important: force);
        }

        private void Report(string phase)
        {
            if (phase == "start")
            {
                if (_sessionStarted) return;
                _sessionStarted = true;
            }
            else if (!_sessionStarted)
            {
                return;
            }
            if (phase == "stop") _sessionStarted = false;
            // PlaybackEventArgs has only the 11-arg constructor (get-only props).
            _player.ReportPlayback(new PlaybackEventArgs(phase,
                _contentId,
                Meta != null ? Meta.Type : null,
                _videoId,
                _season,
                _episode,
                Meta != null ? Meta.Name : null,
                _ended ? Duration : CurrentTime(),
                Duration,
                PlayState == "paused",
                Stream));
        }

        // ---------- Controls ----------

        public void ShowControls(string focusHint)
        {
            ControlsVisible = true;
            if (focusHint != null) RaiseFocus(focusHint);
            else RaiseFocus("play");
            ScheduleHide();
        }

        public void HideControls()
        {
            if (MenuOpen || PlayState != "playing" || !Ready) return;
            ControlsVisible = false;
        }

        public void ScheduleHide()
        {
            StopTimer(_hideTimer);
            _hideRetries = 0;
            _hideTimer.Interval = TimeSpan.FromMilliseconds(HideControlsMs);
            _hideTimer.Start();
        }

        private void OnHideTimerTick(object sender, object e)
        {
            StopTimer(_hideTimer);
            HideControls();
            // The tick fired while the hide was refused for a transient
            // reason (still loading, or between states on the way to
            // playing): re-arm instead of dying, so the hide does not
            // wait on a later incidental re-arm. Never while paused —
            // a paused player keeps its controls until it resumes
            // (which re-arms through HandleStateChanged) — never with
            // a menu open, and never past the retry budget.
            if (ControlsVisible && !_closed && !MenuOpen && PlayState != "paused" && _hideRetries < HideRetryMax)
            {
                _hideRetries++;
                _hideTimer.Interval = TimeSpan.FromMilliseconds(HideControlsMs);
                _hideTimer.Start();
            }
        }

        public void Poke()
        {
            if (!ControlsVisible) ShowControls(null);
            else ScheduleHide();
        }

        public void TogglePause()
        {
            if (!Ready) return;
            if (PlayState == "playing")
            {
                _player.SetPaused(true);
                RaiseFlash("\uE769");
            }
            else
            {
                _player.SetPaused(false);
                RaiseFlash("\uE768");
            }
        }

        public void SeekTo(double time)
        {
            // Capture before _lastTime is overwritten: CurrentTime() is
            // extrapolated from _lastTime, so after the assignment it would
            // read the target, not the position the seek started from.
            var from = CurrentTime();
            var target = Math.Max(0, Duration > 0 ? Math.Min(Duration - 1, time) : time);
            _lastTime = target;
            _lastTimeAt = DateTime.UtcNow;
            // Stall detector: reset its baseline and grant the seek
            // grace window (see OnStallTimerTick). The read-ahead
            // buffer is forward-only, so a backward seek reconnects
            // over the network and must not read as a stall.
            _stallCheckPosition = double.NaN;
            _stallSlowMs = 0;
            _stallSeekTarget = target;
            _stallSeekGraceUntil = DateTime.UtcNow.AddMilliseconds(StallSeekGraceMs);
            _player.Seek(target);
            Log.Write("Player seek: from=" + from.ToString("F1", CultureInfo.InvariantCulture) + "s to=" + target.ToString("F1", CultureInfo.InvariantCulture) + "s");
            RenderTimeline();
            if (_nextInfo != null && target < Duration - 60) CancelNext(false);
        }

        public void SeekBy(double delta)
        {
            SeekTo(CurrentTime() + delta);
        }

        public void Scrub(int direction, bool repeat)
        {
            // D11: no scrub before readiness — with Duration == 0 the old
            // ceiling was double.MaxValue and CommitScrub passed the target
            // straight to SeekTo, which only clamps when Duration > 0.
            if (!Ready) return;
            _scrubRepeat = repeat ? _scrubRepeat + 1 : 0;
            var step = _scrubRepeat > 20 ? 60 : _scrubRepeat > 8 ? 30 : SeekStepSeconds;
            var baseTime = _scrubTarget.HasValue ? _scrubTarget.Value : CurrentTime();
            // A ready stream with no known duration (live) still has no
            // ceiling to clamp to: cap forward scrub at the current position
            // (backward scrub stays possible).
            var max = Duration > 0 ? Duration : CurrentTime();
            _scrubTarget = Math.Max(0, Math.Min(max, baseTime + direction * step));
            IsScrubbing = true;
            RenderTimeline();
            // Throttled press log: every fresh press, plus the first
            // repeat and each step-tier change of a hold (repeat 9 -> 30s,
            // repeat 21 -> 60s) — never one line per 110ms repeat.
            if (!repeat || _scrubRepeat == 1 || _scrubRepeat == 9 || _scrubRepeat == 21)
            {
                Log.Write("Player scrub: dir=" + (direction > 0 ? "+1" : "-1")
                    + " repeat=" + _scrubRepeat
                    + " step=" + step + "s"
                    + " target=" + _scrubTarget.Value.ToString("F1", CultureInfo.InvariantCulture) + "s"
                    + (repeat ? " commit=debounced" : " commit=immediate"));
            }
            if (!repeat)
            {
                // A single tap is a jump, not a preview: commit now
                // (including any target a just-released hold left
                // pending, which this press already accumulated onto).
                // The 700ms accumulation below applies only once
                // held repeats start, so a hold still scrubs in
                // preview and commits once, on release + ScrubCommitMs
                // or OK; Back still cancels that pending target.
                // repeat comes from ControllerBridge via PlayerPage:
                // false on the initial press, true on held repeats.
                CommitScrub();
                return;
            }
            StopTimer(_scrubTimer);
            _scrubTimer.Interval = TimeSpan.FromMilliseconds(ScrubCommitMs);
            _scrubTimer.Start();
        }

        private void OnScrubTimerTick(object sender, object e)
        {
            CommitScrub();
        }

        public void CommitScrub()
        {
            StopTimer(_scrubTimer);
            if (!_scrubTarget.HasValue) return;
            var target = _scrubTarget.Value;
            _scrubTarget = null;
            IsScrubbing = false;
            SeekTo(target);
        }

        public void CancelScrub()
        {
            StopTimer(_scrubTimer);
            _scrubTarget = null;
            _scrubRepeat = 0;
            IsScrubbing = false;
            RenderTimeline();
        }

        private void RenderTimeline()
        {
            var t = _scrubTarget.HasValue ? _scrubTarget.Value : CurrentTime();
            Fraction = Duration > 0 ? Math.Min(1, t / Duration) : 0;
            PositionText = Formatting.FormatClock(t);
            RemainingText = Duration > 0 ? "-" + Formatting.FormatClock(Math.Max(0, Duration - t)) : string.Empty;
            ScrubPreviewText = Formatting.FormatClock(t);
        }

        // ---------- Subtitles ----------

        private void RenderSubtitles()
        {
            List<SubtitleCue> cues = null;
            if (ActiveAddonSub != null) cues = _activeCues ?? ActiveAddonSub.Cues;
            if (cues == null)
            {
                if (CurrentSubtitleText != string.Empty) CurrentSubtitleText = string.Empty;
                return;
            }
            var active = SubtitleParser.CuesAt(cues, CurrentTime() - SubtitleDelay);
            var text = string.Join("\n", active.Select(c => StripSubtitleMarkup(c.Text)));
            if (text != CurrentSubtitleText) CurrentSubtitleText = text;
        }

        /// <summary>
        /// The parser keeps only &lt;i&gt;/&lt;b&gt;/&lt;u&gt; tags; a XAML TextBlock
        /// cannot render them, so they are stripped (italics/bold are lost —
        /// the web keeps them via innerHTML). Entities are unescaped.
        /// </summary>
        private static string StripSubtitleMarkup(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var clean = Regex.Replace(text, "<[^>]*>", string.Empty);
            return clean
                .Replace("&amp;", "&")
                .Replace("&lt;", "<")
                .Replace("&gt;", ">")
                .Replace("&quot;", "\"")
                .Replace("&#39;", "'");
        }

        public Task LoadAddonSubtitlesAsync(bool force)
        {
            if (AddonSubtitlesLoaded) return Task.FromResult(0);
            if (!force && !_settings.GetBool("autoSelectSubtitles", false)) return Task.FromResult(0);
            if (_addonSubtitlesTask != null) return _addonSubtitlesTask;
            _addonSubtitlesTask = LoadAddonSubtitlesInnerAsync();
            return _addonSubtitlesTask;
        }

        private async Task LoadAddonSubtitlesInnerAsync()
        {
            var fromStream = new List<SubtitleItem>();
            var subs = Stream != null ? Stream.Subtitles : null;
            if (subs != null)
            {
                foreach (var s in subs)
                {
                    if (s == null || string.IsNullOrEmpty(s.Url)) continue;
                    fromStream.Add(new SubtitleItem
                    {
                        Url = s.Url,
                        Lang = s.Lang,
                        Id = s.Id,
                        AddonName = Stream.AddonName ?? "Stream",
                    });
                }
            }
            List<SubtitleItem> fromAddons = new List<SubtitleItem>();
            try
            {
                var hints = Stream != null ? Stream.BehaviorHints : null;
                var extra = new Dictionary<string, string>();
                if (hints != null)
                {
                    if (!string.IsNullOrEmpty(hints.VideoHash)) extra["videoHash"] = hints.VideoHash;
                    if (hints.VideoSize.HasValue) extra["videoSize"] = hints.VideoSize.Value.ToString(CultureInfo.InvariantCulture);
                    if (!string.IsNullOrEmpty(hints.Filename)) extra["filename"] = hints.Filename;
                }
                fromAddons = await _subtitles.FetchAddonSubtitlesAsync(Meta.Type, _videoId, extra).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error("Addon subtitles failed to load", ex);
            }
            if (_closed) return;
            var combined = new List<SubtitleItem>();
            combined.AddRange(fromStream);
            combined.AddRange(fromAddons);
            for (var i = 0; i < combined.Count; i++) combined[i].Key = i + ":" + combined[i].Url;
            await RunOnUi(() =>
            {
                AddonSubtitles = combined;
                AddonSubtitlesLoaded = true;
                _addonSubtitlesTask = null;
                if (TracksInitialised) ApplySubtitlePreference(false);
            }).ConfigureAwait(false);
        }

        public async Task SelectAddonSubtitleAsync(SubtitleItem sub)
        {
            if (sub == null)
            {
                ActiveAddonSub = null;
                _activeCues = null;
                RenderSubtitles();
                return;
            }
            _player.SetSubtitleTrack(-1);
            ActiveAddonSub = sub;
            if (sub.CuesLoaded && sub.Cues != null)
            {
                _activeCues = sub.Cues;
                RenderSubtitles();
                return;
            }
            _activeCues = null;
            List<SubtitleCue> cues;
            try
            {
                cues = await _subtitles.LoadCuesAsync(sub).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error("Loading subtitle cues failed", ex);
                // D5: this continuation runs on a pool thread (the await
                // above uses ConfigureAwait(false)), so the toast and the
                // bound-state reset must be marshalled to the UI thread,
                // as LoadAddonSubtitlesInnerAsync already does.
                await RunOnUi(() =>
                {
                    RequestToast(S("PlayerSubtitlesCouldNotLoad", "Couldn't load those subtitles"));
                    if (ActiveAddonSub == sub)
                    {
                        ActiveAddonSub = null;
                        _activeCues = null;
                        RenderSubtitles();
                    }
                }).ConfigureAwait(false);
                return;
            }
            if (_closed) return;
            // D5: same marshalling for the success path — RenderSubtitles
            // sets the XAML-bound CurrentSubtitleText. The identity check
            // sits inside the dispatch so a subtitle picked meanwhile wins.
            await RunOnUi(() =>
            {
                if (ActiveAddonSub == sub)
                {
                    sub.Cues = cues;
                    sub.CuesLoaded = true;
                    _activeCues = cues;
                    RenderSubtitles();
                }
            }).ConfigureAwait(false);
        }

        private void ApplyTrackPreferences()
        {
            var audioLang = _settings.GetString("preferredAudioLanguage", "eng");
            var audio = Tracks != null && Tracks.Audio != null ? Tracks.Audio : new List<PlayerTrack>();
            if (!string.IsNullOrEmpty(audioLang) && audio.Count > 1)
            {
                var current = audio.FirstOrDefault(t => t.Id == Tracks.AudioId);
                if (current == null || !LanguageNames.LanguageMatches(current.Lang ?? current.Name, audioLang))
                {
                    var wanted = audio.FirstOrDefault(t =>
                        LanguageNames.LanguageMatches(t.Lang, audioLang) ||
                        LanguageNames.LanguageMatches(t.Name, audioLang));
                    if (wanted != null) _player.SetAudioTrack(wanted.Id);
                }
            }
            ApplySubtitlePreference(true);
        }

        private void ApplySubtitlePreference(bool fromTracks)
        {
            if (_subtitleChosen || !_settings.GetBool("autoSelectSubtitles", false)) return;
            var langs = new List<string>();
            var preferred = _settings.GetString("preferredSubtitleLanguage", "eng");
            var secondary = _settings.GetString("secondarySubtitleLanguage", "");
            if (!string.IsNullOrEmpty(preferred)) langs.Add(preferred);
            if (!string.IsNullOrEmpty(secondary)) langs.Add(secondary);
            var subs = Tracks != null && Tracks.Subtitles != null ? Tracks.Subtitles : new List<PlayerTrack>();
            foreach (var lang in langs)
            {
                var embedded = subs.FirstOrDefault(t =>
                    LanguageNames.LanguageMatches(t.Lang, lang) ||
                    LanguageNames.LanguageMatches(t.Name, lang));
                if (embedded != null)
                {
                    _subtitleChosen = true;
                    _player.SetSubtitleTrack(embedded.Id);
                    return;
                }
                var addon = AddonSubtitles.FirstOrDefault(s => LanguageNames.LanguageMatches(s.Lang, lang));
                if (addon != null)
                {
                    _subtitleChosen = true;
                    var _ = SelectAddonSubtitleAsync(addon);
                    return;
                }
            }
            if (!fromTracks && AddonSubtitles.Count > 0) _subtitleChosen = true;
        }

        // ---------- Menus (data + actions; the page builds the dialogs) ----------

        public List<SubtitleMenuItem> GetSubtitleMenuItems()
        {
            var items = new List<SubtitleMenuItem>();
            var subtitleId = Tracks != null ? Tracks.SubtitleId : -1;
            items.Add(new SubtitleMenuItem
            {
                Kind = SubtitleMenuKind.Off,
                Label = S("PlayerOff", "Off"),
                IsSelected = ActiveAddonSub == null && subtitleId < 0,
            });
            var subs = Tracks != null && Tracks.Subtitles != null ? Tracks.Subtitles : new List<PlayerTrack>();
            if (subs.Count > 0)
            {
                items.Add(new SubtitleMenuItem { Kind = SubtitleMenuKind.Header, Label = S("PlayerInVideo", "In the video") });
                foreach (var t in subs)
                {
                    items.Add(new SubtitleMenuItem
                    {
                        Kind = SubtitleMenuKind.Track,
                        Label = TrackLabel(t),
                        Description = !string.IsNullOrEmpty(t.Codec) ? t.Codec.ToUpperInvariant() : null,
                        IsSelected = ActiveAddonSub == null && t.Id == subtitleId,
                        TrackId = t.Id,
                    });
                }
            }
            if (AddonSubtitles.Count > 0)
            {
                var prefs = new List<string>();
                var preferred = _settings.GetString("preferredSubtitleLanguage", "eng");
                var secondary = _settings.GetString("secondarySubtitleLanguage", "");
                if (!string.IsNullOrEmpty(preferred)) prefs.Add(preferred);
                if (!string.IsNullOrEmpty(secondary)) prefs.Add(secondary);
                var sorted = AddonSubtitles
                    .OrderBy(s =>
                    {
                        var i = prefs.FindIndex(p => LanguageNames.LanguageMatches(s.Lang, p));
                        return i < 0 ? prefs.Count : i;
                    })
                    .ThenBy(s => LanguageNames.LanguageName(s.Lang), StringComparer.CurrentCulture)
                    .ToList();
                items.Add(new SubtitleMenuItem { Kind = SubtitleMenuKind.Header, Label = S("PlayerFromAddons", "From addons") });
                var counts = new Dictionary<string, int>();
                foreach (var s in sorted)
                {
                    var name = LanguageNames.LanguageName(s.Lang);
                    int n;
                    counts.TryGetValue(name, out n);
                    n++;
                    counts[name] = n;
                    var total = sorted.Count(x => LanguageNames.LanguageName(x.Lang) == name);
                    items.Add(new SubtitleMenuItem
                    {
                        Kind = SubtitleMenuKind.Addon,
                        Label = total > 1 ? name + " " + n : name,
                        Description = s.AddonName,
                        IsSelected = ActiveAddonSub != null && ActiveAddonSub.Key == s.Key,
                        Sub = s,
                    });
                }
            }
            items.Add(new SubtitleMenuItem { Kind = SubtitleMenuKind.Header, Label = S("PlayerOptions", "Options") });
            items.Add(new SubtitleMenuItem
            {
                Kind = SubtitleMenuKind.Delay,
                Label = S("PlayerSubtitleDelayMenu", "Subtitle delay"),
                Description = (SubtitleDelay >= 0 ? "+" : "") + SubtitleDelay.ToString("F2", CultureInfo.InvariantCulture) + "s",
            });
            return items;
        }

        public List<AudioMenuItem> GetAudioMenuItems()
        {
            var items = new List<AudioMenuItem>();
            var audio = Tracks != null && Tracks.Audio != null ? Tracks.Audio : new List<PlayerTrack>();
            foreach (var t in audio)
            {
                items.Add(new AudioMenuItem
                {
                    Label = TrackLabel(t),
                    Description = !string.IsNullOrEmpty(t.Codec) ? t.Codec.ToUpperInvariant() : null,
                    IsSelected = t.Id == Tracks.AudioId,
                    TrackId = t.Id,
                });
            }
            return items;
        }

        public List<SpeedMenuItem> GetSpeedMenuItems()
        {
            var items = new List<SpeedMenuItem>();
            foreach (var speed in Speeds)
            {
                items.Add(new SpeedMenuItem
                {
                    Label = speed == 1
                        ? S("PlayerNormalSpeed", "Normal")
                        : speed.ToString("0.##", CultureInfo.InvariantCulture) + "×",
                    Value = speed,
                    IsSelected = speed == Rate,
                });
            }
            return items;
        }

        public List<AspectMenuItem> GetAspectMenuItems()
        {
            var items = new List<AspectMenuItem>();
            foreach (var pair in Aspects)
            {
                items.Add(new AspectMenuItem
                {
                    Label = AspectLabel(pair[0], pair[1]),
                    Value = pair[0],
                    IsSelected = pair[0] == Aspect,
                });
            }
            return items;
        }

        private string AspectLabel(string value, string fallback)
        {
            switch (value)
            {
                case "fit": return S("PlayerFit", "Fit");
                case "fill": return S("PlayerFillCrop", "Fill (crop)");
                case "stretch": return S("PlayerStretch", "Stretch");
                default: return fallback;
            }
        }

        public List<SourceMenuItem> GetSourcesMenuItems()
        {
            var items = new List<SourceMenuItem>();
            for (var i = 0; i < _sources.Count; i++)
            {
                var s = _sources[i];
                var info = StreamAnalysis.DescribeStream(s, s.AddonName ?? "");
                var badges = new List<string>();
                if (info != null && info.Badges != null)
                {
                    foreach (var badge in info.Badges) badges.Add(badge);
                }
                var descriptionParts = new List<string>();
                if (!string.IsNullOrEmpty(s.AddonName)) descriptionParts.Add(s.AddonName);
                if (info != null && !string.IsNullOrEmpty(info.SizeText)) descriptionParts.Add(info.SizeText);
                descriptionParts.AddRange(badges);
                items.Add(new SourceMenuItem
                {
                    Label = info != null && !string.IsNullOrEmpty(info.Name) ? info.Name : (s.Name ?? s.Url ?? string.Empty),
                    Description = string.Join(" · ", descriptionParts),
                    Badge = info != null ? info.Resolution : null,
                    IsSelected = Stream != null && s.Url == Stream.Url,
                    Index = i,
                });
            }
            return items;
        }

        public List<DelayMenuItem> GetDelayMenuItems()
        {
            var items = new List<DelayMenuItem>();
            foreach (var step in DelaySteps)
            {
                items.Add(new DelayMenuItem
                {
                    Label = step == 0
                        ? S("PlayerDelayReset", "Reset")
                        : (step > 0 ? "+" : "") + step.ToString("0.##", CultureInfo.InvariantCulture) + "s",
                    Description = step == 0
                        ? S("PlayerDelayBackToNoDelay", "Back to no delay")
                        : step > 0
                            ? S("PlayerDelayLater", "Subtitles later")
                            : S("PlayerDelayEarlier", "Subtitles earlier"),
                    Step = step,
                });
            }
            return items;
        }

        /// <summary>Null when the episode list could not be loaded (toast already shown).</summary>
        public async Task<List<EpisodeMenuItem>> GetEpisodesMenuItemsAsync()
        {
            if (Meta == null || !_season.HasValue) return new List<EpisodeMenuItem>();
            var full = Meta;
            if (full.Videos == null)
            {
                try
                {
                    full = await _stremio.FetchMetaAsync(full.Type, full.Id).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error("Loading episode list failed", ex);
                    RequestToast(S("PlayerEpisodeListFailed", "Couldn't load the episode list"));
                    return null;
                }
                if (full == null) return null;
            }
            _fullMeta = full;
            EpisodesMenuTitle = _season.Value == 0
                ? S("Specials", "Specials")
                : string.Format(CultureInfo.InvariantCulture, S("SeasonLabel", "Season {0}"), _season.Value);
            var items = new List<EpisodeMenuItem>();
            foreach (var v in MetaHelpers.SortedVideos(full).Where(v => v.Season == _season.Value))
            {
                var name = !string.IsNullOrEmpty(v.Name) ? v.Name : v.Title;
                items.Add(new EpisodeMenuItem
                {
                    Label = v.Episode + ". " + (!string.IsNullOrEmpty(name) ? name : S("Episode", "Episode") + " " + v.Episode),
                    Description = MetaHelpers.IsReleased(v) ? null : S("PlayerNotReleased", "Not released yet"),
                    IsSelected = v.Episode == _episode,
                    Video = v,
                });
            }
            return items;
        }

        public void ChooseSubtitle(SubtitleMenuItem item)
        {
            if (item == null) return;
            _subtitleChosen = true;
            switch (item.Kind)
            {
                case SubtitleMenuKind.Off:
                    ActiveAddonSub = null;
                    _activeCues = null;
                    _player.SetSubtitleTrack(-1);
                    RenderSubtitles();
                    break;
                case SubtitleMenuKind.Track:
                    ActiveAddonSub = null;
                    _activeCues = null;
                    RenderSubtitles();
                    _player.SetSubtitleTrack(item.TrackId);
                    break;
                case SubtitleMenuKind.Addon:
                    var _ = SelectAddonSubtitleAsync(item.Sub);
                    break;
                case SubtitleMenuKind.Delay:
                    RaiseDelayMenuRequested();
                    break;
            }
        }

        public void ChooseAudio(int trackId)
        {
            _player.SetAudioTrack(trackId);
        }

        public void ChooseSpeed(double speed)
        {
            Rate = speed;
            RateText = speed == 1 ? "1×" : speed.ToString("0.##", CultureInfo.InvariantCulture) + "×";
            _lastTime = CurrentTime();
            _lastTimeAt = DateTime.UtcNow;
            _player.SetRate(speed);
        }

        public void ChooseAspect(string aspect)
        {
            Aspect = aspect;
            _player.SetAspect(aspect);
        }

        public void ChooseSource(int index)
        {
            if (index < 0 || index >= _sources.Count) return;
            var choice = _sources[index];
            if (Stream != null && choice.Url == Stream.Url) return;
            Save(true);
            Start(choice, CurrentTime());
        }

        public void ChooseEpisode(Video video)
        {
            if (video == null || video.Episode == _episode) return;
            Save(true);
            _navigation.PlayVideo(_fullMeta ?? Meta, video);
        }

        /// <summary>Delay steps are cumulative (web); 0 resets. Reopens the delay menu.</summary>
        public void ChooseDelay(double step)
        {
            SubtitleDelay = step == 0 ? 0 : SubtitleDelay + step;
            _player.SetSubtitleDelay((int)Math.Round(SubtitleDelay * 1000));
            RequestToast(string.Format(CultureInfo.InvariantCulture,
                S("PlayerSubtitleDelayToast", "Subtitle delay {0}s"),
                (SubtitleDelay >= 0 ? "+" : "") + SubtitleDelay.ToString("F2", CultureInfo.InvariantCulture)));
            RaiseDelayMenuRequested();
        }

        private static string TrackLabel(PlayerTrack track)
        {
            var lang = !string.IsNullOrEmpty(track.Lang) ? LanguageNames.LanguageName(track.Lang) : null;
            var name = track.Title ?? track.Name ?? string.Empty;
            name = Regex.Replace(name, @"^Track \d+\s*-?\s*", string.Empty, RegexOptions.IgnoreCase);
            if (name.StartsWith("[", StringComparison.Ordinal)) name = name.Substring(1);
            if (name.EndsWith("]", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 1);
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(lang)) parts.Add(lang);
            if (!string.IsNullOrEmpty(name) && name != lang) parts.Add(name);
            return parts.Count > 0 ? string.Join(" · ", parts) : "Track " + track.Id;
        }

        // ---------- Next episode ----------

        private void MaybeOfferNext()
        {
            if (!IsSeries || !_settings.GetBool("autoplayNext", true) || _nextDismissed || _nextInfo != null) return;
            if (Duration <= 0 || Duration < 300) return;
            var remaining = Duration - CurrentTime();
            if (remaining > 0 && remaining <= Math.Max(30, Duration * 0.03))
            {
                var _ = StartNextCountdownAsync(false);
            }
        }

        private async Task<NextTarget> FindNextVideoAsync()
        {
            var full = Meta;
            if (full == null || !_season.HasValue || !_episode.HasValue) return null;
            if (full.Videos == null) full = await _stremio.FetchMetaAsync(full.Type, full.Id).ConfigureAwait(false);
            if (full == null) return null;
            var next = MetaHelpers.NextEpisode(full, _season.Value, _episode.Value);
            if (next == null || !MetaHelpers.IsReleased(next)) return null;
            return new NextTarget { Full = full, Next = next };
        }

        public async Task StartNextCountdownAsync(bool atEnd)
        {
            if (_nextInfo != null)
            {
                if (atEnd) _nextInfo.AtEnd = true;
                return;
            }
            var info = new NextInfo { AtEnd = atEnd, Countdown = _settings.GetInt("nextEpisodeCountdown", 10) };
            _nextInfo = info;
            NextCountdown = info.Countdown;
            NextTarget found = null;
            try
            {
                found = await FindNextVideoAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error("Finding next episode failed", ex);
            }
            if (_nextInfo != info || _closed) return;
            if (found == null)
            {
                _nextInfo = null;
                _nextDismissed = true;
                IsNextVisible = false;
                if (atEnd) Exit();
                return;
            }
            info.Video = found.Next;
            info.FullMeta = found.Full;
            await RunOnUi(() =>
            {
                NextVideo = found.Next;
                NextThumbnail = found.Next.Thumbnail;
                NextTitle = Formatting.FormatEpisodeCode(found.Next.Season, found.Next.Episode)
                    + " " + (!string.IsNullOrEmpty(found.Next.Name) ? found.Next.Name : found.Next.Title ?? string.Empty);
                IsNextVisible = true;
                RaiseFocus("next");
                _nextTimer.Interval = TimeSpan.FromSeconds(1);
                _nextTimer.Start();
            }).ConfigureAwait(false);
        }

        private void OnNextTimerTick(object sender, object e)
        {
            var info = _nextInfo;
            if (info == null) return;
            // Count down only once the episode has ended, or while it plays its credits.
            if (PlayState != "playing" && !info.AtEnd) return;
            info.Countdown--;
            if (info.Countdown <= 0)
            {
                var _ = PlayNextAsync();
            }
            else
            {
                NextCountdown = info.Countdown;
            }
        }

        public void CancelNext(bool byUser)
        {
            if (_nextInfo == null) return;
            StopTimer(_nextTimer);
            var atEnd = _nextInfo.AtEnd;
            _nextInfo = null;
            _nextDismissed = byUser;
            IsNextVisible = false;
            NextVideo = null;
            if (atEnd && byUser) Exit();
            else ShowControls(null);
        }

        public async Task PlayNextAsync()
        {
            NextTarget target = null;
            if (_nextInfo != null && _nextInfo.Video != null)
            {
                target = new NextTarget { Full = _nextInfo.FullMeta, Next = _nextInfo.Video };
            }
            if (_nextInfo != null) StopTimer(_nextTimer);
            _nextInfo = null;
            IsNextVisible = false;
            NextVideo = null;
            if (target == null)
            {
                try
                {
                    target = await FindNextVideoAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error("Finding next episode failed", ex);
                    target = null;
                }
                if (target == null)
                {
                    // D1: this continuation runs on a pool thread (the awaits
                    // above use ConfigureAwait(false)), so the toast — a
                    // DependencyObject touch via ToastRequested — must be
                    // marshalled to the UI thread like the navigation below.
                    await RunOnUi(() => RequestToast(S("PlayerNoNextEpisode", "There is no next episode yet"))).ConfigureAwait(false);
                    return;
                }
            }
            Save(true, finished: _ended);
            var full = target.Full;
            var next = target.Next;
            LoadingText = S("PlayerFindingSource", "Finding a source…");
            Ready = false;
            RaisePropertyChanged(nameof(IsLoadingVisible));
            // Same addon, and the same release group when the addon marks one.
            // M4: no debrid, so only http streams are usable — do NOT call any debrid API.
            var addon = Stream != null
                ? _stremio.EnabledAddons().FirstOrDefault(a => a.TransportUrl == Stream.AddonUrl)
                : null;
            var bingeGroup = Stream != null && Stream.BehaviorHints != null ? Stream.BehaviorHints.BingeGroup : null;
            StreamItem picked = null;
            var siblings = new List<StreamItem>();
            if (addon != null)
            {
                try
                {
                    var streams = (await _stremio.FetchStreamsAsync(addon, Meta.Type, next.Id).ConfigureAwait(false))
                        .Where(s => StreamAnalysis.IsPlayable(s)).ToList();
                    foreach (var s in streams)
                    {
                        s.AddonUrl = addon.TransportUrl;
                        s.AddonName = Stream.AddonName;
                        siblings.Add(s);
                    }
                    picked = (!string.IsNullOrEmpty(bingeGroup)
                        ? siblings.FirstOrDefault(s => s.BehaviorHints != null && s.BehaviorHints.BingeGroup == bingeGroup)
                        : null) ?? siblings.FirstOrDefault();
                }
                catch (Exception ex)
                {
                    Log.Error("Finding next episode streams failed", ex);
                    picked = null;
                }
            }
            if (_closed) return;
            if (picked != null)
            {
                // The old page's Dispose runs after the new page opens the
                // player; it must not stop the engine out from under it.
                _suppressEngineStop = true;
                // D1: this continuation runs on a pool thread (FetchStreamsAsync
                // and FindNextVideoAsync above both use ConfigureAwait(false)),
                // and Frame.Navigate throws RPC_E_WRONG_THREAD off the UI
                // thread — so the navigation is marshalled via RunOnUi, the
                // same helper StartNextCountdownAsync already uses.
                await RunOnUi(() =>
                {
                    // D4: hide any open dialog before leaving the page.
                    CloseDialogsBeforeNavigation();
                    _navigation.OpenPlayer(full, next, picked, siblings, restart: false, fallbackToStreams: false);
                }).ConfigureAwait(false);
            }
            else
            {
                await RunOnUi(() =>
                {
                    // D4: hide any open dialog before leaving the page.
                    CloseDialogsBeforeNavigation();
                    _navigation.PlayVideo(full, next);
                }).ConfigureAwait(false);
            }
        }

        // ---------- Exit / dispose ----------

        public void Exit()
        {
            if (_closed) return;
            // D4: a dialog may be open (e.g. the film ended while a subtitle
            // menu was up) — hide it before leaving the page.
            CloseDialogsBeforeNavigation();
            CommitScrub();
            Save(true);
            Report("stop");
            _navigation.GoBackOrHome();
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            _refreshInFlight = false;
            _sameSourceRetriedUrl = null;
            _refreshedUrl = null;
            Save(true);
            Report("stop");
            StopTimer(_openTimer);
            StopTimer(_hideTimer);
            StopTimer(_stallTimer);
            StopTimer(_scrubTimer);
            StopTimer(_fallbackTimer);
            StopTimer(_nextTimer);
            _player.StateChanged -= OnPlayerStateChanged;
            _player.TimeUpdated -= OnPlayerTimeUpdated;
            _player.DurationChanged -= OnPlayerDurationChanged;
            _player.BufferingChanged -= OnPlayerBufferingChanged;
            _player.TracksChanged -= OnPlayerTracksChanged;
            _player.Ready -= OnPlayerReady;
            _player.Ended -= OnPlayerEnded;
            _player.EngineSwitched -= OnPlayerEngineSwitched;
            AppEvents.SettingsChanged -= OnSettingsChanged;
            if (!_suppressEngineStop) _player.Stop();
        }

        // ---------- Helpers ----------

        private static void StopTimer(DispatcherTimer timer)
        {
            if (timer != null) timer.Stop();
        }

        private static string JoinNonEmpty(string separator, params string[] parts)
        {
            var kept = new List<string>();
            foreach (var part in parts)
            {
                if (!string.IsNullOrEmpty(part)) kept.Add(part);
            }
            return string.Join(separator, kept);
        }

        private async Task RunOnUi(Action action)
        {
            if (_dispatcher.HasThreadAccess) action();
            else await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action()).AsTask().ConfigureAwait(false);
        }
    }
}
