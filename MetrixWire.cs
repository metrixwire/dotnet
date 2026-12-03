using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

namespace MetrixWire
{
    /// <summary>
    /// The SDK singleton and internal recording API. The public surface is
    /// intentionally tiny: the primary entry point is the startup hook, which
    /// auto-instruments with no code changes; <see cref="Init()"/> exists only as an
    /// optional programmatic bootstrap (also used by <c>AddMetrixWire</c>).
    ///
    /// <para>Everything else (<c>StartTrace</c>, <c>RecordDbQuery</c>, …) is
    /// internal — called by the DiagnosticSource listeners, never by the host
    /// application. All methods are defensive: instrumentation must never throw into
    /// the host app.</para>
    /// </summary>
    public static class MetrixWire
    {
        private static readonly object InitLock = new object();
        private static volatile bool _initialized;
        private static Config _config;
        private static Transport _transport;
        private static Instrumentation _instrumentation;

        // ── bootstrap ────────────────────────────────────────────────────────────

        /// <summary>
        /// Programmatic bootstrap (optional). The startup hook normally calls this
        /// for you before <c>Main</c>. Idempotent — a second call is a no-op.
        /// </summary>
        public static void Init()
        {
            Init(Config.FromEnvironment());
        }

        internal static void Init(Config config)
        {
            if (_initialized)
            {
                return;
            }
            lock (InitLock)
            {
                if (_initialized)
                {
                    return;
                }
                _config = config;
                _transport = new Transport(config);
                _instrumentation = new Instrumentation();
                _initialized = true;

                if (config.Enabled)
                {
                    _transport.Start();
                    _instrumentation.Start();
                }
                else if (string.IsNullOrEmpty(config.ApiKey))
                {
                    SafeWarn("MetrixWire: no API key (METRIXWIRE_KEY) set — SDK disabled.");
                }
            }
        }

        internal static bool CaptureVisitor => _config != null && _config.CaptureVisitor;

        internal static bool IsEnabled => _initialized && _config != null && _config.Enabled;

        // ── trace lifecycle (internal, called by the ASP.NET Core listener) ────────

