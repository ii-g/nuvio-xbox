using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Nuvio.Input;
using Nuvio.Models;
using Nuvio.Services;
using Nuvio.ViewModels;
using Windows.Foundation.Metadata;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace Nuvio.Views
{
    /// <summary>
    /// Search: native TextBox, debounced run() over one row per searchCatalogs(),
    /// recent searches. Ported from views/search.js. NavigationCacheMode is Required
    /// so the query, results and focus survive back-navigation.
    /// </summary>
    internal sealed partial class SearchPage : FocusablePage, IPageInputHandler
    {
        private const int DebounceMs = 700;

        private readonly SearchViewModel _viewModel;
        private readonly FocusScrollHelper _scrollHelper = new FocusScrollHelper();
        private readonly DispatcherTimer _debounceTimer;
        private bool _focusFirstResult;
        /// <summary>Last focused element for back-navigation restore: "box" for
        /// the search box, "meta:" plus the meta id for a result card (same key
        /// scheme as HomePage._lastFocusedKey).</summary>
        private string _lastFocusedKey;
        private Storyboard _heroFadeStoryboard;
        private Storyboard _resultsFadeStoryboard;
        // Dynamic background (Apple TV style): the focused result's poster art,
        // decoded at 48x72 and box-blurred, cross-faded between two image layers
        // under a dark gradient. The art is cached by poster URL, so a poster
        // already shown costs nothing on refocus; a newer focus wins over a
        // still-loading older one via _backgroundGeneration.
        private static readonly HttpClient BackgroundHttpClient = CreateBackgroundHttpClient();
        // Cache and LRU order are only touched on the UI thread: the
        // download/decode/blur run off-thread and hand back raw pixels, and
        // the WriteableBitmap is created and cached after the await resumes
        // on the UI thread (see OnBackgroundDebounceTick).
        private readonly Dictionary<string, WriteableBitmap> _backgroundArtCache = new Dictionary<string, WriteableBitmap>();
        private readonly LinkedList<string> _backgroundArtOrder = new LinkedList<string>();
        private readonly DispatcherTimer _backgroundTimer;
        private Image _backgroundFront;
        private Storyboard _backgroundStoryboard;
        private string _backgroundUrl;
        private string _backgroundPendingUrl;
        private int _backgroundGeneration;
        private const int BackgroundDebounceMs = 350;
        private const int BackgroundDecodeWidth = 48;
        private const int BackgroundDecodeHeight = 72;
        private const int BackgroundBlurRadius = 8;
        private const int BackgroundCacheLimit = 24;
        private const int BackgroundFadeMs = 250;

        private static HttpClient CreateBackgroundHttpClient()
        {
            var client = new HttpClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            return client;
        }

        public SearchPage()
        {
            NavigationCacheMode = NavigationCacheMode.Required;
            InitializeComponent();
            // Xbox: programmatic focus must not pop the system keyboard.
            // Every D-pad move is programmatic, so without this the keyboard
            // opens on every arrival at the box (and on every Up back to it
            // from the results). The property's introduction version is not
            // pinned in the Learn "Applies to" table, so it is set only
            // where present; the min target (10.0.22000.0) predates the
            // documented 22621 view. The keyboard stays reachable: Gamepad A
            // on the box and a tap on the field open it explicitly below.
            if (ApiInformation.IsPropertyPresent("Windows.UI.Xaml.Controls.TextBox", "PreventKeyboardDisplayOnProgrammaticFocus"))
            {
                SearchBox.PreventKeyboardDisplayOnProgrammaticFocus = true;
            }
            var shell = MainPage.Current;
            _viewModel = new SearchViewModel(shell.Stremio, shell.Progress, shell.Store, shell.Navigation);
            DataContext = _viewModel;
            ApplyFlowDirection(AppSettings.EffectiveIsRightToLeft());
            Loaded += (s, e) => ApplyFlowDirection(AppSettings.EffectiveIsRightToLeft());
            _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DebounceMs) };
            _debounceTimer.Tick += OnDebounceTick;
            _backgroundTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BackgroundDebounceMs) };
            _backgroundTimer.Tick += OnBackgroundDebounceTick;
            _viewModel.SearchCompleted += OnSearchCompleted;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            SearchBox.TextChanged += OnSearchBoxTextChanged;
            SearchBox.KeyDown += OnSearchBoxKeyDown;
            GotFocus += OnGotFocus;
        }

        /// <summary>Same re-assert as HomePage: the frame can set the hosted page's
        /// FlowDirection after construction, so the direction is re-derived from the
        /// stored language here, in OnNavigatedTo and on Loaded.</summary>
        private void ApplyFlowDirection(bool rtl)
        {
            FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            // Sync page: the arrival target (the search box) exists in XAML
            // at navigate time, so the content is ready now. The router's
            // synchronous first attempt covers it; this also covers a
            // ContentReady subscriber arriving later.
            RaiseContentReady();
            ApplyFlowDirection(AppSettings.EffectiveIsRightToLeft());
            // Back-navigation preserves the cached query and results; a fresh
            // navigation re-runs the view (the web builds a new searchView per
            // route): a query param runs it, an empty one resets to recent searches.
            // Arrival focus (fresh or back) is owned by the router's
            // SettleArrivalFocus, which calls TryFocusArrival / TryFocusKey —
            // nothing focuses here.
            if (e.NavigationMode == NavigationMode.Back)
            {
                return;
            }
            var query = e.Parameter as string;
            if (!string.IsNullOrEmpty(query))
            {
                SearchBox.Text = query;
            }
            else
            {
                SearchBox.Text = string.Empty;
            }
            _focusFirstResult = false;
            RunSearch(SearchBox.Text);
            UpdateEmptyHero(false);
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _debounceTimer.Stop();
            if (MainPage.Current?.Coordinator != null && FocusCoordinator.UseFocusCoordinator)
            {
                MainPage.Current.Coordinator.StopScrolling();
            }
            else
            {
                _scrollHelper.Stop();
            }
        }

        private void OnSearchBoxTextChanged(object sender, TextChangedEventArgs e)
        {
            // Typing searches as you go (web: the 700 ms debounced live() on input;
            // the console keyboard commits through the same TextChanged).
            _debounceTimer.Stop();
            _debounceTimer.Start();
        }

        private void OnDebounceTick(object sender, object e)
        {
            _debounceTimer.Stop();
            RunSearch(SearchBox.Text);
        }

        private void OnSearchBoxKeyDown(object sender, KeyRoutedEventArgs e)
        {
            // Submit from the console keyboard (web text-submit): run at once and
            // move focus down to the first result when it lands.
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            _debounceTimer.Stop();
            _focusFirstResult = true;
            RunSearch(SearchBox.Text);
        }

        private void RunSearch(string query)
        {
            var _ = _viewModel.RunAsync(query);
        }

        private void OnSearchCompleted(object sender, EventArgs e)
        {
            if (!_focusFirstResult) return;
            _focusFirstResult = false;
            FocusFirstResult();
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SearchViewModel.IsEmptyHero))
            {
                UpdateEmptyHero(true);
            }
        }

        /// <summary>Shows the empty-state hero or the results, cross-fading between them.
        /// The hero is bound to the ViewModel state (no query and no results), never to
        /// a timer: typing a query fades it out and the results in; clearing the query
        /// brings it back. The no-animation path pins the initial (or back-navigation)
        /// state at once.</summary>
        private void UpdateEmptyHero(bool animate)
        {
            var empty = _viewModel.IsEmptyHero;
            // The empty state keeps the dark default background: the art fades out
            // when the hero returns (query cleared) and only comes back when a
            // result card takes focus.
            if (empty) ShowDefaultBackground();
            if (animate)
            {
                _heroFadeStoryboard = FadeContainer(EmptyHero, empty, _heroFadeStoryboard);
                _resultsFadeStoryboard = FadeContainer(ResultsContainer, !empty, _resultsFadeStoryboard);
            }
            else
            {
                EmptyHero.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
                EmptyHero.Opacity = 1;
                ResultsContainer.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
                ResultsContainer.Opacity = 1;
            }
        }

        /// <summary>Fades one container in or out (150 ms, the sidebar label fade). A
        /// container already in the target state is pinned instead of replaying the
        /// fade; a running fade is stopped and superseded. The Completed handler pins
        /// the end state only if the ViewModel still wants it, so a newer
        /// UpdateEmptyHero call wins over a stale fade.</summary>
        private Storyboard FadeContainer(UIElement element, bool show, Storyboard previous)
        {
            if (previous != null) previous.Stop();
            var visible = element.Visibility == Visibility.Visible && element.Opacity > 0;
            if (visible == show)
            {
                element.Opacity = show ? 1 : 0;
                element.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                return null;
            }
            if (show)
            {
                element.Visibility = Visibility.Visible;
                element.Opacity = 0;
            }
            var storyboard = new Storyboard();
            var fade = new DoubleAnimation
            {
                To = show ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(150),
            };
            Storyboard.SetTarget(fade, element);
            Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(fade);
            var target = element;
            var showTarget = show;
            storyboard.Completed += (s, e) =>
            {
                var stillWanted = ReferenceEquals(target, EmptyHero) ? _viewModel.IsEmptyHero : !_viewModel.IsEmptyHero;
                if (stillWanted != showTarget) return;
                target.Opacity = showTarget ? 1 : 0;
                if (!showTarget) target.Visibility = Visibility.Collapsed;
            };
            storyboard.Begin();
            return storyboard;
        }

        private bool TryFocusFirstResult()
        {
            var grid = FindFirstGridView(this);
            if (grid == null || grid.Items.Count == 0) return false;
            grid.UpdateLayout();
            var container = grid.ContainerFromIndex(0) as GridViewItem;
            if (container == null) return false;
            container.Focus(FocusState.Programmatic);
            return true;
        }

        private void FocusFirstResult()
        {
            TryFocusFirstResult();
        }

        // ---------- Arrival focus (IArrivalFocus, router-owned) ----------

        /// <summary>Fresh-arrival target: the search box. Called by the router's
        /// SettleArrivalFocus, which retries when this returns false.</summary>
        public override bool TryFocusArrival()
        {
            return SearchBox.Focus(FocusState.Programmatic);
        }

        /// <summary>Back-arrival target: the result for a recorded key.
        /// Keys are "box" or "meta:" plus a meta id — the same scheme
        /// OnGotFocus records into the shell registry. Returns true only
        /// when the recorded target actually took focus; returns false on
        /// a missing or unknown key, so the coordinator falls back to
        /// TryFocusArrival (the search box).</summary>
        public override bool TryFocusKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (key == "box")
            {
                return SearchBox.Focus(FocusState.Programmatic);
            }
            if (key.StartsWith("meta:", StringComparison.Ordinal))
            {
                var metaId = key.Substring(5);
                var grid = FindResultGrid(this, metaId, out var index);
                if (grid == null || index < 0 || index >= grid.Items.Count) return false;
                var container = grid.ContainerFromIndex(index) as GridViewItem;
                if (container == null)
                {
                    grid.ScrollIntoView(grid.Items[index]);
                    grid.UpdateLayout();
                    container = grid.ContainerFromIndex(index) as GridViewItem;
                }
                if (container == null) return false;
                return container.Focus(FocusState.Programmatic);
            }
            return false;
        }

        /// <summary>Finds the results row holding the card for a meta id, and its
        /// index in that row. Walks the visual tree like FindFirstGridView.</summary>
        private static GridView FindResultGrid(DependencyObject root, string metaId, out int index)
        {
            index = -1;
            var grid = root as GridView;
            if (grid != null)
            {
                for (var i = 0; i < grid.Items.Count; i++)
                {
                    var card = grid.Items[i] as CatalogCardItem;
                    if (card != null && card.Meta != null && card.Meta.Id == metaId)
                    {
                        index = i;
                        return grid;
                    }
                }
            }
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var found = FindResultGrid(VisualTreeHelper.GetChild(root, i), metaId, out index);
                if (found != null) return found;
            }
            return null;
        }

        private static GridView FindFirstGridView(DependencyObject root)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                var grid = child as GridView;
                if (grid != null) return grid;
                grid = FindFirstGridView(child);
                if (grid != null) return grid;
            }
            return null;
        }

        private void RecentChip_Click(object sender, RoutedEventArgs e)
        {
            var query = (sender as Button)?.Content as string;
            if (string.IsNullOrEmpty(query)) return;
            SearchBox.Text = query;
            _focusFirstResult = true;
            RunSearch(query);
        }

        private void SearchRowGridView_ItemClick(object sender, ItemClickEventArgs e)
        {
            var card = e.ClickedItem as CatalogCardItem;
            if (card != null && card.Meta != null) _viewModel.OpenTitle(card.Meta);
        }

        // Tapping anywhere in the borderless field (magnifier, English line)
        // focuses the box; the TextBox itself handles taps on its own text.
        // A tap is a deliberate open, so the keyboard is asked for too:
        // programmatic focus alone no longer shows it (see constructor).
        private void SearchField_Tapped(object sender, TappedRoutedEventArgs e)
        {
            SearchBox.Focus(FocusState.Programmatic);
            MainPage.ShowOnScreenKeyboard();
        }

        private void OnGotFocus(object sender, RoutedEventArgs e)
        {
            var focused = FocusManager.GetFocusedElement() as DependencyObject;
            if (focused == null) return;
            if (MainPage.Current?.Coordinator != null && FocusCoordinator.UseFocusCoordinator)
            {
                MainPage.Current.Coordinator.AnchorFocusedRowElement(focused, Scroller);
            }
            else
            {
                _scrollHelper.AnchorFocusedRowElement(focused, Scroller);
            }
            UpdateDynamicBackground(focused);
            // Track the last focused element for back-navigation restore (same
            // pattern as HomePage): the search box, or the focused result card.
            // A recent chip leaves the key alone; the box is the fallback.
            // The key is also recorded into the shell registry — the page
            // instance is destroyed on Back, so the registry is what the
            // router's TryFocusKey call reads back. The base GotFocus hook
            // cannot record these: the box is a TextBox and cards are
            // GridViewItems, neither a Button with a Tag.
            if (ReferenceEquals(focused, SearchBox))
            {
                _lastFocusedKey = "box";
                MainPage.Current?.RecordArrivalFocusKey(EntryKey, _lastFocusedKey);
            }
            else
            {
                var item = FocusScrollHelper.FindAncestorGridViewItem(focused);
                var card = item != null ? item.Content as CatalogCardItem : null;
                if (card != null && card.Meta != null)
                {
                    _lastFocusedKey = "meta:" + card.Meta.Id;
                    MainPage.Current?.RecordArrivalFocusKey(EntryKey, _lastFocusedKey);
                }
            }
        }

        /// <summary>Updates the dynamic background from the focused element: a
        /// focused result card shows its poster art (blurred) behind the page;
        /// focus anywhere else keeps the last art so typing in the search box
        /// does not flicker the background; the empty hero resets to the dark
        /// default (see UpdateEmptyHero). Uncached art is debounced 350 ms,
        /// like Home's backdrop, so a held D-pad (110 ms repeat) does not
        /// launch a download + decode + blur per card passed; cached art
        /// costs none of that and still shows at once.</summary>
        private void UpdateDynamicBackground(DependencyObject focused)
        {
            var item = FocusScrollHelper.FindAncestorGridViewItem(focused);
            var card = item != null ? item.Content as CatalogCardItem : null;
            var url = card != null && card.Meta != null ? card.Meta.Poster : null;
            if (string.IsNullOrEmpty(url)) return;
            if (url == _backgroundUrl) return;
            _backgroundUrl = url;
            // A newer focus wins over a still-loading older one, exactly as
            // before the debounce: bump the generation at schedule time, not
            // when the timer fires, so an in-flight load is already stale.
            ++_backgroundGeneration;
            WriteableBitmap cached;
            if (TryGetCachedBackgroundArt(url, out cached))
            {
                _backgroundTimer.Stop();
                _backgroundPendingUrl = null;
                ShowBackgroundArt(cached);
                return;
            }
            _backgroundPendingUrl = url;
            _backgroundTimer.Stop();
            _backgroundTimer.Start();
        }

        private async void OnBackgroundDebounceTick(object sender, object e)
        {
            _backgroundTimer.Stop();
            var url = _backgroundPendingUrl;
            _backgroundPendingUrl = null;
            if (string.IsNullOrEmpty(url) || url != _backgroundUrl) return;
            var generation = _backgroundGeneration;
            byte[] pixels;
            try
            {
                pixels = await GetBackgroundPixelsAsync(url);
            }
            catch (Exception)
            {
                return;
            }
            if (generation != _backgroundGeneration) return;
            if (pixels == null) return;
            // Back on the UI thread (the await above captures it): only the
            // bitmap creation, cache insert and display happen here.
            var art = CreateBackgroundBitmap(pixels);
            CacheBackgroundArt(url, art);
            ShowBackgroundArt(art);
        }

        /// <summary>Downloads a poster and returns its blurred 48x72 pixels.
        /// The bytes come through the platform HTTP stack, so a poster the
        /// card already loaded is normally served from its cache, not the
        /// network. Every await leaves the UI thread, so the download, the
        /// decode and the blur never compete with navigation.</summary>
        private async Task<byte[]> GetBackgroundPixelsAsync(string url)
        {
            byte[] bytes;
            try
            {
                bytes = await BackgroundHttpClient.GetByteArrayAsync(new Uri(url)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return null;
            }
            try
            {
                return await DecodeAndBlurAsync(bytes).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private bool TryGetCachedBackgroundArt(string url, out WriteableBitmap art)
        {
            if (!_backgroundArtCache.TryGetValue(url, out art)) return false;
            _backgroundArtOrder.Remove(url);
            _backgroundArtOrder.AddLast(url);
            return true;
        }

        private void CacheBackgroundArt(string url, WriteableBitmap art)
        {
            // LRU eviction of the single oldest entry, instead of clearing
            // the whole cache (which guaranteed a re-fetch storm every 24).
            if (!_backgroundArtCache.ContainsKey(url))
            {
                while (_backgroundArtCache.Count >= BackgroundCacheLimit && _backgroundArtOrder.First != null)
                {
                    _backgroundArtCache.Remove(_backgroundArtOrder.First.Value);
                    _backgroundArtOrder.RemoveFirst();
                }
                _backgroundArtOrder.AddLast(url);
            }
            _backgroundArtCache[url] = art;
        }

        /// <summary>Decodes image bytes at 48x72 and box-blurs them, returning
        /// the raw pixels. Runs off the UI thread; the tiny size is the whole
        /// performance story: the blur is ~120k pixel ops and the texture is
        /// 14 KB, so the GPU just draws one stretched quad.</summary>
        private async Task<byte[]> DecodeAndBlurAsync(byte[] bytes)
        {
            using (var stream = new InMemoryRandomAccessStream())
            {
                await stream.WriteAsync(bytes.AsBuffer()).AsTask().ConfigureAwait(false);
                stream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
                var transform = new BitmapTransform
                {
                    ScaledWidth = BackgroundDecodeWidth,
                    ScaledHeight = BackgroundDecodeHeight,
                    InterpolationMode = BitmapInterpolationMode.Fant
                };
                var pixelData = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    transform, ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
                var pixels = pixelData.DetachPixelData();
                return BoxBlur(pixels, BackgroundDecodeWidth, BackgroundDecodeHeight, BackgroundBlurRadius);
            }
        }

        /// <summary>Wraps blurred pixels in a WriteableBitmap. UI thread only
        /// (XAML object); the 14 KB pixel copy is synchronous.</summary>
        private static WriteableBitmap CreateBackgroundBitmap(byte[] pixels)
        {
            var bitmap = new WriteableBitmap(BackgroundDecodeWidth, BackgroundDecodeHeight);
            using (var pixelStream = bitmap.PixelBuffer.AsStream())
            {
                pixelStream.Write(pixels, 0, pixels.Length);
            }
            bitmap.Invalidate();
            return bitmap;
        }

        /// <summary>Separable box blur over BGRA8: a horizontal pass then a vertical
        /// pass. Two passes at radius 8 on a 48x72 image read like a wide Gaussian
        /// and cost almost nothing.</summary>
        private static byte[] BoxBlur(byte[] source, int width, int height, int radius)
        {
            var temp = new byte[source.Length];
            var result = new byte[source.Length];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    int b = 0, g = 0, r = 0, a = 0, n = 0;
                    for (var k = -radius; k <= radius; k++)
                    {
                        var xx = x + k;
                        if (xx < 0 || xx >= width) continue;
                        var i = (y * width + xx) * 4;
                        b += source[i]; g += source[i + 1]; r += source[i + 2]; a += source[i + 3];
                        n++;
                    }
                    var o = (y * width + x) * 4;
                    temp[o] = (byte)(b / n); temp[o + 1] = (byte)(g / n); temp[o + 2] = (byte)(r / n); temp[o + 3] = (byte)(a / n);
                }
            }
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    int b = 0, g = 0, r = 0, a = 0, n = 0;
                    for (var k = -radius; k <= radius; k++)
                    {
                        var yy = y + k;
                        if (yy < 0 || yy >= height) continue;
                        var i = (yy * width + x) * 4;
                        b += temp[i]; g += temp[i + 1]; r += temp[i + 2]; a += temp[i + 3];
                        n++;
                    }
                    var o = (y * width + x) * 4;
                    result[o] = (byte)(b / n); result[o + 1] = (byte)(g / n); result[o + 2] = (byte)(r / n); result[o + 3] = (byte)(a / n);
                }
            }
            return result;
        }

        /// <summary>Cross-fades the incoming art in (250 ms) over the outgoing one
        /// and brings the dark dim with it. A running cross-fade is retargeted, not
        /// queued: the live opacities are snapshotted before the running fade is
        /// stopped, because Stop() reverts animated properties to their base values
        /// and without the snapshot a retarget would jump.</summary>
        private void ShowBackgroundArt(WriteableBitmap art)
        {
            var incoming = ReferenceEquals(_backgroundFront, BackgroundImageA) ? BackgroundImageB : BackgroundImageA;
            var outgoing = _backgroundFront;
            incoming.Source = art;
            _backgroundFront = incoming;
            BeginBackgroundFade(incoming, outgoing, 1);
        }

        /// <summary>Fades the background back to the dark default (art and dim to 0).</summary>
        private void ShowDefaultBackground()
        {
            // Cancel any debounced/in-flight art so it cannot pop in over
            // the reset, and forget the shown URL so refocusing that card
            // afterwards reloads its art instead of matching the stale URL.
            _backgroundTimer.Stop();
            _backgroundPendingUrl = null;
            _backgroundUrl = null;
            ++_backgroundGeneration;
            var outgoing = _backgroundFront;
            if (outgoing == null && BackgroundDim.Opacity == 0) return;
            _backgroundFront = null;
            BeginBackgroundFade(null, outgoing, 0);
        }

        private void BeginBackgroundFade(Image incoming, Image outgoing, double dimTarget)
        {
            var incomingOpacity = incoming != null ? incoming.Opacity : 0;
            var outgoingOpacity = outgoing != null ? outgoing.Opacity : 0;
            var dimOpacity = BackgroundDim.Opacity;
            if (_backgroundStoryboard != null) _backgroundStoryboard.Stop();
            if (incoming != null) incoming.Opacity = incomingOpacity;
            if (outgoing != null) outgoing.Opacity = outgoingOpacity;
            BackgroundDim.Opacity = dimOpacity;
            var storyboard = new Storyboard();
            if (incoming != null) AddBackgroundFade(storyboard, incoming, 1);
            if (outgoing != null) AddBackgroundFade(storyboard, outgoing, 0);
            AddBackgroundFade(storyboard, BackgroundDim, dimTarget);
            _backgroundStoryboard = storyboard;
            storyboard.Begin();
        }

        private static void AddBackgroundFade(Storyboard storyboard, UIElement element, double to)
        {
            var fade = new DoubleAnimation
            {
                To = to,
                Duration = TimeSpan.FromMilliseconds(BackgroundFadeMs),
            };
            Storyboard.SetTarget(fade, element);
            Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(fade);
        }

        // Row moves by DOM index, like web focus.js horizontalRowNeighbor and
        // HomePage.HandleAction: the index is stable while the strip glides,
        // while XYFocus measures moving cards (and the 1.06 focus zoom) and can
        // skip or mis-pick a neighbour mid-glide. Falls through to XYFocus when
        // the neighbour is not realized yet.
        // No on-screen keyboard row any more (Apple TV field only): down from the
        // search box goes to the first result (or the first recent chip while the
        // empty hero shows), and up from the first results row or a recent chip
        // returns straight to the box. At the row's ends left/right fall through
        // so the router's geometric move can carry focus to the sidebar.
        public bool HandleAction(string action, bool repeat)
        {
            var focused = FocusManager.GetFocusedElement() as DependencyObject;
            if (focused == null) return false;
            // Explicit keyboard open: programmatic focus no longer shows it
            // (see constructor), so Gamepad A on the box is the way to ask
            // for it — the same TryShow path MainPage uses for text dialogs.
            // A held A repeats; the open is once per press.
            if (action == "select" && !repeat && ReferenceEquals(focused, SearchBox))
            {
                MainPage.ShowOnScreenKeyboard();
                return true;
            }
            if (action == "down" && ReferenceEquals(focused, SearchBox))
            {
                return FocusDownFromSearchBox();
            }
            if (action == "up" && (IsFirstResultsRow(focused) || IsDescendantOf(focused, EmptyHero)))
            {
                SearchBox.Focus(FocusState.Programmatic);
                return true;
            }
            if (action == "left" || action == "right")
            {
                var item = FocusScrollHelper.FindAncestorGridViewItem(focused);
                var grid = item != null ? ItemsControl.ItemsControlFromItemContainer(item) as GridView : null;
                if (grid != null)
                {
                    var index = grid.IndexFromContainer(item);
                    var rtl = grid.FlowDirection == FlowDirection.RightToLeft;
                    var step = action == "left" ? (rtl ? 1 : -1) : (rtl ? -1 : 1);
                    var target = index + step;
                    if (target >= 0 && target < grid.Items.Count)
                    {
                        var container = grid.ContainerFromIndex(target) as GridViewItem;
                        if (container != null)
                        {
                            container.Focus(FocusState.Programmatic);
                            return true;
                        }
                    }
                    else
                    {
                        // Past the row's end. Forward stops dead (build 148: the row must
                        // not drop to the row below); toward the sidebar falls through so
                        // the router can move focus into the strip, as in the web UI.
                        var forward = rtl ? action == "left" : action == "right";
                        if (forward) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>Down from the search box: the first result when results exist,
        /// else the first recent chip while the empty hero shows, else nowhere (the
        /// move is swallowed so the router does not wander).</summary>
        private bool FocusDownFromSearchBox()
        {
            if (TryFocusFirstResult()) return true;
            if (_viewModel.IsRecentVisible)
            {
                var chip = FindFirstButton(EmptyHero);
                if (chip != null)
                {
                    chip.Focus(FocusState.Programmatic);
                    return true;
                }
            }
            return true;
        }

        private bool IsFirstResultsRow(DependencyObject focused)
        {
            var item = FocusScrollHelper.FindAncestorGridViewItem(focused);
            if (item == null) return false;
            var grid = ItemsControl.ItemsControlFromItemContainer(item) as GridView;
            return grid != null && ReferenceEquals(grid, FindFirstGridView(this));
        }

        private static bool IsDescendantOf(DependencyObject element, DependencyObject ancestor)
        {
            for (var node = element; node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (ReferenceEquals(node, ancestor)) return true;
            }
            return false;
        }

        private static Button FindFirstButton(DependencyObject root)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                var button = child as Button;
                if (button != null) return button;
                button = FindFirstButton(child);
                if (button != null) return button;
            }
            return null;
        }
    }
}
