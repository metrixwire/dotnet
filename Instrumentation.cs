using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;

namespace MetrixWire
{
    /// <summary>
    /// The central diagnostic bus subscription — the .NET analog of Java's Byte
    /// Buddy advice. One <see cref="DiagnosticListener.AllListeners"/> subscription
    /// covers every framework: we attach a per-source observer to the well-known
    /// listeners and translate their events into traces/spans. No application code
    /// changes, no per-route setup.
    ///
    /// <list type="bullet">
    ///   <item><c>Microsoft.AspNetCore</c> → open/close a trace per HTTP request.</item>
    ///   <item><c>Microsoft.EntityFrameworkCore</c> → db_query spans (with rowCount).</item>
    ///   <item><c>SqlClientDiagnosticListener</c> (raw ADO.NET + Dapper) → db_query spans.</item>
    ///   <item><c>System.Net.Http</c> → http_call spans (with statusCode).</item>
    /// </list>
    ///
    /// Reflection is used to read event payload properties so the SDK carries no
    /// compile-time dependency on ASP.NET Core / EF Core / SqlClient assemblies.
    /// </summary>
    internal sealed class Instrumentation : IObserver<DiagnosticListener>, IDisposable
    {
        private readonly List<IDisposable> _subscriptions = new List<IDisposable>();
        private IDisposable _allListeners;

        // Correlate the DB / HTTP "before" and "after" events by the operation id.
        private readonly ConcurrentDictionary<object, long> _dbStart = new ConcurrentDictionary<object, long>();
        private readonly ConcurrentDictionary<object, long> _httpStart = new ConcurrentDictionary<object, long>();

        internal void Start()
        {
            try
            {
                _allListeners = DiagnosticListener.AllListeners.Subscribe(this);
            }
            catch
            {
                // If diagnostics are unavailable we simply capture nothing — never throw.
            }
        }

        // ── AllListeners: attach a per-source observer to the ones we care about ──

        public void OnNext(DiagnosticListener listener)
        {
            try
            {
                switch (listener.Name)
                {
                    case "Microsoft.AspNetCore":
                        Subscribe(listener, OnAspNetCoreEvent);
                        break;
                    case "Microsoft.EntityFrameworkCore":
                        Subscribe(listener, OnEfCoreEvent);
                        break;
                    case "SqlClientDiagnosticListener":
                        Subscribe(listener, OnSqlClientEvent);
                        break;
                    case "Npgsql":
                        Subscribe(listener, OnNpgsqlEvent);
                        break;
                    case "HttpHandlerDiagnosticListener":
                    case "System.Net.Http.Desktop": // .NET Framework HttpWebRequest listener name
                    case "System.Net.Http":
                        Subscribe(listener, OnHttpClientEvent);
                        break;
                }
            }
            catch
            {
                // swallow
            }
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }

        private void Subscribe(DiagnosticListener listener, Action<KeyValuePair<string, object>> handler)
        {
            IDisposable sub = listener.Subscribe(new EventObserver(handler));
            _subscriptions.Add(sub);
        }

        // ── ASP.NET Core: one trace per request ───────────────────────────────────

        private void OnAspNetCoreEvent(KeyValuePair<string, object> evt)
        {
            try
            {
                switch (evt.Key)
                {
                    case "Microsoft.AspNetCore.Hosting.HttpRequestIn.Start":
                    {
                        HttpContextInfo info = ReadHttpContext(evt.Value);
                        if (info != null)
                        {
                            // ASP.NET Core starts an HttpRequestIn Activity around the
                            // pipeline once this DiagnosticListener is subscribed, so
                            // Activity.Current is normally the request root that DB/HTTP
                            // child activities descend from. Guard for the rare null case
                            // so correlation still works.
                            Activity a = Activity.Current;
                            if (a == null)
                            {
                                a = new Activity("MetrixWire.HttpRequestIn").Start();
                            }
                            Trace opened = MetrixWire.StartTrace(a, info.Route, info.Method);
                            if (opened != null && MetrixWire.CaptureVisitor)
                            {
                                IDictionary<string, object> visitor = Visitor.FromHttpContext(info.HttpContext);
                                if (visitor != null)
                                {
                                    opened.PutMeta("visitor", visitor);
                                }
                            }
                        }
                        break;
                    }
                    case "Microsoft.AspNetCore.Hosting.HttpRequestIn.Stop":
                    {
                        HttpContextInfo info = ReadHttpContext(evt.Value);
                        // Prefer the route resolved at Stop (endpoint metadata is set by then).
                        Activity a = Activity.Current;
                        if (info != null)
                        {
                            Trace trace = TraceContext.ForActivity(a);
                            if (trace != null && info.Route != null)
                            {
                                trace.Route = info.Route;
                            }
                        }
                        int status = info?.StatusCode ?? 0;
                        MetrixWire.EndTrace(a, status);
                        break;
                    }
                    // UseExceptionHandler (HandledException) and the developer
                    // exception page (Diagnostics.UnhandledException) catch it and
                    // answer 5xx themselves; Hosting.UnhandledException escaped.
                    case "Microsoft.AspNetCore.Diagnostics.HandledException":
                    case "Microsoft.AspNetCore.Diagnostics.UnhandledException":
                    case "Microsoft.AspNetCore.Hosting.UnhandledException":
                    {
                        Exception ex = ReadProperty<Exception>(evt.Value, "exception");
                        if (ex != null)
                        {
                            MetrixWire.AttachException(Activity.Current, ex, evt.Key.StartsWith("Microsoft.AspNetCore.Diagnostics.", StringComparison.Ordinal));
                        }
                        break;
                    }
                }
            }
            catch
            {
                // swallow
            }
        }

