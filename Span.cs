using System.Collections.Generic;

namespace MetrixWire
{
    /// <summary>
    /// A single unit of work within a trace: <c>db_query | http_call | custom</c>.
    /// The <see cref="Description"/> carries the SQL text, or "GET https://host/path", etc.
    /// </summary>
    internal sealed class Span
    {
        internal string Type { get; }
        internal string Description { get; }
        internal string StartedAt { get; }   // ISO8601
        internal long DurationMs { get; }
        internal string SourceLocation { get; } // may be null
        internal IDictionary<string, object> Meta { get; } // may be null

        internal Span(string type, string description, string startedAt, long durationMs,
            string sourceLocation, IDictionary<string, object> meta)
        {
            Type = type;
            Description = description;
            StartedAt = startedAt;
            DurationMs = durationMs < 0 ? 0 : durationMs;
            SourceLocation = sourceLocation;
            Meta = meta;
        }

        internal IDictionary<string, object> ToMap()
        {
            var m = new Dictionary<string, object>
            {
                ["type"] = Type,
                ["description"] = Description,
                ["startedAt"] = StartedAt,
                ["durationMs"] = DurationMs,
            };
            if (SourceLocation != null)
            {
                m["sourceLocation"] = SourceLocation;
            }
            if (Meta != null && Meta.Count > 0)
            {
                m["meta"] = Meta;
            }
            return m;
        }
    }
}
