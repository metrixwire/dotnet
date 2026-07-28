using System.Collections.Generic;
using System.Diagnostics;

namespace MetrixWire
{
    /// <summary>
    /// One request / unit of work. Holds its spans and trace-level meta (memoryMb,
    /// exception). Spans are appended from the request as it runs; because ASP.NET
    /// Core may touch a trace from continuation threads, the span list is guarded
    /// by a lock.
    /// </summary>
    internal sealed class Trace
    {
        internal string Route { get; set; }
        internal string Method { get; }
        internal string StartedAt { get; } // ISO8601
        internal long StartTimestamp { get; } // Stopwatch.GetTimestamp()
        internal long DurationMs { get; set; }
        internal string Status { get; private set; } = "success";

        private readonly List<Span> _spans = new List<Span>();
        private readonly Dictionary<string, object> _meta = new Dictionary<string, object>();
        private readonly object _lock = new object();

        internal Trace(string route, string method, string startedAt, long startTimestamp)
        {
            Route = route;
            Method = method;
            StartedAt = startedAt;
            StartTimestamp = startTimestamp;
        }

        internal void AddSpan(Span span)
        {
            if (span == null)
            {
                return;
            }
            lock (_lock)
            {
                _spans.Add(span);
            }
        }

        internal void PutMeta(string key, object value)
        {
            if (key != null && value != null)
            {
                lock (_lock)
                {
                    _meta[key] = value;
                }
            }
        }

        internal void MarkError()
        {
            Status = "error";
        }

        /// <summary>Read and remove a meta value (used for internal markers not sent on the wire).</summary>
        internal object RemoveMeta(string key)
        {
            if (key == null)
            {
                return null;
            }
            lock (_lock)
            {
                if (_meta.TryGetValue(key, out object value))
                {
                    _meta.Remove(key);
                    return value;
                }
            }
            return null;
        }

        internal IDictionary<string, object> ToMap()
        {
            var m = new Dictionary<string, object>
            {
                ["route"] = Route,
            };
            if (Method != null)
            {
                m["method"] = Method;
            }
            m["startedAt"] = StartedAt;
            m["durationMs"] = DurationMs;
            m["status"] = Status;

            var spanMaps = new List<object>();
            lock (_lock)
            {
                foreach (Span s in _spans)
                {
                    spanMaps.Add(s.ToMap());
                }
                m["spans"] = spanMaps;
                if (_meta.Count > 0)
                {
                    m["meta"] = new Dictionary<string, object>(_meta);
                }
            }
            return m;
        }
    }
}