        // ── EF Core: db_query spans ───────────────────────────────────────────────

        private void OnEfCoreEvent(KeyValuePair<string, object> evt)
        {
            try
            {
                switch (evt.Key)
                {
                    case "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting":
                    {
                        object id = ReadCommandCorrelationId(evt.Value);
                        if (id != null)
                        {
                            _dbStart[id] = Stopwatch.GetTimestamp();
                        }
                        break;
                    }
                    case "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted":
                    {
                        object id = ReadCommandCorrelationId(evt.Value);
                        long dur = TakeDuration(_dbStart, id, evt.Value);
                        string sql = ReadCommandText(evt.Value);
                        int rowCount = ReadRowCount(evt.Value);
                        MetrixWire.RecordDbQuery(sql, dur, rowCount, SourceLocation.Best());
                        break;
                    }
                    case "Microsoft.EntityFrameworkCore.Database.Command.CommandError":
                    {
                        object id = ReadCommandCorrelationId(evt.Value);
                        long dur = TakeDuration(_dbStart, id, evt.Value);
                        string sql = ReadCommandText(evt.Value);
                        MetrixWire.RecordDbQuery(sql, dur, -1, SourceLocation.Best());
                        break;
                    }
                }
            }
            catch
            {
                // swallow
            }
        }

        // ── SqlClient (raw ADO.NET + Dapper): db_query spans ──────────────────────

        private void OnSqlClientEvent(KeyValuePair<string, object> evt)
        {
            try
            {
                if (evt.Key.EndsWith("WriteCommandBefore", StringComparison.Ordinal))
                {
                    object id = ReadProperty<object>(evt.Value, "OperationId");
                    if (id != null)
                    {
                        _dbStart[id] = Stopwatch.GetTimestamp();
                    }
                }
                else if (evt.Key.EndsWith("WriteCommandAfter", StringComparison.Ordinal)
                         || evt.Key.EndsWith("WriteCommandError", StringComparison.Ordinal))
                {
                    object id = ReadProperty<object>(evt.Value, "OperationId");
                    long dur = TakeDuration(_dbStart, id, evt.Value);
                    string sql = ReadSqlCommandText(evt.Value);
                    MetrixWire.RecordDbQuery(sql, dur, -1, SourceLocation.Best());
                }
            }
            catch
            {
                // swallow
            }
        }

        // ── Npgsql (raw ADO.NET on PostgreSQL): db_query spans ────────────────────

        private void OnNpgsqlEvent(KeyValuePair<string, object> evt)
        {
            try
            {
                // Npgsql's DiagnosticListener emits Npgsql.Command.* events whose
                // payload is the NpgsqlCommand (exposing CommandText).
                if (evt.Key.EndsWith("CommandStart", StringComparison.Ordinal))
                {
                    object id = CommandKey(evt.Value);
                    if (id != null)
                    {
                        _dbStart[id] = Stopwatch.GetTimestamp();
                    }
                }
                else if (evt.Key.EndsWith("CommandStop", StringComparison.Ordinal)
                         || evt.Key.EndsWith("CommandError", StringComparison.Ordinal))
                {
                    object id = CommandKey(evt.Value);
                    long dur = TakeDuration(_dbStart, id, evt.Value);
                    // The payload exposes the command directly or via a Command property.
                    string sql = ReadCommandText(evt.Value)
                                 ?? evt.Value?.GetType().GetProperty("CommandText")?.GetValue(evt.Value) as string;
                    MetrixWire.RecordDbQuery(sql, dur, -1, SourceLocation.Best());
                }
            }
            catch
            {
                // swallow
            }
        }

