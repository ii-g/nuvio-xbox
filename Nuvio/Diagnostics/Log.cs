using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace Nuvio.Diagnostics
{
    /// <summary>
    /// Plain-text log of startup and playback in the app's LocalState folder. On Xbox, download it
    /// from Device Portal: File explorer > LocalAppData > (this app's package) > LocalState.
    /// Write only enqueues the formatted line; one background writer appends batches to the file,
    /// so no caller thread (UI, VLC, demux read) ever blocks on file I/O or on a lock held during it.
    /// </summary>
    internal static class Log
    {
        private const string FileName = "nuvio-vlc.log";
        private const string PreviousFileName = "nuvio-vlc.previous.log";
        private const long MaxChars = 1024 * 1024;
        // Bounds memory if the writer falls behind (e.g. a warning storm): past this many queued
        // lines, Write drops the new line and counts it instead of blocking the caller.
        private const int MaxQueuedLines = 4096;
        private const int MaxBatchLines = 1024;
        // The writer wakes at least this often, and immediately once this many lines are queued.
        private const int FlushIntervalMs = 500;
        private const int WakeBatchLines = 64;
        // Flush gives up after this long rather than hang its caller if the writer is stuck.
        private const int FlushWaitMs = 2000;

        private static readonly object Sync = new object();
        private static readonly ManualResetEventSlim Wake = new ManualResetEventSlim(false);
        private static readonly Queue<string> Pending = new Queue<string>();
        private static volatile string _path;
        private static volatile bool _capReached;
        private static bool _writerStarted;
        private static long _written;
        private static long _enqueued;
        private static long _processed;
        private static long _dropped;

        public static void Start()
        {
            try
            {
                var folder = ApplicationData.Current.LocalFolder.Path;
                _path = Path.Combine(folder, FileName);
                if (File.Exists(_path))
                {
                    File.Copy(_path, Path.Combine(folder, PreviousFileName), true);
                    File.Delete(_path);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Log start failed: " + ex);
            }
            // Even if rotating the previous log failed, _path may be set; keep logging to it,
            // as the synchronous version did.
            lock (Sync)
            {
                if (_writerStarted || _path == null)
                {
                    return;
                }
                _writerStarted = true;
            }
            Task.Run(WriterLoop);
        }

        public static void Write(string message)
        {
            var line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + message;
            Debug.WriteLine(line);
            if (_path == null || _capReached)
            {
                return;
            }
            var wake = false;
            lock (Sync)
            {
                if (Pending.Count >= MaxQueuedLines)
                {
                    _dropped++;
                    return;
                }
                Pending.Enqueue(line);
                _enqueued++;
                wake = Pending.Count >= WakeBatchLines;
            }
            if (wake)
            {
                Wake.Set();
            }
        }

        public static void Error(string context, Exception ex)
        {
            Write(context + ": " + ex);
        }

        /// <summary>
        /// One-line memory/thread counter snapshot for the VLC open/exit/
        /// re-create cycle, so a rising baseline across cycles (native
        /// threads or handles left behind by a dispose/re-create) is
        /// visible in one log. Log-only: every counter is read in its own
        /// try/catch and reported as n/a when the platform refuses it, so
        /// instrumentation can never break playback. APIs, verified
        /// against Microsoft Learn: Windows.System.MemoryManager
        /// AppMemoryUsage/AppMemoryUsageLimit/AppMemoryUsageLevel (UWP,
        /// since 10.0.10240.0, already used by FfmpegPlayer);
        /// GC.GetTotalMemory(false) (UWP 10.0; false so no collection is
        /// forced); ThreadPool.GetMaxThreads/GetAvailableThreads and
        /// Process.GetCurrentProcess/Threads/HandleCount (.NET Standard
        /// 2.0, which the UWP .NET Core 6.2.14 package implements — the
        /// Process counters may still be refused inside the AppContainer
        /// at runtime, hence the per-counter n/a). poolBusy is
        /// max-available per Microsoft Learn's GetAvailableThreads
        /// definition. No URLs or tokens: context is a fixed label.
        /// </summary>
        public static void Counters(string context)
        {
            string appMem;
            try
            {
                var usageMb = Windows.System.MemoryManager.AppMemoryUsage / (1024 * 1024);
                var limitMb = Windows.System.MemoryManager.AppMemoryUsageLimit / (1024 * 1024);
                appMem = usageMb + "MB/" + limitMb + "MB level=" + Windows.System.MemoryManager.AppMemoryUsageLevel;
            }
            catch (Exception)
            {
                appMem = "n/a";
            }

            string gcHeap;
            try
            {
                gcHeap = (GC.GetTotalMemory(false) / (1024 * 1024)) + "MB";
            }
            catch (Exception)
            {
                gcHeap = "n/a";
            }

            var threads = "n/a";
            var handles = "n/a";
            try
            {
                using (var process = Process.GetCurrentProcess())
                {
                    // Threads/HandleCount report the most recently
                    // refreshed values; Refresh first (Microsoft Learn).
                    process.Refresh();
                    try { threads = process.Threads.Count.ToString(); }
                    catch (Exception) { threads = "n/a"; }
                    try { handles = process.HandleCount.ToString(); }
                    catch (Exception) { handles = "n/a"; }
                }
            }
            catch (Exception)
            {
                threads = "n/a";
                handles = "n/a";
            }

            string pool;
            try
            {
                int maxWorker, maxIo, availWorker, availIo;
                ThreadPool.GetMaxThreads(out maxWorker, out maxIo);
                ThreadPool.GetAvailableThreads(out availWorker, out availIo);
                var busyWorker = Math.Max(0, maxWorker - availWorker);
                var busyIo = Math.Max(0, maxIo - availIo);
                pool = "poolBusy=" + busyWorker + "+" + busyIo +
                    " poolAvail=" + availWorker + "+" + availIo;
            }
            catch (Exception)
            {
                pool = "poolBusy=n/a poolAvail=n/a";
            }

            Write("Counters (" + context + "): appMem=" + appMem +
                " gcHeap=" + gcHeap +
                " threads=" + threads +
                " handles=" + handles +
                " " + pool);
        }

        /// <summary>
        /// Blocks until every line queued before this call has been appended to the file
        /// (or dropped by the size cap / a failed append), up to a bounded wait. For moments
        /// where the log must be on disk before it is read back, shared, or the app exits.
        /// </summary>
        public static void Flush()
        {
            long target;
            lock (Sync)
            {
                if (!_writerStarted)
                {
                    return;
                }
                target = _enqueued;
                if (_processed >= target)
                {
                    return;
                }
            }
            Wake.Set();
            var deadline = DateTime.UtcNow.AddMilliseconds(FlushWaitMs);
            lock (Sync)
            {
                while (_processed < target)
                {
                    var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (remaining <= 0 || !Monitor.Wait(Sync, remaining))
                    {
                        break;
                    }
                }
            }
        }

        private static void WriterLoop()
        {
            while (true)
            {
                try
                {
                    DrainOnce();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Log write failed: " + ex.Message);
                    // Don't spin if draining keeps failing with lines still queued.
                    Wake.Reset();
                    Wake.Wait(FlushIntervalMs);
                }
                Wake.Reset();
                bool more;
                lock (Sync)
                {
                    more = Pending.Count > 0;
                }
                if (!more)
                {
                    Wake.Wait(FlushIntervalMs);
                }
            }
        }

        private static void DrainOnce()
        {
            List<string> batch;
            long dropped;
            lock (Sync)
            {
                if (Pending.Count == 0)
                {
                    return;
                }
                batch = new List<string>(Math.Min(Pending.Count, MaxBatchLines));
                while (batch.Count < MaxBatchLines && Pending.Count > 0)
                {
                    batch.Add(Pending.Dequeue());
                }
                // Only report drops once the lines queued before them are out, so the
                // dropped-count line lands after them in the file.
                dropped = Pending.Count == 0 ? _dropped : 0;
                if (dropped > 0)
                {
                    _dropped = 0;
                }
            }

            try
            {
                // Same per-line cap check as the synchronous version: a line is written while
                // _written <= MaxChars, so the file can pass the cap by at most one line.
                var builder = new StringBuilder();
                var written = _written;
                foreach (var line in batch)
                {
                    written = AppendCapped(builder, line, written);
                }
                if (dropped > 0)
                {
                    var notice = DateTime.Now.ToString("HH:mm:ss.fff")
                        + " Log queue full, dropped " + dropped + " line(s)";
                    written = AppendCapped(builder, notice, written);
                }

                if (builder.Length > 0)
                {
                    File.AppendAllText(_path, builder.ToString());
                }
                _written = written;
                if (_written > MaxChars)
                {
                    _capReached = true;
                }
            }
            catch (Exception ex)
            {
                // The batch is lost, as a failed line was before; _written is not advanced,
                // so later batches still try to append.
                Debug.WriteLine("Log write failed: " + ex.Message);
            }
            finally
            {
                // Always advance, so Flush can never wait on a batch that already failed.
                lock (Sync)
                {
                    _processed += batch.Count;
                    Monitor.PulseAll(Sync);
                }
            }
        }

        private static long AppendCapped(StringBuilder builder, string line, long written)
        {
            if (written > MaxChars)
            {
                return written;
            }
            builder.Append(line);
            builder.Append(Environment.NewLine);
            return written + line.Length + 2;
        }

        /// <summary>The end of this run's log, or the previous run's, for showing in the app.</summary>
        public static string ReadRecent(bool previous, int maxChars)
        {
            try
            {
                if (!previous)
                {
                    Flush();
                }
                var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, previous ? PreviousFileName : FileName);
                if (!File.Exists(path))
                {
                    return string.Empty;
                }
                string text;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream))
                {
                    text = reader.ReadToEnd();
                }
                return text.Length > maxChars ? text.Substring(text.Length - maxChars) : text;
            }
            catch (Exception ex)
            {
                return "Couldn't read the log: " + ex.Message;
            }
        }

        /// <summary>Scheme, host and path shape only, so links with
        /// tokens don't end up in the log. Path segments may carry
        /// tokens (even a truncated prefix leaks their start), so
        /// only a whitelisted route segment and the file extension
        /// are kept; userinfo is dropped with the authority.</summary>
        public static string DescribeUrl(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
            {
                return "(invalid url)";
            }
            var segments = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var shape = "/...";
            if (segments.Length > 0)
            {
                var first = segments[0].ToLowerInvariant();
                if (first == "play" || first == "direct" || first == "stream" ||
                    first == "video" || first == "movie" || first == "download" ||
                    first == "api" || first == "hls" || first == "dash")
                {
                    shape = "/" + first + "/...";
                }
                var last = segments[segments.Length - 1].ToLowerInvariant();
                if (last == "manifest.json")
                {
                    shape += " manifest.json";
                }
                else
                {
                    var dot = last.LastIndexOf('.');
                    if (dot > 0 && dot < last.Length - 1 && last.Length - dot <= 6)
                    {
                        var ext = last.Substring(dot);
                        var safe = true;
                        foreach (var c in ext)
                        {
                            if (!char.IsLetterOrDigit(c) && c != '.') { safe = false; break; }
                        }
                        if (safe) shape += " ext=" + ext;
                    }
                }
            }
            var host = uri.IsDefaultPort ? uri.Host : uri.Host + ":" + uri.Port;
            return uri.Scheme + "://" + host + shape;
        }
    }
}
