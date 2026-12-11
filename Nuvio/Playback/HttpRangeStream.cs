using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Nuvio.Diagnostics;

namespace Nuvio.Playback
{
    /// <summary>Thrown when a range request is answered HTTP 416 (the
    /// requested start is past the server's end of the media). Only the
    /// first 416 per stream throws; later ones stay silent end-of-stream
    /// (see OpenRangeAsync). Carries positions only — no URL, no headers.</summary>
    internal sealed class HttpRangeNotSatisfiableException : IOException
    {
        public HttpRangeNotSatisfiableException(long position, long length)
            : base("The server returned HTTP 416 for a range starting at byte " + position + ".")
        {
            Position = position;
            Length = length;
        }

        public long Position { get; }
        public long Length { get; }
    }

    /// <summary>
    /// Session memory for hosts that rejected the User-Agent we sent with
    /// HTTP 428/403 (the NuvioTV lesson: some origins treat a browser-like
    /// UA as a precondition failure, not a rate limit). Shared by
    /// HttpRangeStream (FFmpeg/native range reads) and HttpMediaInput
    /// (VLC), so a host learned on one engine starts with the simple UA
    /// on the other. Bounded to 64 hosts, oldest evicted first. A host is
    /// remembered only once the simple-UA retry gets a response that is
    /// not itself 428/403 — proof the simple UA passed the gate — so a
    /// dead or expired link cannot poison later streams from the same
    /// host that need their original UA. Host names only, never URLs.
    /// </summary>
    internal static class UserAgentFallback
    {
        internal const string SimpleUserAgent = "NuvioPlayer/1.0";
        private const int MaxRememberedHosts = 64;
        private static readonly object Sync = new object();
        private static readonly HashSet<string> Hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Queue<string> Order = new Queue<string>();

        internal static bool IsUserAgentRejection(int statusCode)
        {
            return statusCode == 428 || statusCode == 403;
        }

        internal static bool IsRemembered(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            lock (Sync)
            {
                return Hosts.Contains(host);
            }
        }

        internal static void Remember(string host)
        {
            if (string.IsNullOrEmpty(host)) return;
            lock (Sync)
            {
                if (!Hosts.Add(host)) return;
                Order.Enqueue(host);
                while (Hosts.Count > MaxRememberedHosts)
                {
                    Hosts.Remove(Order.Dequeue());
                }
            }
        }
    }

    /// <summary>
    /// Seekable HTTP stream for media sources that need request headers. It requests bounded byte
    /// ranges, so playback does not buffer an entire video in memory. Servers that ignore Range are
    /// still streamed from the beginning when the player seeks.
    /// </summary>
    internal sealed class HttpRangeStream : Stream
    {
        // Larger sequential ranges reduce request/round-trip stalls on high-bitrate Xbox playback.
        // The response body is streamed, so this does not buffer the whole range in memory.
        private const int RangeSize = 4 * 1024 * 1024;
        // R1: a transient range failure must not kill the open. Log 33 showed
        // the same URL failing HTTP 500 and then succeeding ~11s later, so a
        // failed round-trip gets bounded retries with backoff instead of
        // failing the open at once. Non-transient statuses fail immediately.
        private const int MaxRangeAttempts = 3;
        private const int MaxRetryWaitMs = 5000;
        // R2: how many times a 0-byte read mid-range reopens the range
        // before failing loudly instead of ending playback silently.
        private const int MaxZeroReadReopens = 2;
        // 6.6: bound on the headers phase of one request (15s). The linked
        // token cancels only SendAsync with ResponseHeadersRead, which
        // completes on headers — a slow-but-healthy 4MB body download is
        // never cut short by it. No HttpClient.Timeout: that would bound
        // the whole body download (4MB in 15s needs ~2.1 Mbps) and turn
        // a slow connection into a failed open.
        private const int HeaderTimeoutSeconds = 15;
        private readonly HttpClient _client;
        private readonly Uri _uri;
        // Effective User-Agent for this stream, sent per request (never
        // via DefaultRequestHeaders, so it can switch mid-stream). Starts
        // as the stream-supplied UA, the simple UA for a remembered host,
        // or "NuvioUWP"; switches to the simple UA after a 428/403 (see
        // OpenRangeAsync). Only touched under _readGate / during create.
        private string _userAgent;
        private readonly SemaphoreSlim _readGate = new SemaphoreSlim(1, 1);
        private HttpResponseMessage _response;
        private Stream _responseStream;
        private long _position;
        private long _responsePosition;
        private long _responseEnd;
        private bool _disposed;
        // 6.1b: the first 416 per stream throws (the player reopens the
        // source from byte 0 once); later 416s stay silent end-of-stream.
        // A fresh instance is created per source, so no explicit reset.
        private bool _retriedFromZeroOn416;

