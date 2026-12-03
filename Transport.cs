using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace MetrixWire
{
    /// <summary>
    /// Batches finished traces and flushes them to the ingest endpoint on a
    /// background task. Every network path is wrapped so a dead/slow MetrixWire API
    /// can never crash or block the host app: a short timeout, all errors swallowed,
    /// sends happen off the request path. A best-effort final flush runs on process
    /// exit.
    /// </summary>
    internal sealed class Transport
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        private readonly Config _config;
        private readonly Channel<Trace> _queue;
        private readonly HttpClient _http;
        private int _running; // 0/1 flag
        private Task _worker;

        internal Transport(Config config)
        {
            _config = config;
            // Bounded so a runaway producer can never exhaust memory; drop-oldest
            // keeps monitoring from ever back-pressuring the app.
            _queue = Channel.CreateBounded<Trace>(new BoundedChannelOptions(2048)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
            _http = new HttpClient
            {
                Timeout = TimeSpan.FromMilliseconds(_config.TimeoutMilliseconds),
            };
        }

        internal void Start()
        {
            if (!_config.Enabled)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                return; // already started
            }

            _worker = Task.Run(LoopAsync);

            // Last-chance flush on process exit.
            try
            {
                AppDomain.CurrentDomain.ProcessExit += (_, __) => TryFinalFlush();
            }
            catch
            {
                // Some hosts forbid subscribing — ignore.
            }
        }

        internal void Enqueue(Trace trace)
        {
            if (!_config.Enabled || trace == null)
            {
                return;
            }
            try
            {
                // Non-blocking: on a full queue DropOldest silently makes room.
                _queue.Writer.TryWrite(trace);
            }
            catch
            {
                // swallow — monitoring must never throw into the app
            }
        }

        private async Task LoopAsync()
        {
            var reader = _queue.Reader;
            while (Volatile.Read(ref _running) == 1)
            {
                try
                {
                    // Wait up to the flush interval for the first item, then greedily
                    // drain whatever else is queued (up to MaxBatch) and send.
                    using (var cts = new CancellationTokenSource(_config.FlushIntervalMilliseconds))
                    {
                        Trace first;
                        try
                        {
                            first = await reader.ReadAsync(cts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            continue; // interval elapsed with nothing queued
                        }

                        var batch = new List<Trace>(_config.MaxBatchSize) { first };
                        while (batch.Count < _config.MaxBatchSize && reader.TryRead(out Trace next))
                        {
                            batch.Add(next);
                        }
                        await SendAsync(batch).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Monitoring must never break the app.
                }
            }
        }

        private async Task SendAsync(List<Trace> traces)
        {
            if (traces == null || traces.Count == 0 || _config.ApiKey.Length == 0)
            {
                return;
            }
            try
            {
                var traceMaps = new List<object>(traces.Count);
                foreach (Trace t in traces)
                {
                    traceMaps.Add(t.ToMap());
                }
                var body = new Dictionary<string, object> { ["traces"] = traceMaps };
                if (!string.IsNullOrEmpty(_config.EnvironmentName))
                {
                    body["environment"] = _config.EnvironmentName;
                }
                byte[] payload = Utf8.GetBytes(Json.Write(body));

                using (var req = new HttpRequestMessage(HttpMethod.Post, _config.Endpoint))
                {
                    req.Headers.TryAddWithoutValidation("x-api-key", _config.ApiKey);
                    req.Content = new ByteArrayContent(payload);
                    req.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
                    using (var resp = await _http.SendAsync(req).ConfigureAwait(false))
                    {
                        // Drain/dispose is enough; we never inspect the status.
                    }
                }
            }
            catch
            {
                // Silently ignore — never propagate transport failures.
            }
        }

        /// <summary>Synchronous best-effort drain used from the ProcessExit hook.</summary>
        private void TryFinalFlush()
        {
            try
            {
                Volatile.Write(ref _running, 0);
                var batch = new List<Trace>();
                while (batch.Count < _config.MaxBatchSize && _queue.Reader.TryRead(out Trace t))
                {
                    batch.Add(t);
                }
                if (batch.Count > 0)
                {
                    // Block briefly on exit only; bounded by the HttpClient timeout.
                    SendAsync(batch).GetAwaiter().GetResult();
                }
            }
            catch
            {
                // swallow
            }
        }
    }
}
