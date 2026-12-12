using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Threading.Tasks;
using Nuvio.Core;
using Nuvio.Diagnostics;
using Nuvio.Input;
using Nuvio.Models;
using Nuvio.Services;
using Nuvio.ViewModels;
using Windows.ApplicationModel.Resources;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;

namespace Nuvio.Views
{
    /// <summary>
    /// Player: full-screen playback over the shell video surfaces (port of
    /// web/js/views/player.js). The ViewModel owns state, timers, fallback and
    /// subtitles; this page owns the XAML, the ContentDialog menus, focus and
    /// the seek-bar geometry. No playback engine code lives here.
    /// </summary>
    internal sealed partial class PlayerPage : FocusablePage, IPageInputHandler
    {
        private sealed class MenuRow
        {
            public string Label { get; set; }
            public string Description { get; set; }
            public bool IsHeader { get; set; }
            public bool IsSelected { get; set; }
            public object Value { get; set; }
        }

        private readonly PlayerViewModel _viewModel;
        private readonly ResourceLoader _strings = ResourceLoader.GetForViewIndependentUse("Resources");
        private PlayerNavigation _navigationParam;
        private bool _pointerSeeked;
        // D4: the menu dialog currently shown by ShowMenuDialogAsync, if any —
        // tracked so a programmatic navigation can hide it first.
        private ContentDialog _currentMenuDialog;
        // UI heartbeat (log-only): a 1s DispatcherTimer while this page
        // is active; only gaps over the threshold are logged, so a
        // healthy session stays silent and a UI-thread block shows up
        // as one line with its length. DispatcherTimer ticks on the UI
        // thread (Microsoft Learn, Windows.UI.Xaml.DispatcherTimer,
        // since 10.0.10240.0; same pattern as FfmpegPlayer's heartbeat),
        // so a late tick measures exactly the block being hunted.
        private DispatcherTimer _uiHeartbeatTimer;
        private DateTime _uiHeartbeatLastTick;
        private const int UiHeartbeatIntervalMs = 1000;
        private const int UiHeartbeatGapThresholdMs = 2000;

        public PlayerPage()
        {
            InitializeComponent();
            var shell = MainPage.Current;
            _viewModel = new PlayerViewModel(shell.PlayerService, shell.Stremio, shell.Progress, shell.Settings, shell.Navigation);
            _viewModel.Debrid = shell.Debrid;
            DataContext = _viewModel;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.ToastRequested += OnToastRequested;
            _viewModel.CloseDialogsRequested += OnCloseDialogsRequested;
            _viewModel.FocusRequested += OnFocusRequested;
            _viewModel.FlashRequested += OnFlashRequested;
            _viewModel.DelayMenuRequested += OnDelayMenuRequested;

            ApplyStaticLabels();
            ApplySubtitleStyle();
            UpdateOsdVisibility();
            RootGrid.SizeChanged += OnRootSizeChanged;
            RootGrid.PointerMoved += (s, e) => _viewModel.Poke();
            SeekBar.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(SeekBar_PointerPressed), true);
        }

        private string S(string key, string fallback)
        {
            var text = _strings.GetString(key);
            return string.IsNullOrEmpty(text) ? fallback : text;
        }

        private void ApplyStaticLabels()
        {
            AutomationProperties.SetName(BackButton, S("PlayerBack", "Back"));
            AutomationProperties.SetName(RewindButton, S("PlayerBack10", "Back 10 seconds"));
            AutomationProperties.SetName(PlayPauseButton, S("PlayerPlayPause", "Play or pause"));
            AutomationProperties.SetName(ForwardButton, S("PlayerForward10", "Forward 10 seconds"));
            AutomationProperties.SetName(SubtitlesButton, S("PlayerSubtitles", "Subtitles"));
            AutomationProperties.SetName(AudioButton, S("PlayerAudio", "Audio"));
            AutomationProperties.SetName(SpeedButton, S("PlayerSpeed", "Speed"));
            AutomationProperties.SetName(AspectButton, S("PlayerAspectRatio", "Aspect ratio"));
            AutomationProperties.SetName(SourcesButton, S("PlayerSources", "Sources"));
            AutomationProperties.SetName(EpisodesButton, S("PlayerEpisodes", "Episodes"));
            AutomationProperties.SetName(NextButton, S("PlayerNextEpisode", "Next episode"));
            AutomationProperties.SetName(SeekBar, S("PlayerPlaybackPosition", "Playback position"));
            NextPlayButton.Content = S("PlayerPlayNow", "Play now");
            NextCancelButton.Content = S("Cancel", "Cancel");
            ErrorTitleText.Text = S("PlayerUnableToPlay", "Unable to play this stream");
            TryNextButton.Content = S("PlayerTryNextSource", "Try next source");
            RetryButton.Content = S("PlayerRetry", "Retry");
            ChooseAnotherButton.Content = S("PlayerChooseAnotherSource", "Choose another source");
        }