        /// <summary>A stable per-command correlation key for Npgsql (the command object itself).</summary>
        private object CommandKey(object payload)
        {
            object cmd = ReadProperty<object>(payload, "Command");
            return cmd ?? payload;
        }

        // ── Outbound HttpClient: http_call spans ──────────────────────────────────

        private void OnHttpClientEvent(KeyValuePair<string, object> evt)
        {
            try
            {
                if (evt.Key == "System.Net.Http.HttpRequestOut.Start")
                {
                    object req = ReadProperty<object>(evt.Value, "Request");
                    Activity a = Activity.Current;
                    if (a != null && req != null)
                    {
                        _httpStart[a] = Stopwatch.GetTimestamp();
                    }
                }
                else if (evt.Key == "System.Net.Http.HttpRequestOut.Stop")
                {
                    Activity a = Activity.Current;
                    long dur = a != null ? TakeDuration(_httpStart, a, evt.Value) : 0;
                    object req = ReadProperty<object>(evt.Value, "Request");
                    object resp = ReadProperty<object>(evt.Value, "Response");
                    string method = ReadNestedString(req, "Method", "Method"); // Request.Method.Method
                    string url = ReadRequestUri(req);
                    int status = ReadHttpStatus(resp);
                    string description = ((method ?? "GET") + " " + (url ?? "")).Trim();
                    MetrixWire.RecordHttpCall(description, dur, status, SourceLocation.Best());
                }
            }
            catch
            {
                // swallow
            }
        }

        // ── duration helper ───────────────────────────────────────────────────────

        private long TakeDuration(ConcurrentDictionary<object, long> starts, object id, object payload)
        {
            // Prefer an explicit Duration on the payload when present (EF Core exposes one).
            try
            {
                if (payload != null)
                {
                    PropertyInfo p = payload.GetType().GetProperty("Duration");
                    if (p != null && p.PropertyType == typeof(TimeSpan))
                    {
                        var ts = (TimeSpan)p.GetValue(payload);
                        if (ts > TimeSpan.Zero)
                        {
                            if (id != null)
                            {
                                starts.TryRemove(id, out _);
                            }
                            return (long)Math.Round(ts.TotalMilliseconds);
                        }
                    }
                }
            }
            catch
            {
                // fall through to the timestamp diff
            }

            if (id != null && starts.TryRemove(id, out long start))
            {
                long ticks = Stopwatch.GetTimestamp() - start;
                double ms = ticks * 1000.0 / Stopwatch.Frequency;
                return (long)Math.Round(ms < 0 ? 0 : ms);
            }
            return 0;
        }

        // ── reflection payload readers ────────────────────────────────────────────

        private sealed class HttpContextInfo
        {
            internal string Method;
            internal string Route;
            internal int StatusCode;
            internal object HttpContext;
        }