        private HttpRangeStream(HttpClient client, Uri uri, long length, string contentType, string userAgent)
        {
            _client = client;
            _uri = uri;
            _userAgent = userAgent;
            // length < 0 means the server never reported one: Length reports
            // long.MaxValue so the stream stays seekable/readable and WMF can
            // still play it; the end is signalled by a 0-byte read instead.
            _unknownLength = length < 0;
            _length = _unknownLength ? long.MaxValue : length;
            ContentType = string.IsNullOrWhiteSpace(contentType) ||
                contentType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)
                ? GuessContentType(uri) : contentType;
        }

        public string ContentType { get; }
        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => _length;
        private readonly long _length;
        private readonly bool _unknownLength;

        public override long Position
        {
            get { return _position; }
            set { Seek(value, SeekOrigin.Begin); }
        }

        /// <summary>Sends one request with a 15s bound on the headers
        /// phase only (see HeaderTimeoutSeconds). A timeout throws
        /// TimeoutException; a caller cancellation rethrows the original
        /// cancellation, so the two are never confused.</summary>
        private static async Task<HttpResponseMessage> SendWithHeaderTimeoutAsync(HttpClient client, HttpRequestMessage request, CancellationToken token)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(HeaderTimeoutSeconds));
                try
                {
                    return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    if (token.IsCancellationRequested) throw;
                    throw new TimeoutException("The media request timed out after 15s waiting for response headers.");
                }
            }
        }

        public static async Task<HttpRangeStream> CreateAsync(Uri uri, IDictionary<string, string> headers, CancellationToken token)
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = true };
            var client = new HttpClient(handler);
            try
            {
                var userAgent = AddDefaultHeaders(client, headers, uri);
                long? length = null;
                string contentType = null;

                // A failed HEAD must not kill playback: some origins reject HEAD
                // outright while serving GET fine. A 428/403 here is not
                // retried on the HEAD itself: the GET probe below (or the
                // first range read) runs the simple-UA retry, so a
                // HEAD-only rejection never switches the UA for the media.
                try
                {
                    using (var head = new HttpRequestMessage(HttpMethod.Head, uri))
                    {
                        head.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                        using (var response = await SendWithHeaderTimeoutAsync(client, head, token))
                        {
                            if (response.IsSuccessStatusCode)
                            {
                                length = response.Content.Headers.ContentLength;
                                contentType = response.Content.Headers.ContentType == null ? null : response.Content.Headers.ContentType.MediaType;
                            }
                            else
                            {
                                Log.Write("Media HEAD request for host " + uri.Host + " returned HTTP " + (int)response.StatusCode + "; continuing with a range probe");
                            }
                        }
                    }
                }
                catch (TimeoutException)
                {
                    Log.Write("Media HEAD request timed out after 15s for host " + uri.Host + "; continuing with a range probe");
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    Log.Write("Media HEAD request failed for host " + uri.Host + "; continuing with a range probe (" + ex.Message + ")");
                }

                if (!length.HasValue || length.Value <= 0)
                {
                    // A 0-0 range probe is only a hint. Some servers answer it with
                    // 403/405 while serving the media itself, so never throw here:
                    // an unsuccessful probe just means the length stays unknown.
                    try
                    {
                        // One immediate retry with the simple UA on
                        // 428/403: the probe is a real GET, so a rejection
                        // here is the UA gate the range reads would hit.
                        var probeRetriedWithSimpleUserAgent = false;
                        string pendingRememberFinalHost = null;
                        while (true)
                        {
                            using (var probe = new HttpRequestMessage(HttpMethod.Get, uri))
                            {
                                probe.Headers.Range = new RangeHeaderValue(0, 0);
                                probe.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                                using (var response = await SendWithHeaderTimeoutAsync(client, probe, token))
                                {
                                    var statusCode = (int)response.StatusCode;
                                    var finalHost = FinalHost(response);
                                    if (probeRetriedWithSimpleUserAgent && !UserAgentFallback.IsUserAgentRejection(statusCode))
                                    {
                                        UserAgentFallback.Remember(uri.Host);
                                        UserAgentFallback.Remember(pendingRememberFinalHost);
                                        UserAgentFallback.Remember(finalHost);
                                    }
                                    if (response.IsSuccessStatusCode)
                                    {
                                        var range = response.Content.Headers.ContentRange;
                                        length = range != null && range.Length.HasValue
                                            ? range.Length
                                            : response.Content.Headers.ContentLength;
                                        if (string.IsNullOrWhiteSpace(contentType) && response.Content.Headers.ContentType != null)
                                            contentType = response.Content.Headers.ContentType.MediaType;
                                        break;
                                    }
                                    if (UserAgentFallback.IsUserAgentRejection(statusCode) &&
                                        !probeRetriedWithSimpleUserAgent &&
                                        !string.Equals(userAgent, UserAgentFallback.SimpleUserAgent, StringComparison.OrdinalIgnoreCase))
                                    {
                                        probeRetriedWithSimpleUserAgent = true;
                                        pendingRememberFinalHost = finalHost;
                                        userAgent = UserAgentFallback.SimpleUserAgent;
                                        Log.Write("Media range probe for host " + uri.Host + " returned HTTP " + statusCode + "; retrying once with simple User-Agent " + UserAgentFallback.SimpleUserAgent);
                                        continue;
                                    }
                                    Log.Write("Media range probe for host " + uri.Host + " returned HTTP " + statusCode + "; continuing without a known length");
                                    break;
                                }
                            }
                        }
                    }
                    catch (TimeoutException)
                    {
                        Log.Write("Media range probe timed out after 15s for host " + uri.Host + "; continuing without a known length");
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        Log.Write("Media range probe failed for host " + uri.Host + "; continuing without a known length (" + ex.Message + ")");
                    }
                }

                if (!length.HasValue || length.Value <= 0)
                {
                    Log.Write("The server did not report the media length for host " + uri.Host + "; streaming with an unknown length");
                    length = -1;
                }

                return new HttpRangeStream(client, uri, length.Value, contentType, userAgent);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        // Applies every stream header except User-Agent to the client's
        // defaults and returns the effective User-Agent, which is sent
        // per request instead: a 428/403 must be able to switch it
        // mid-stream, and DefaultRequestHeaders is not a safe thing to
        // mutate once requests have started. A remembered host (see
        // UserAgentFallback) overrides even a stream-supplied UA.
        private static string AddDefaultHeaders(HttpClient client, IDictionary<string, string> headers, Uri uri)
        {
            string suppliedUserAgent = null;
            if (headers != null)
            {
                foreach (var header in headers)
                {
                    if (string.IsNullOrWhiteSpace(header.Key) ||
                        header.Key.Equals("Range", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                    {
                        // First applicable supplied UA wins. Applicability
                        // is tested on a throwaway request so a value the
                        // stack cannot apply falls back exactly as before
                        // (R4) instead of leaving requests with no UA.
                        if (suppliedUserAgent == null && CanApplyUserAgent(header.Value ?? string.Empty))
                            suppliedUserAgent = header.Value ?? string.Empty;
                        else if (suppliedUserAgent == null)
                            Log.Write("Skipping media request header 'User-Agent' for host " + uri.Host + ": the native HTTP stack cannot apply it");
                        continue;
                    }

                    // R4: one bad header from addon data must not kill the
                    // open. Skip it, log its name only (never its value),
                    // and continue with the remaining headers.
                    bool applied;
                    try
                    {
                        applied = client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value ?? string.Empty);
                    }
                    catch (Exception)
                    {
                        applied = false;
                    }
                    if (!applied)
                    {
                        Log.Write("Skipping media request header '" + SafeHeaderName(header.Key) + "' for host " + uri.Host + ": the native HTTP stack cannot apply it");
                        continue;
                    }
                }
            }
            if (UserAgentFallback.IsRemembered(uri.Host))
            {
                Log.Write("Host " + uri.Host + " rejected the previous User-Agent earlier this session; using simple User-Agent " + UserAgentFallback.SimpleUserAgent + " from the start");
                return UserAgentFallback.SimpleUserAgent;
            }
            // Some origins (and CDNs) reject requests with no User-Agent at all.
            return suppliedUserAgent ?? "NuvioUWP";
        }

        private static bool CanApplyUserAgent(string value)
        {
            try
            {
                using (var probe = new HttpRequestMessage())
                {
                    return probe.Headers.TryAddWithoutValidation("User-Agent", value);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Host that actually answered, after redirects (Microsoft Learn:
        // HttpResponseMessage.RequestMessage points at the final request
        // message; applies to UWP 10.0). The rejection may come from a
        // redirect target while later requests still start at uri.Host,
        // so callers remember both. Host only, never the full URL.
        private static string FinalHost(HttpResponseMessage response)
        {
            var requestUri = response.RequestMessage == null ? null : response.RequestMessage.RequestUri;
            return requestUri == null ? null : requestUri.Host;
        }

        // Header names come from addon data, so only a plain token-shaped
        // name is ever written to the log; anything else is not logged.
        private static string SafeHeaderName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "(empty)";
            foreach (var c in name)
            {
                if (!(char.IsLetterOrDigit(c) || c == '-' || c == '_')) return "(invalid header name)";
            }
            return name;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(HttpRangeStream));
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset + count > buffer.Length) throw new ArgumentOutOfRangeException();
            if (count == 0 || _position >= Length) return 0;

            var gateStart = Environment.TickCount;
            await _readGate.WaitAsync(cancellationToken);
            var gateWaitMs = Environment.TickCount - gateStart;
            try
            {
                if (_position >= Length) return 0;
                // R2: a 0-byte read before the end of the range means the
                // response was cut short, not end-of-stream. Reopen the
                // range from _position and continue; after bounded reopens
                // fail loudly so FFmpeg reports an error instead of ending
                // playback silently. A genuine end of range (available <= 0,
                // e.g. after a 416) still returns 0 as before.
                var zeroReopens = 0;
                while (true)
                {
                    if (_responseStream == null || _position != _responsePosition || _position >= _responseEnd)
                        await OpenRangeAsync(cancellationToken, gateWaitMs);

                    var available = (int)Math.Min(count, Math.Min(int.MaxValue, _responseEnd - _position));
                    if (available <= 0) return 0;
                    var read = await _responseStream.ReadAsync(buffer, offset, available, cancellationToken);
                    if (read > 0)
                    {
                        _position += read;
                        _responsePosition += read;
                        return read;
                    }
                    if (zeroReopens >= MaxZeroReadReopens)
                    {
                        Log.Write("FFmpeg range read ended early for host " + _uri.Host + " at byte " + _position + " after " + (zeroReopens + 1) + " empty reads; failing the read instead of ending playback");
                        throw new IOException("The media response ended before the requested range was complete.");
                    }
                    zeroReopens++;
                    Log.Write("FFmpeg range read returned 0 bytes for host " + _uri.Host + " at byte " + _position + " before the end of the range; reopening the range (attempt " + zeroReopens + "/" + MaxZeroReadReopens + ")");
                    CloseResponse();
                }
            }
            finally
            {
                _readGate.Release();
            }
        }

        private async Task OpenRangeAsync(CancellationToken token, int gateWaitMs)
        {
            CloseResponse();
            var start = _position;
            var end = Math.Min(Length - 1, start + RangeSize - 1);
            HttpResponseMessage response = null;
            var attempt = 0;
            // 428/403 simple-UA retry state: at most one per range open,
            // immediate, and outside the transient attempt budget. The
            // host is remembered only when the retry's response is not
            // itself 428/403 (see UserAgentFallback); pending* carries
            // that decision across the retry (and across any transient
            // retries that follow it).
            var retriedWithSimpleUserAgent = false;
            string userAgentBeforeRetry = null;
            string pendingRememberFinalHost = null;
            var pendingRemember = false;

            // Retry loop: only the range request itself is retried, and only
            // for transient failures (5xx/429/408 or a network blip) plus
            // the one 428/403 simple-UA retry. A 416 returns at once (end
            // of stream), other 4xx fail at once, and body handling below
            // (wrong offset, skip cap) is deterministic so it is never
            // retried.
            while (true)
            {
                attempt++;
                var request = new HttpRequestMessage(HttpMethod.Get, _uri);
                request.Headers.Range = new RangeHeaderValue(start, end);
                request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
                try
                {
                    var getStart = Environment.TickCount;
                    try
                    {
                        response = await SendWithHeaderTimeoutAsync(_client, request, token);
                    }
                    catch (HttpRequestException ex) when (attempt < MaxRangeAttempts)
                    {
                        token.ThrowIfCancellationRequested();
                        var blipWaitMs = RetryBackoffMs(attempt);
                        Log.Write("FFmpeg range read failed for host " + _uri.Host + ": " + ex.Message + " (attempt " + attempt + "/" + MaxRangeAttempts + "), retrying in " + blipWaitMs + "ms");
                        request.Dispose();
                        await Task.Delay(blipWaitMs, token);
                        continue;
                    }
                    catch (TimeoutException) when (attempt < MaxRangeAttempts)
                    {
                        token.ThrowIfCancellationRequested();
                        var timeoutWaitMs = RetryBackoffMs(attempt);
                        Log.Write("FFmpeg range request timed out after 15s waiting for headers for host " + _uri.Host + " (bytes=" + start + "-" + end + " attempt " + attempt + "/" + MaxRangeAttempts + "), retrying in " + timeoutWaitMs + "ms");
                        request.Dispose();
                        await Task.Delay(timeoutWaitMs, token);
                        continue;
                    }
                    var getMs = Environment.TickCount - getStart;
                    Log.Write("FFmpeg range read: bytes=" + start + "-" + end + " getMs=" + getMs + " gateWaitMs=" + gateWaitMs);
                    var finalHost = FinalHost(response);
                    request.Dispose();
                    if (pendingRemember)
                    {
                        pendingRemember = false;
                        if (!UserAgentFallback.IsUserAgentRejection((int)response.StatusCode))
                        {
                            // The simple UA passed the gate: remember the
                            // request host and the redirect target so
                            // later requests start simple.
                            UserAgentFallback.Remember(_uri.Host);
                            UserAgentFallback.Remember(pendingRememberFinalHost);
                            UserAgentFallback.Remember(finalHost);
                        }
                        else if (userAgentBeforeRetry != null)
                        {
                            // Rejected with the simple UA too: restore the
                            // original UA for any later read on this
                            // stream and remember nothing.
                            _userAgent = userAgentBeforeRetry;
                        }
                        pendingRememberFinalHost = null;
                        userAgentBeforeRetry = null;
                    }
                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        if (!_retriedFromZeroOn416)
                        {
                            // The requested start is past the server's end
                            // of the media (stale length, or a resume past
                            // the end): throw once so the player can reopen
                            // the source from byte 0 instead of reading a
                            // silent end-of-stream. A later 416 stays EOF.
                            _retriedFromZeroOn416 = true;
                            var at = start;
                            var knownLength = Length;
                            response.Dispose();
                            Log.Write("FFmpeg range request returned HTTP 416 for host " + _uri.Host + " at byte " + at + " (length=" + knownLength + "); retrying the source from byte 0 once");
                            throw new HttpRangeNotSatisfiableException(at, knownLength);
                        }
                        // Past the end of a stream whose length was never reported:
                        // signal end-of-stream instead of failing the read.
                        _responseEnd = _position;
                        _responsePosition = _position;
                        response.Dispose();
                        return;
                    }
                    if (response.IsSuccessStatusCode) break;
                    var status = (int)response.StatusCode;
                    if (UserAgentFallback.IsUserAgentRejection(status) &&
                        !retriedWithSimpleUserAgent &&
                        !string.Equals(_userAgent, UserAgentFallback.SimpleUserAgent, StringComparison.OrdinalIgnoreCase))
                    {
                        // UA rejection, not a rate limit: retry the same
                        // range at once with the simple UA. attempt-- keeps
                        // this outside the transient budget, so a following
                        // 429/5xx still gets its full retries (with the
                        // simple UA, and Retry-After honored as before).
                        retriedWithSimpleUserAgent = true;
                        userAgentBeforeRetry = _userAgent;
                        pendingRememberFinalHost = finalHost;
                        pendingRemember = true;
                        _userAgent = UserAgentFallback.SimpleUserAgent;
                        Log.Write("FFmpeg range read for host " + _uri.Host + " returned HTTP " + status + "; retrying once with simple User-Agent " + UserAgentFallback.SimpleUserAgent);
                        response.Dispose();
                        response = null;
                        attempt--;
                        continue;
                    }
                    if (!IsTransientStatus(status) || attempt >= MaxRangeAttempts)
                    {
                        response.EnsureSuccessStatusCode();
                    }
                    var waitMs = RetryWaitMs(response, attempt);
                    Log.Write("FFmpeg range read failed for host " + _uri.Host + ": HTTP " + status + " (attempt " + attempt + "/" + MaxRangeAttempts + "), retrying in " + waitMs + "ms");
                    response.Dispose();
                    response = null;
                    await Task.Delay(waitMs, token);
                }
                catch
                {
                    request.Dispose();
                    response?.Dispose();
                    throw;
                }
            }

            try
            {
                var stream = await response.Content.ReadAsStreamAsync();
                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var contentRange = response.Content.Headers.ContentRange;
                    var actualStart = contentRange != null && contentRange.From.HasValue ? contentRange.From.Value : start;
                    if (actualStart != start)
                    {
                        stream.Dispose();
                        response.Dispose();
                        throw new IOException("The server returned a byte range at the wrong offset.");
                    }
                    var responseLength = response.Content.Headers.ContentLength;
                    _responseEnd = Math.Min(Length, start + (responseLength.HasValue ? responseLength.Value : end - start + 1));
                    _responsePosition = start;
                }
                else
                {
                    // Some origins ignore Range and return 200. Consume forward without keeping the
                    // whole response in memory; seeks may re-request from byte zero.
                    if (start > 0)
                        await SkipAsync(stream, start, token);
                    _responseEnd = Length;
                    _responsePosition = start;
                }

                _response = response;
                _responseStream = stream;
            }
            catch
            {
                response?.Dispose();
                throw;
            }
        }

        private static bool IsTransientStatus(int status)
        {
            return status == 408 || status == 429 || (status >= 500 && status < 600);
        }

        private static int RetryBackoffMs(int attempt)
        {
            return attempt <= 1 ? 500 : 1000;
        }

        private static int RetryWaitMs(HttpResponseMessage response, int attempt)
        {
            var waitMs = RetryBackoffMs(attempt);
            var retryAfter = RetryAfterSeconds(response);
            if (retryAfter.HasValue)
                waitMs = Math.Max(waitMs, (int)Math.Min(MaxRetryWaitMs, retryAfter.Value * 1000));
            return Math.Min(waitMs, MaxRetryWaitMs);
        }

        // Same Retry-After reading as HttpService: a delta in seconds, or an
        // absolute date. Only the numeric wait is ever logged, never headers.
        private static double? RetryAfterSeconds(HttpResponseMessage response)
        {
            var retry = response.Headers.RetryAfter;
            if (retry == null) return null;
            if (retry.Delta.HasValue) return Math.Max(0, retry.Delta.Value.TotalSeconds);
            if (retry.Date.HasValue) return Math.Max(0, (retry.Date.Value - DateTimeOffset.UtcNow).TotalSeconds);
            return null;
        }

        // R3: cap for skipping past a server that ignores Range. Without
        // one, a late seek in a multi-GB file downloads gigabytes before
        // resuming. 32 MB still covers header/probe seeks and short resumes
        // while a deep seek on a range-less server fails fast and loudly.
        private const long MaxSkipBytes = 32L * 1024 * 1024;

        private async Task SkipAsync(Stream stream, long bytes, CancellationToken token)
        {
            var scratch = new byte[32 * 1024];
            var skipped = 0L;
            while (skipped < bytes)
            {
                token.ThrowIfCancellationRequested();
                var allowance = MaxSkipBytes - skipped;
                if (allowance <= 0)
                {
                    Log.Write("FFmpeg range skip gave up for host " + _uri.Host + ": the server ignores byte ranges and the seek target is " + bytes + " bytes in, past the " + MaxSkipBytes + "-byte skip limit");
                    throw new IOException("The server ignores byte ranges and the seek position is beyond the skip limit.");
                }
                var read = await stream.ReadAsync(scratch, 0, (int)Math.Min(scratch.Length, Math.Min(bytes - skipped, allowance)), token);
                if (read <= 0) throw new EndOfStreamException("The server ended the media before the requested seek position.");
                skipped += read;
            }
        }

        private static string GuessContentType(Uri uri)
        {
            switch (Path.GetExtension(uri.AbsolutePath).ToLowerInvariant())
            {
                case ".mp4": case ".m4v": return "video/mp4";
                case ".mkv": return "video/x-matroska";
                case ".webm": return "video/webm";
                case ".mov": return "video/quicktime";
                case ".ts": return "video/mp2t";
                case ".avi": return "video/x-msvideo";
                case ".mp3": return "audio/mpeg";
                case ".m4a": return "audio/mp4";
                default: return "application/octet-stream";
            }
        }

        private void CloseResponse()
        {
            try { _responseStream?.Dispose(); } catch { }
            try { _response?.Dispose(); } catch { }
            _responseStream = null;
            _response = null;
            _responsePosition = _position;
            _responseEnd = _position;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(HttpRangeStream));
            long target;
            switch (origin)
            {
                case SeekOrigin.Begin: target = offset; break;
                case SeekOrigin.Current: target = _position + offset; break;
                case SeekOrigin.End:
                    if (_unknownLength) throw new NotSupportedException("The media length is unknown, so seeking from the end is not supported.");
                    target = Length + offset;
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(origin));
            }
            if (target < 0 || target > Length)
            {
                // 6.1a: clamp instead of throwing — the framework asks for
                // positions past the end (a resume past a shorter file), and
                // a throw there kills the open. The original target is
                // logged: a clamp turns an explicit seek failure into a
                // clean end-of-stream, so the log must show what was asked.
                // Length == long.MaxValue (unknown length) never clamps.
                Log.Write("FFmpeg seek clamped: requested=" + target + " length=" + Length +
                    " clamped=" + Math.Max(0, Math.Min(target, Length)) + " host=" + _uri.Host);
            }
            if (target < 0) target = 0;
            if (target > Length) target = Length;
            if (target != _position)
            {
                _position = target;
                CloseResponse();
            }
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            _disposed = true;
            if (disposing)
            {
                CloseResponse();
                _client.Dispose();
                _readGate.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