        protected override void OnNavigatedTo(Windows.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _navigationParam = e.Parameter as PlayerNavigation;
            var shell = MainPage.Current;
            if (_navigationParam == null || _navigationParam.Meta == null || _navigationParam.Stream == null)
            {
                if (shell != null) shell.Navigation.GoBackOrHome();
                return;
            }
            if (shell != null) shell.SetVideoVisible(true);
            StartUiHeartbeat();
            _viewModel.Init(_navigationParam);
            UpdateOsdVisibility();
            ApplySubtitleStyle();
            // Sync page: the arrival target (Back button) exists in XAML at
            // navigate time, so the content is ready now.
            RaiseContentReady();
            // Arrival focus (fresh or back) is owned by the router's
            // SettleArrivalFocus, which calls TryFocusArrival / TryFocusKey on
            // this page — nothing focuses here.
        }

        protected override void OnNavigatedFrom(Windows.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            StopUiHeartbeat();
            var shell = MainPage.Current;
            if (shell != null) shell.SetVideoVisible(false);
            _viewModel.Dispose();
        }

        private void StartUiHeartbeat()
        {
            try
            {
                if (_uiHeartbeatTimer == null)
                {
                    _uiHeartbeatTimer = new DispatcherTimer();
                    _uiHeartbeatTimer.Interval = TimeSpan.FromMilliseconds(UiHeartbeatIntervalMs);
                    _uiHeartbeatTimer.Tick += OnUiHeartbeatTick;
                }
                // Baseline reset on every arrival, so time spent on
                // other pages (timer stopped) never reads as a gap.
                _uiHeartbeatLastTick = DateTime.UtcNow;
                _uiHeartbeatTimer.Start();
            }
            catch (Exception ex)
            {
                Log.Write("UI heartbeat could not start: " + ex.GetType().Name);
            }
        }

        private void StopUiHeartbeat()
        {
            try
            {
                if (_uiHeartbeatTimer != null)
                {
                    _uiHeartbeatTimer.Stop();
                }
            }
            catch (Exception ex)
            {
                Log.Write("UI heartbeat could not stop: " + ex.GetType().Name);
            }
        }

        private void OnUiHeartbeatTick(object sender, object e)
        {
            var now = DateTime.UtcNow;
            var gapMs = (int)(now - _uiHeartbeatLastTick).TotalMilliseconds;
            _uiHeartbeatLastTick = now;
            if (gapMs > UiHeartbeatGapThresholdMs)
            {
                Log.Write("UI heartbeat gap=" + gapMs + "ms (expected " + UiHeartbeatIntervalMs + "ms)");
            }
        }

        // ---------- Arrival focus (IArrivalFocus, router-owned) ----------

        /// <summary>Fresh-arrival target: the Back button. Called by the
        /// router's SettleArrivalFocus, which retries when this returns false.
        /// Bails out when focus is already inside the page, so a late settle
        /// never yanks focus away (a bare ItemsControl the framework parked
        /// on is not a real target, so the bail-out does not fire for it).</summary>
        public override bool TryFocusArrival()
        {
            var focused = FocusManager.GetFocusedElement() as DependencyObject;
            if (focused != null && IsDescendantOf(focused, this) && IsRealFocusTarget(focused)) return true;
            return BackButton.Focus(FocusState.Programmatic);
        }

        /// <summary>Back-arrival target: a remembered key is honoured —
        /// the player has one arrival target per key, in the page's own
        /// focus-hint vocabulary (see OnFocusRequested). Unknown keys fall
        /// through to arrival (Back), preserving the old behaviour for
        /// unrecorded keys. The coordinator's Phase 4 OSD park calls
        /// this with "back".</summary>
        public override bool TryFocusKey(string key)
        {
            switch (key)
            {
                case "back": return FocusButton(BackButton);
                case "play": return FocusButton(PlayPauseButton);
                case "seek": return FocusButton(SeekBar);
                case "rewind": return FocusButton(RewindButton);
                case "forward": return FocusButton(ForwardButton);
                case "subtitles": return FocusButton(SubtitlesButton);
                case "audio": return FocusButton(AudioButton);
                case "speed": return FocusButton(SpeedButton);
                case "aspect": return FocusButton(AspectButton);
                case "sources": return FocusButton(SourcesButton);
                case "episodes": return FocusButton(EpisodesButton);
                // "next" matches OnFocusRequested: the Next-episode card's
                // Play button, not the OSD Next button.
                case "next": return FocusButton(NextPlayButton);
                case "error":
                    if (TryNextButton.Visibility == Visibility.Visible) return FocusButton(TryNextButton);
                    return FocusButton(RetryButton);
                default:
                    return TryFocusArrival();
            }
        }