        /// <summary>Open a trace and bind it to the given request Activity. Returns null when disabled.</summary>
        internal static Trace StartTrace(Activity activity, string route, string method)
        {
            try
            {
                if (!IsEnabled)
                {
                    return null;
                }
                long now = NowUnixMs();
                var trace = new Trace(route, method, Iso(now), Stopwatch.GetTimestamp());
                trace.PutMeta("__startMemoryMb", CurrentMemoryMb());
                TraceContext.Bind(activity, trace);
                return trace;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Close the trace bound to <paramref name="activity"/>, compute duration/memory, set status, enqueue.</summary>
        internal static void EndTrace(Activity activity, int statusCode)
        {
            try
            {
                Trace trace = TraceContext.ForActivity(activity);
                if (trace == null)
                {
                    return;
                }
                TraceContext.Unbind(activity);

                trace.DurationMs = ElapsedMs(trace.StartTimestamp);

                // Compute the request's used-memory delta, then drop the marker.
                double startMb = TakeStartMemory(trace);
                double endMb = CurrentMemoryMb();
                double deltaMb = endMb - startMb;
                if (deltaMb < 0)
                {
                    deltaMb = endMb; // a GC ran mid-request; report current footprint
                }
                trace.PutMeta("memoryMb", (long)Math.Round(deltaMb));
                if (statusCode > 0)
                {
                    trace.PutMeta("statusCode", statusCode);
                }

                // AttachException may already have marked it as error — keep that.
                if (statusCode >= 500)
                {
                    trace.MarkError();
                }

                _transport?.Enqueue(trace);
            }
            catch
            {
                // swallow
            }
        }

        // ── span recording (internal, called by the DB / HTTP listeners) ───────────

        /// <summary>Record a db_query span with an optional rowCount (-1 = unknown).</summary>
        internal static void RecordDbQuery(string sql, long durationMs, int rowCount, string source)
        {
            try
            {
                Trace trace = TraceContext.CurrentTrace;
                if (trace == null || string.IsNullOrEmpty(sql))
                {
                    return;
                }
                Dictionary<string, object> meta = null;
                if (rowCount >= 0)
                {
                    meta = new Dictionary<string, object> { ["rowCount"] = rowCount };
                }
                trace.AddSpan(MakeSpan("db_query", sql, durationMs, source, meta));
            }
            catch
            {
                // swallow
            }
        }

        /// <summary>Record an http_call span with an optional HTTP status code (0 = unknown).</summary>
        internal static void RecordHttpCall(string description, long durationMs, int statusCode, string source)
        {
            try
            {
                Trace trace = TraceContext.CurrentTrace;
                if (trace == null || string.IsNullOrEmpty(description))
                {
                    return;
                }
                Dictionary<string, object> meta = null;
                if (statusCode > 0)
                {
                    meta = new Dictionary<string, object> { ["statusCode"] = statusCode };
                }
                trace.AddSpan(MakeSpan("http_call", description, durationMs, source, meta));
            }
            catch
            {
                // swallow
            }
        }

        /// <summary>Record a DB transaction as a custom span for the long_transaction detector.</summary>
        internal static void RecordTransaction(long durationMs, string source)
        {
            try
            {
                Trace trace = TraceContext.CurrentTrace;
                if (trace == null)
                {
                    return;
                }
                var meta = new Dictionary<string, object> { ["kind"] = "transaction" };
                trace.AddSpan(MakeSpan("custom", "DB transaction", durationMs, source, meta));
            }
            catch
            {
                // swallow
            }
        }

        /// <summary>Attach an exception to the trace for the given Activity (or the current one) and flag it as an error.</summary>
        /// <param name="handled">true when middleware caught it and answered 5xx itself</param>
        internal static void AttachException(Activity activity, Exception e, bool handled = false)
        {
            try
            {
                Trace trace = activity != null ? TraceContext.ForActivity(activity) : TraceContext.CurrentTrace;
                if (trace == null)
                {
                    trace = TraceContext.CurrentTrace;
                }
                if (trace == null || e == null)
                {
                    return;
                }
                var ex = new Dictionary<string, object>
                {
                    ["type"] = e.GetType().Name,
                    ["message"] = string.IsNullOrEmpty(e.Message) ? e.GetType().FullName : e.Message,
                    ["stack"] = FirstStackLines(e, 8),
                };
                if (handled)
                {
                    ex["handled"] = true;
                }
                trace.PutMeta("exception", ex);
                trace.MarkError();
            }
            catch
            {
                // swallow
            }
        }

        // ── public escape hatch ────────────────────────────────────────────────────

        /// <summary>
        /// Escape hatch: attach an exception to the active trace. Useful in a
        /// framework error handler that catches the throwable before the listener
        /// can see it. This is NOT a manual span API — requests, queries and
        /// outbound calls are still captured automatically. Never throws.
        /// </summary>
        public static void CaptureException(Exception e)
        {
            AttachException(null, e);
        }

        // ── helpers ────────────────────────────────────────────────────────────────

        private static Span MakeSpan(string type, string description, long durationMs, string source,
            IDictionary<string, object> meta)
        {
            long start = NowUnixMs() - Math.Max(0, durationMs);
            return new Span(type, description, Iso(start), durationMs, source, meta);
        }

        private static double TakeStartMemory(Trace trace)
        {
            // The start marker was stashed on the trace meta; read + remove it.
            // (Stored as a boxed double under a private key.)
            object v = trace.RemoveMeta("__startMemoryMb");
            if (v is double d)
            {
                return d;
            }
            return CurrentMemoryMb();
        }

        internal static double CurrentMemoryMb()
        {
            try
            {
                // Managed heap is the most portable, allocation-driven signal.
                long bytes = GC.GetTotalMemory(false);
                return bytes / (1024.0 * 1024.0);
            }
            catch
            {
                return 0;
            }
        }

        private static long NowUnixMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private static long ElapsedMs(long startTimestamp)
        {
            long ticks = Stopwatch.GetTimestamp() - startTimestamp;
            double ms = ticks * 1000.0 / Stopwatch.Frequency;
            return (long)Math.Round(ms < 0 ? 0 : ms);
        }

        /// <summary>Format an epoch-ms instant as ISO8601 UTC with millis, e.g. 2026-07-15T10:00:00.000Z.</summary>
        internal static string Iso(long epochMs)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(epochMs)
                .UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        }

        private static string FirstStackLines(Exception e, int max)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(e.GetType().FullName);
            if (!string.IsNullOrEmpty(e.Message))
            {
                sb.Append(": ").Append(e.Message);
            }
            string stack = e.StackTrace;
            if (!string.IsNullOrEmpty(stack))
            {
                string[] frames = stack.Split('\n');
                int limit = Math.Min(max - 1, frames.Length);
                for (int i = 0; i < limit; i++)
                {
                    sb.Append('\n').Append(frames[i].TrimEnd('\r'));
                }
            }
            return sb.ToString();
        }

        private static void SafeWarn(string message)
        {
            try
            {
                Console.Error.WriteLine(message);
            }
            catch
            {
                // ignore
            }
        }
    }
}