        /// <summary>
        /// Read method/route/status from an ASP.NET Core HttpContext payload. The
        /// event value is either the HttpContext directly (activity events) or an
        /// anonymous object with an <c>HttpContext</c> property.
        /// </summary>
        private HttpContextInfo ReadHttpContext(object value)
        {
            try
            {
                object httpContext = value;
                PropertyInfo hcProp = value?.GetType().GetProperty("HttpContext");
                if (hcProp != null)
                {
                    httpContext = hcProp.GetValue(value);
                }
                if (httpContext == null)
                {
                    return null;
                }

                object request = httpContext.GetType().GetProperty("Request")?.GetValue(httpContext);
                string method = request != null ? request.GetType().GetProperty("Method")?.GetValue(request) as string : null;

                // Best route: endpoint route pattern; fall back to the raw path.
                string route = ReadEndpointRoute(httpContext);
                if (route == null && request != null)
                {
                    object path = request.GetType().GetProperty("Path")?.GetValue(request);
                    route = path?.ToString();
                }

                int status = 0;
                object response = httpContext.GetType().GetProperty("Response")?.GetValue(httpContext);
                if (response != null)
                {
                    object sc = response.GetType().GetProperty("StatusCode")?.GetValue(response);
                    if (sc is int scInt)
                    {
                        status = scInt;
                    }
                }

                return new HttpContextInfo { Method = method, Route = route, StatusCode = status, HttpContext = httpContext };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Route pattern from the matched endpoint metadata (e.g. "/users/{id}"), or null.</summary>
        private string ReadEndpointRoute(object httpContext)
        {
            try
            {
                // httpContext.GetEndpoint() is an extension; the feature is on Features.
                MethodInfo getEndpoint = httpContext.GetType().GetMethod("GetEndpoint");
                object endpoint = null;
                if (getEndpoint != null)
                {
                    endpoint = getEndpoint.Invoke(httpContext, null);
                }
                if (endpoint == null)
                {
                    // Try the IEndpointFeature on the feature collection.
                    return null;
                }
                // RouteEndpoint has a RoutePattern with RawText; other endpoints have DisplayName.
                PropertyInfo rp = endpoint.GetType().GetProperty("RoutePattern");
                if (rp != null)
                {
                    object pattern = rp.GetValue(endpoint);
                    object rawText = pattern?.GetType().GetProperty("RawText")?.GetValue(pattern);
                    string s = rawText as string;
                    if (!string.IsNullOrEmpty(s))
                    {
                        return s.StartsWith("/", StringComparison.Ordinal) ? s : "/" + s;
                    }
                }
                return endpoint.GetType().GetProperty("DisplayName")?.GetValue(endpoint) as string;
            }
            catch
            {
                return null;
            }
        }

        private object ReadCommandCorrelationId(object payload)
        {
            // EF Core's CommandExecuted/Executing payloads expose CommandId + ConnectionId.
            object id = ReadProperty<object>(payload, "CommandId");
            return id;
        }

        private string ReadCommandText(object payload)
        {
            object command = ReadProperty<object>(payload, "Command");
            if (command != null)
            {
                string text = command.GetType().GetProperty("CommandText")?.GetValue(command) as string;
                if (!string.IsNullOrEmpty(text))
                {
                    return text;
                }
            }
            return ReadProperty<string>(payload, "CommandText");
        }

        private string ReadSqlCommandText(object payload)
        {
            // SqlClient payload has a "Command" (SqlCommand) property.
            object command = ReadProperty<object>(payload, "Command");
            if (command != null)
            {
                return command.GetType().GetProperty("CommandText")?.GetValue(command) as string;
            }
            return null;
        }

        private int ReadRowCount(object payload)
        {
            // EF Core CommandExecuted result may be a DataReader (no count) — best effort.
            try
            {
                object result = ReadProperty<object>(payload, "Result");
                if (result is int i)
                {
                    return i;
                }
                object rows = payload?.GetType().GetProperty("RecordsAffected")?.GetValue(payload);
                if (rows is int r && r >= 0)
                {
                    return r;
                }
            }
            catch
            {
                // ignore
            }
            return -1;
        }

        private string ReadRequestUri(object request)
        {
            try
            {
                object uri = request?.GetType().GetProperty("RequestUri")?.GetValue(request);
                return uri?.ToString();
            }
            catch
            {
                return null;
            }
        }

        private string ReadNestedString(object obj, string outerProp, string innerProp)
        {
            try
            {
                object outer = obj?.GetType().GetProperty(outerProp)?.GetValue(obj);
                if (outer == null)
                {
                    return null;
                }
                object inner = outer.GetType().GetProperty(innerProp)?.GetValue(outer);
                return inner?.ToString() ?? outer.ToString();
            }
            catch
            {
                return null;
            }
        }

        private int ReadHttpStatus(object response)
        {
            try
            {
                if (response == null)
                {
                    return 0;
                }
                object sc = response.GetType().GetProperty("StatusCode")?.GetValue(response);
                if (sc == null)
                {
                    return 0;
                }
                // HttpStatusCode enum → int.
                return (int)Convert.ChangeType(sc, typeof(int));
            }
            catch
            {
                return 0;
            }
        }

        private static T ReadProperty<T>(object obj, string name) where T : class
        {
            try
            {
                return obj?.GetType().GetProperty(name)?.GetValue(obj) as T;
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            try
            {
                _allListeners?.Dispose();
                foreach (IDisposable s in _subscriptions)
                {
                    s.Dispose();
                }
                _subscriptions.Clear();
            }
            catch
            {
                // ignore
            }
        }

        /// <summary>A minimal per-source observer that forwards events to a handler.</summary>
        private sealed class EventObserver : IObserver<KeyValuePair<string, object>>
        {
            private readonly Action<KeyValuePair<string, object>> _handler;

            internal EventObserver(Action<KeyValuePair<string, object>> handler)
            {
                _handler = handler;
            }

            public void OnNext(KeyValuePair<string, object> value) => _handler(value);
            public void OnError(Exception error) { }
            public void OnCompleted() { }
        }
    }
}