        /// <summary>Focuses a player button when it can take focus: a
        /// hidden (Collapsed) button — Sources with a single source,
        /// Episodes / Next for a movie — returns false so the caller
        /// falls back instead of reporting success. Focus() itself
        /// refuses disabled elements. No cast needed here: every target
        /// is a Button, and Focus lives on Control.</summary>
        private static bool FocusButton(Control button)
        {
            if (button == null || button.Visibility != Visibility.Visible) return false;
            return button.Focus(FocusState.Programmatic);
        }

        // ---------- ViewModel events ----------

        private void OnToastRequested(string message)
        {
            var shell = MainPage.Current;
            if (shell != null) shell.ShowToast(message);
        }

        // D4: the ViewModel navigates programmatically (end of film, next
        // episode, error fallback) with no regard for an open menu dialog.
        // Hide it first: navigating with a ContentDialog open orphans the
        // dialog over the next page, and its buttons call into a disposed
        // ViewModel. Hide() is safe while the dialog is showing; the
        // ShowAsync await then completes and its finally clears the flags.
        private void OnCloseDialogsRequested()
        {
            var dialog = _currentMenuDialog;
            if (dialog == null) return;
            try
            {
                dialog.Hide();
                Log.Write("Menu dialog hidden for programmatic navigation");
            }
            catch (Exception ex)
            {
                Log.Write("Menu dialog Hide failed: " + ex.GetType().Name);
            }
        }

        private void OnFocusRequested(string hint)
        {
            switch (hint)
            {
                case "seek":
                    SeekBar.Focus(FocusState.Programmatic);
                    break;
                case "back":
                    BackButton.Focus(FocusState.Programmatic);
                    break;
                case "next":
                    NextPlayButton.Focus(FocusState.Programmatic);
                    break;
                case "error":
                    if (TryNextButton.Visibility == Visibility.Visible) TryNextButton.Focus(FocusState.Programmatic);
                    else RetryButton.Focus(FocusState.Programmatic);
                    break;
                case "play":
                default:
                    // Web: focus Play when focus is on Back, nowhere, or
                    // outside the OSD — never yank it off another OSD button.
                    var focused = FocusManager.GetFocusedElement() as DependencyObject;
                    if (focused == null || focused == BackButton || !IsDescendantOf(focused, OsdRoot))
                    {
                        PlayPauseButton.Focus(FocusState.Programmatic);
                    }
                    break;
            }
        }

        private void OnFlashRequested(string glyph)
        {
            FlashIcon.Glyph = glyph;
            FlashBorder.Opacity = 1;
            var animation = new DoubleAnimation { From = 1, To = 0, Duration = TimeSpan.FromMilliseconds(600) };
            Storyboard.SetTarget(animation, FlashBorder);
            Storyboard.SetTargetProperty(animation, "Opacity");
            var storyboard = new Storyboard();
            storyboard.Children.Add(animation);
            storyboard.Begin();
        }

        private void OnDelayMenuRequested(object sender, EventArgs e)
        {
            var _ = OpenDelayMenuAsync();
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(PlayerViewModel.ControlsVisible):
                case nameof(PlayerViewModel.Ready):
                    UpdateOsdVisibility();
                    UpdateSubtitlePosition();
                    if (e.PropertyName == nameof(PlayerViewModel.ControlsVisible))
                    {
                        NotifyOsdVisibilityChanged();
                    }
                    break;
                case nameof(PlayerViewModel.Fraction):
                case nameof(PlayerViewModel.IsScrubbing):
                    UpdateSeekBar();
                    break;
                case nameof(PlayerViewModel.IsNextVisible):
                    if (_viewModel.IsNextVisible)
                    {
                        var _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                        {
                            if (_viewModel.IsNextVisible) NextPlayButton.Focus(FocusState.Programmatic);
                        });
                    }
                    break;
                case nameof(PlayerViewModel.HasError):
                    if (_viewModel.HasError)
                    {
                        UpdateRetryButtonStyle();
                        var _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                        {
                            if (!_viewModel.HasError) return;
                            if (TryNextButton.Visibility == Visibility.Visible) TryNextButton.Focus(FocusState.Programmatic);
                            else RetryButton.Focus(FocusState.Programmatic);
                        });
                    }
                    break;
                case nameof(PlayerViewModel.HasNextSource):
                    UpdateRetryButtonStyle();
                    break;
                case nameof(PlayerViewModel.SubtitleFontSize):
                case nameof(PlayerViewModel.SubtitleColorHex):
                case nameof(PlayerViewModel.SubtitleBackground):
                case nameof(PlayerViewModel.SubtitleOffsetPercent):
                    ApplySubtitleStyle();
                    break;
            }
        }

        private void UpdateRetryButtonStyle()
        {
            // Web: Retry is primary when there is no next source, secondary otherwise.
            RetryButton.Style = (Style)Resources[_viewModel.HasNextSource
                ? "PlayerSecondaryButtonStyle"
                : "PlayerPrimaryButtonStyle"];
        }

        // ---------- OSD / subtitle geometry ----------

        private void UpdateOsdVisibility()
        {
            // Web: the OSD is shown while loading (top only, no scrim, bottom
            // hidden) and while the controls are visible; otherwise opacity 0.
            var showOsd = _viewModel.ControlsVisible || !_viewModel.Ready;
            OsdRoot.Opacity = showOsd ? 1 : 0;
            OsdRoot.IsHitTestVisible = showOsd;
            OsdTopScrim.Visibility = _viewModel.Ready ? Visibility.Visible : Visibility.Collapsed;
            OsdBottom.Visibility = _viewModel.Ready ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// Tells the coordinator when the OSD hides/shows so it can park
        /// focus on Play/Pause while hidden and focus Play/Pause again on
        /// show (the OSD anchor — after any hide, auto or manual, the
        /// next show lands on Play/Pause). Flag-gated (same pattern as
        /// StreamsPage's NotifyContentChanged call): with the flag off
        /// nothing is notified and the old behaviour — focus stays on the
        /// hidden button — returns exactly. Only a hide with focus on an
        /// OSD element is notified: a visible NextCard/ErrorBox button
        /// keeps focus (those cards are outside OsdRoot and stay visible
        /// while the OSD is hidden). Runs inside the ControlsVisible
        /// property change, after UpdateOsdVisibility and before the
        /// ViewModel's focus hint, so a specific hint ("seek", "back",
        /// ...) still wins after it.
        /// </summary>
        private void NotifyOsdVisibilityChanged()
        {
            var coordinator = MainPage.Current?.Coordinator;
            if (coordinator == null || !FocusCoordinator.UseFocusCoordinator) return;
            if (!_viewModel.ControlsVisible)
            {
                var focused = FocusManager.GetFocusedElement() as Control;
                if (focused != null && IsDescendantOf(focused, OsdRoot))
                {
                    coordinator.NotifyOsdHidden(focused);
                }
            }
            else
            {
                coordinator.NotifyOsdShown();
            }
        }

        private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateSeekBar();
            UpdateSubtitlePosition();
        }

        private void UpdateSeekBar()
        {
            var width = SeekBarArea.ActualWidth;
            if (width <= 0) return;
            var fillWidth = width * _viewModel.Fraction;
            SeekFill.Width = fillWidth;
            SeekThumb.Margin = new Thickness(fillWidth - 5, 0, 0, 0);
            if (_viewModel.IsScrubbing)
            {
                SeekPreview.Visibility = Visibility.Visible;
                var previewWidth = SeekPreview.ActualWidth > 0 ? SeekPreview.ActualWidth : 48;
                var left = Math.Max(0, Math.Min(width - previewWidth, fillWidth - previewWidth / 2));
                SeekPreview.Margin = new Thickness(left, -30, 0, 0);
            }
            else
            {
                SeekPreview.Visibility = Visibility.Collapsed;
            }
        }

        private void ApplySubtitleStyle()
        {
            SubtitleTextBlock.FontSize = _viewModel.SubtitleFontSize;
            SubtitleTextBlock.LineHeight = _viewModel.SubtitleFontSize * 1.25;
            SubtitleTextBlock.Foreground = new SolidColorBrush(ParseColor(_viewModel.SubtitleColorHex));
            if (_viewModel.SubtitleBackground == "box")
            {
                // Web .player-subs[data-background="box"]: dark box + padding.
                SubtitleBackgroundBorder.Background = new SolidColorBrush(Color.FromArgb(0xB8, 0, 0, 0));
                SubtitleBackgroundBorder.Padding = new Thickness(6, 1, 6, 1);
                Shared.TextGlow.SetIsEnabled(SubtitleTextBlock, false);
            }
            else
            {
                // "none" (outline) and "shadow" both read through the dark
                // halo behind the glyphs; the app's TextGlow is that halo.
                SubtitleBackgroundBorder.Background = new SolidColorBrush(Colors.Transparent);
                SubtitleBackgroundBorder.Padding = new Thickness(0);
                Shared.TextGlow.SetIsEnabled(SubtitleTextBlock, true);
            }
            UpdateSubtitlePosition();
        }

        private void UpdateSubtitlePosition()
        {
            var width = RootGrid.ActualWidth;
            var height = RootGrid.ActualHeight;
            if (width <= 0 || height <= 0) return;
            // Web: bottom = subtitleOffset%, raised to max(offset, 13rem =
            // 104 epx) while the controls are visible.
            var bottom = Math.Max(height * _viewModel.SubtitleOffsetPercent / 100.0,
                _viewModel.ControlsVisible ? 104 : 0);
            var side = width * 0.08;
            SubtitleBackgroundBorder.Margin = new Thickness(side, 0, side, bottom);
        }

        private static Color ParseColor(string value)
        {
            if (string.IsNullOrEmpty(value)) return Colors.White;
            switch (value.Trim().ToLowerInvariant())
            {
                case "white": return Colors.White;
                case "yellow": return Colors.Yellow;
                case "cyan": return Colors.Cyan;
                case "green": return Colors.Green;
                case "red": return Colors.Red;
                case "black": return Colors.Black;
            }
            var hex = value.Trim().TrimStart('#');
            try
            {
                if (hex.Length == 3)
                {
                    hex = new string(new[]
                    {
                        hex[0], hex[0], hex[1], hex[1], hex[2], hex[2],
                    });
                }
                if (hex.Length == 6)
                {
                    return Color.FromArgb(0xFF,
                        byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                        byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                        byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                }
                if (hex.Length == 8)
                {
                    return Color.FromArgb(
                        byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                        byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                        byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                        byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                }
            }
            catch (Exception)
            {
                // Fall through to white below.
            }
            return Colors.White;
        }

        // ---------- Input (port of player.js onInput/onBack) ----------

        public bool HandleAction(string action, bool repeat)
        {
            // Error box visible: focus moves natively inside it; back falls
            // through to the router (which leaves the player, like web).
            if (_viewModel.HasError) return false;
            if (_viewModel.IsNextVisible)
            {
                if (action == "back")
                {
                    _viewModel.CancelNext(true);
                    return true;
                }
                return false;
            }
            switch (action)
            {
                case "back":
                    return HandleBack();
                case "x":
                case "playpause":
                    _viewModel.TogglePause();
                    _viewModel.Poke();
                    return true;
                case "lt":
                    _viewModel.SeekBy(-30);
                    _viewModel.ShowControls("seek");
                    return true;
                case "rt":
                    _viewModel.SeekBy(30);
                    _viewModel.ShowControls("seek");
                    return true;
                case "rb":
                    if (_viewModel.IsSeries)
                    {
                        var _ = _viewModel.PlayNextAsync();
                        return true;
                    }
                    return false;
                case "y":
                    var __ = OpenSubtitleMenuAsync();
                    return true;
                case "menu":
                case "view":
                    var ___ = OpenAudioMenuAsync();
                    return true;
                case "lb":
                    return false;
            }
            if (!_viewModel.ControlsVisible)
            {
                switch (action)
                {
                    case "left":
                        _viewModel.ShowControls("seek");
                        _viewModel.Scrub(-1, repeat);
                        return true;
                    case "right":
                        _viewModel.ShowControls("seek");
                        _viewModel.Scrub(1, repeat);
                        return true;
                    case "select":
                        _viewModel.TogglePause();
                        _viewModel.ShowControls("play");
                        return true;
                    case "up":
                    case "down":
                        _viewModel.ShowControls("play");
                        return true;
                }
                return false;
            }
            _viewModel.Poke();
            var focused = FocusManager.GetFocusedElement();
            if (focused == SeekBar && (action == "left" || action == "right"))
            {
                _viewModel.Scrub(action == "left" ? -1 : 1, repeat);
                return true;
            }
            if (focused == SeekBar && action == "select")
            {
                if (_viewModel.HasScrubTarget) _viewModel.CommitScrub();
                else _viewModel.TogglePause();
                return true;
            }
            // Down from a bottom-row button hides the OSD: there is
            // nowhere to navigate below the controls row, so Down
            // dismisses the buttons instead. HideControls goes through
            // the existing path — NotifyOsdHidden arms the Play/Pause
            // anchor, so the next show lands on Play/Pause. Non-repeat
            // only: a held Down must not hide-show-hide as repeats
            // alternate with the hidden branch (which shows on Down).
            // Down from the seek row or the top row is untouched and
            // keeps default focus movement.
            if (action == "down" && !repeat && IsBottomRowButton(focused))
            {
                _viewModel.HideControls();
                return true;
            }
            return false;
        }

        /// <summary>
        /// True when focus is on one of the OSD controls-row buttons
        /// (OsdBottom row 1): Rewind / PlayPause / Forward on the left,
        /// Subtitles / Audio / Speed / Aspect / Sources / Episodes /
        /// Next on the right. Down from any of these hides the OSD.
        /// </summary>
        private bool IsBottomRowButton(object focused)
        {
            return focused == RewindButton
                || focused == PlayPauseButton
                || focused == ForwardButton
                || focused == SubtitlesButton
                || focused == AudioButton
                || focused == SpeedButton
                || focused == AspectButton
                || focused == SourcesButton
                || focused == EpisodesButton
                || focused == NextButton;
        }

        private bool HandleBack()
        {
            if (_viewModel.HasScrubTarget)
            {
                _viewModel.CancelScrub();
                return true;
            }
            if (_viewModel.ControlsVisible && _viewModel.Ready && _viewModel.PlayState == "playing")
            {
                _viewModel.HideControls();
                return true;
            }
            _viewModel.Exit();
            return true;
        }

        // ---------- OSD buttons (web osdButton: action, then poke) ----------

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.Exit();
        }

        private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.TogglePause();
            _viewModel.Poke();
        }

        private void RewindButton_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.SeekBy(-10);
            _viewModel.Poke();
        }

        private void ForwardButton_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.SeekBy(10);
            _viewModel.Poke();
        }

        private void SubtitlesButton_Click(object sender, RoutedEventArgs e)
        {
            var _ = OpenSubtitleMenuAsync();
        }

        private void AudioButton_Click(object sender, RoutedEventArgs e)
        {
            var _ = OpenAudioMenuAsync();
        }

        private void SpeedButton_Click(object sender, RoutedEventArgs e)
        {
            var _ = OpenSpeedMenuAsync();
        }

        private void AspectButton_Click(object sender, RoutedEventArgs e)
        {
            var _ = OpenAspectMenuAsync();
        }

        private void SourcesButton_Click(object sender, RoutedEventArgs e)
        {
            var _ = OpenSourcesMenuAsync();
        }

        private void EpisodesButton_Click(object sender, RoutedEventArgs e)
        {
            var _ = OpenEpisodesMenuAsync();
        }

        private void NextButton_Click(object sender, RoutedEventArgs e)
        {
            var _ = _viewModel.PlayNextAsync();
        }

        private void NextPlayButton_Click(object sender, RoutedEventArgs e)
        {
            var _ = _viewModel.PlayNextAsync();
        }

        private void NextCancelButton_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.CancelNext(true);
        }

        private void TryNextButton_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.TryNextFromError();
        }

        private void RetryButton_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.RetryFromError();
        }

        private void ChooseAnotherButton_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.Exit();
        }

        // ---------- Seek bar ----------

        private void SeekBar_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_viewModel.Duration <= 0) return;
            var width = SeekBarArea.ActualWidth;
            if (width <= 0) return;
            var point = e.GetCurrentPoint(SeekBarArea).Position;
            var fraction = Math.Max(0, Math.Min(1, point.X / width));
            _pointerSeeked = true;
            _viewModel.SeekTo(fraction * _viewModel.Duration);
            e.Handled = true;
        }

        private void SeekBar_Click(object sender, RoutedEventArgs e)
        {
            // A pointer press already seeked; only a keyboard/gamepad
            // activation reaches here (commit a scrub, else toggle pause).
            if (_pointerSeeked)
            {
                _pointerSeeked = false;
                return;
            }
            if (_viewModel.HasScrubTarget) _viewModel.CommitScrub();
            else _viewModel.TogglePause();
        }

        private void SeekBar_GotFocus(object sender, RoutedEventArgs e)
        {
            // Web .osd-seek.focused: taller track, bigger thumb.
            // This is the seek bar's focus indicator (it has no focus
            // ring by design): taller + brighter track and fill, and a
            // bigger thumb, so focus stays visible without the ring.
            SeekTrack.Height = 5;
            SeekFill.Height = 5;
            SeekTrack.Background = new SolidColorBrush(Color.FromArgb(0xBF, 0xFF, 0xFF, 0xFF));
            SeekThumbScale.ScaleX = 1.6;
            SeekThumbScale.ScaleY = 1.6;
        }

        private void SeekBar_LostFocus(object sender, RoutedEventArgs e)
        {
            SeekTrack.Height = 3;
            SeekFill.Height = 3;
            SeekTrack.Background = new SolidColorBrush(Color.FromArgb(0x47, 0xFF, 0xFF, 0xFF));
            SeekThumbScale.ScaleX = 1;
            SeekThumbScale.ScaleY = 1;
        }

        // ---------- Menus (ContentDialogs from ViewModel data) ----------

        private async Task<object> ShowMenuDialogAsync(string title, List<MenuRow> rows)
        {
            var shell = MainPage.Current;
            // Re-entrancy guard: only one ContentDialog may be open at a time.
            // A second open (e.g. another Y press, or a subtitle fetch timing
            // out while a menu is already up) is ignored without touching
            // any state — no flag is raised and no dialog is shown.
            if ((shell != null && shell.DialogOpen) || _viewModel.MenuOpen)
            {
                Log.Write("Menu dialog open ignored: a dialog is already open");
                return null;
            }
            var dialog = new ContentDialog
            {
                Title = title,
                CloseButtonText = S("Cancel", "Cancel"),
            };
            var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
            object choice = null;
            Button firstButton = null;
            foreach (var row in rows)
            {
                if (row.IsHeader)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = row.Label,
                        FontSize = 9,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
                        Margin = new Thickness(0, 8, 0, 0),
                    });
                    continue;
                }
                var content = new StackPanel { Spacing = 2 };
                content.Children.Add(new TextBlock
                {
                    Text = (row.IsSelected ? "✓ " : string.Empty) + row.Label,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Colors.White),
                    TextWrapping = TextWrapping.Wrap,
                });
                if (!string.IsNullOrEmpty(row.Description))
                {
                    content.Children.Add(new TextBlock
                    {
                        Text = row.Description,
                        FontSize = 9,
                        Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)),
                        TextWrapping = TextWrapping.Wrap,
                    });
                }
                var button = new Button
                {
                    Content = content,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    MinHeight = 56,
                };
                var captured = row;
                button.Click += (s, e) => { choice = captured.Value; dialog.Hide(); };
                if (firstButton == null) firstButton = button;
                panel.Children.Add(button);
            }
            dialog.Content = panel;
            if (firstButton != null)
            {
                var first = firstButton;
                dialog.Opened += (s, e) => first.Focus(FocusState.Programmatic);
            }
            // Dialog restore: the coordinator owns it when the flag is on
            // (it captures the invoker when DialogOpen is set below, and
            // restores focus to it when DialogOpen clears); the capture
            // below is the flag-off path only (RestoreDialogInvoker no-ops
            // when the flag is on).
            var invoker = FocusManager.GetFocusedElement() as UIElement;
            shell.DialogOpen = true;
            _viewModel.MenuOpen = true;
            _currentMenuDialog = dialog;
            try
            {
                try
                {
                    await dialog.ShowAsync().AsTask().ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    // A re-entrant open throws InvalidOperationException
                    // ("Only a single ContentDialog can be open at any time");
                    // a cancelled show throws TaskCanceledException. Either way
                    // the dialog is gone, so log the type only and return no
                    // choice. The natural close path (Hide/Back) completes
                    // normally without throwing, so this never swallows a
                    // real close.
                    Log.Write("Menu dialog ShowAsync failed: " + ex.GetType().Name);
                }
            }
            finally
            {
                _currentMenuDialog = null;
                shell.DialogOpen = false;
                _viewModel.MenuOpen = false;
                RestoreDialogInvoker(invoker);
            }
            return choice;
        }

        private async Task OpenSubtitleMenuAsync()
        {
            await _viewModel.LoadAddonSubtitlesAsync(true).ConfigureAwait(true);
            if (_viewModel.Closed) return;
            var rows = new List<MenuRow>();
            foreach (var item in _viewModel.GetSubtitleMenuItems())
            {
                rows.Add(new MenuRow
                {
                    Label = item.Label,
                    Description = item.Description,
                    IsHeader = item.Kind == SubtitleMenuKind.Header,
                    IsSelected = item.IsSelected,
                    Value = item,
                });
            }
            var choice = await ShowMenuDialogAsync(S("PlayerSubtitles", "Subtitles"), rows).ConfigureAwait(true);
            var selected = choice as SubtitleMenuItem;
            if (selected != null) _viewModel.ChooseSubtitle(selected);
        }

        private async Task OpenDelayMenuAsync()
        {
            var rows = new List<MenuRow>();
            foreach (var item in _viewModel.GetDelayMenuItems())
            {
                rows.Add(new MenuRow
                {
                    Label = item.Label,
                    Description = item.Description,
                    Value = item,
                });
            }
            var choice = await ShowMenuDialogAsync(S("PlayerSubtitleDelayMenu", "Subtitle delay"), rows).ConfigureAwait(true);
            var selected = choice as DelayMenuItem;
            if (selected != null) _viewModel.ChooseDelay(selected.Step);
        }

        private async Task OpenAudioMenuAsync()
        {
            var items = _viewModel.GetAudioMenuItems();
            if (items.Count == 0)
            {
                _viewModel.RequestToast(S("PlayerNoAudioTracks", "No audio tracks found yet"));
                return;
            }
            var rows = new List<MenuRow>();
            foreach (var item in items)
            {
                rows.Add(new MenuRow
                {
                    Label = item.Label,
                    Description = item.Description,
                    IsSelected = item.IsSelected,
                    Value = item,
                });
            }
            var choice = await ShowMenuDialogAsync(S("PlayerAudio", "Audio"), rows).ConfigureAwait(true);
            var selected = choice as AudioMenuItem;
            if (selected != null) _viewModel.ChooseAudio(selected.TrackId);
        }

        private async Task OpenSpeedMenuAsync()
        {
            var rows = new List<MenuRow>();
            foreach (var item in _viewModel.GetSpeedMenuItems())
            {
                rows.Add(new MenuRow
                {
                    Label = item.Label,
                    IsSelected = item.IsSelected,
                    Value = item,
                });
            }
            var choice = await ShowMenuDialogAsync(S("PlayerPlaybackSpeed", "Playback speed"), rows).ConfigureAwait(true);
            var selected = choice as SpeedMenuItem;
            if (selected != null) _viewModel.ChooseSpeed(selected.Value);
        }

        private async Task OpenAspectMenuAsync()
        {
            var rows = new List<MenuRow>();
            foreach (var item in _viewModel.GetAspectMenuItems())
            {
                rows.Add(new MenuRow
                {
                    Label = item.Label,
                    IsSelected = item.IsSelected,
                    Value = item,
                });
            }
            var choice = await ShowMenuDialogAsync(S("PlayerAspectRatio", "Aspect ratio"), rows).ConfigureAwait(true);
            var selected = choice as AspectMenuItem;
            if (selected != null) _viewModel.ChooseAspect(selected.Value);
        }

        private async Task OpenSourcesMenuAsync()
        {
            var rows = new List<MenuRow>();
            foreach (var item in _viewModel.GetSourcesMenuItems())
            {
                var label = item.Label;
                if (!string.IsNullOrEmpty(item.Badge)) label = label + " · " + item.Badge;
                rows.Add(new MenuRow
                {
                    Label = label,
                    Description = item.Description,
                    IsSelected = item.IsSelected,
                    Value = item,
                });
            }
            var choice = await ShowMenuDialogAsync(S("PlayerSources", "Sources"), rows).ConfigureAwait(true);
            var selected = choice as SourceMenuItem;
            if (selected != null) _viewModel.ChooseSource(selected.Index);
        }

        private async Task OpenEpisodesMenuAsync()
        {
            var items = await _viewModel.GetEpisodesMenuItemsAsync().ConfigureAwait(true);
            if (items == null) return;
            var rows = new List<MenuRow>();
            foreach (var item in items)
            {
                rows.Add(new MenuRow
                {
                    Label = item.Label,
                    Description = item.Description,
                    IsSelected = item.IsSelected,
                    Value = item,
                });
            }
            var choice = await ShowMenuDialogAsync(_viewModel.EpisodesMenuTitle, rows).ConfigureAwait(true);
            var selected = choice as EpisodeMenuItem;
            if (selected != null) _viewModel.ChooseEpisode(selected.Video);
        }

        private static bool IsDescendantOf(DependencyObject element, DependencyObject ancestor)
        {
            for (var node = element; node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (node == ancestor) return true;
            }
            return false;
        }
    }
}
