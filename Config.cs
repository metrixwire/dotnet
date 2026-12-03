using System;

namespace MetrixWire
{
    /// <summary>
    /// Immutable SDK configuration. Read from environment variables
    /// (METRIXWIRE_KEY / METRIXWIRE_ENDPOINT / METRIXWIRE_ENABLED / METRIXWIRE_ENVIRONMENT /
    /// METRIXWIRE_VISITOR), with optional
    /// overrides supplied programmatically (e.g. from appsettings.json via
    /// <c>AddMetrixWire</c>). Zero-config: the only thing a user must supply is the
    /// API key.
    /// </summary>
    internal sealed class Config
    {
        internal const string DefaultEndpoint = "https://metrixwire.com/ingest";
        internal const int FlushIntervalMs = 5000;
        internal const int TimeoutMs = 3000;
        internal const int MaxBatch = 20;

        internal string ApiKey { get; }
        internal string Endpoint { get; }
        internal bool Enabled { get; }
        internal int TimeoutMilliseconds { get; }
        internal int FlushIntervalMilliseconds { get; }
        internal int MaxBatchSize { get; }

        /// <summary>Free-form label for where this app runs (production, staging, …).</summary>
        internal string EnvironmentName { get; }

        /// <summary>Forward request context (client IP, user agent, …). METRIXWIRE_VISITOR=off disables it.</summary>
        internal bool CaptureVisitor { get; }

        internal Config(string apiKey, string endpoint, bool enabled,
            int timeoutMs = TimeoutMs, int flushIntervalMs = FlushIntervalMs, int maxBatch = MaxBatch,
            string environment = null, bool captureVisitor = true)
        {
            ApiKey = apiKey ?? "";
            Endpoint = NormalizeEndpoint(endpoint);
            // A missing key means we run in disabled mode rather than throwing.
            Enabled = enabled && ApiKey.Length > 0;
            TimeoutMilliseconds = timeoutMs;
            FlushIntervalMilliseconds = flushIntervalMs;
            MaxBatchSize = maxBatch;
            string env = (environment ?? "").Trim();
            EnvironmentName = env.Length > 64 ? env.Substring(0, 64) : env;
            CaptureVisitor = captureVisitor;
        }

        /// <summary>Build the config from environment variables.</summary>
        internal static Config FromEnvironment()
        {
            return FromEnvironment(null, null, null);
        }

        /// <summary>
        /// Build the config, letting explicit values (e.g. from config binding)
        /// take precedence over environment variables. A null/blank override falls
        /// back to the env var, then to the default.
        /// </summary>
        internal static Config FromEnvironment(string apiKeyOverride, string endpointOverride, bool? enabledOverride)
        {
            string apiKey = Coalesce(apiKeyOverride, Env("METRIXWIRE_KEY"), "");
            string endpoint = Coalesce(endpointOverride, Env("METRIXWIRE_ENDPOINT"), DefaultEndpoint);
            bool enabled = enabledOverride ?? ParseBool(Env("METRIXWIRE_ENABLED"), true);
            string environment = Coalesce(Env("METRIXWIRE_ENVIRONMENT"), "");
            bool visitor = ParseBool(Env("METRIXWIRE_VISITOR"), true);
            return new Config(apiKey, endpoint, enabled, environment: environment, captureVisitor: visitor);
        }

        /// <summary>Accept either a base URL or a full /ingest URL.</summary>
        internal static string NormalizeEndpoint(string raw)
        {
            string url = string.IsNullOrWhiteSpace(raw) ? DefaultEndpoint : raw.Trim();
            while (url.EndsWith("/", StringComparison.Ordinal))
            {
                url = url.Substring(0, url.Length - 1);
            }
            if (!url.EndsWith("/ingest", StringComparison.Ordinal))
            {
                url = url + "/ingest";
            }
            return url;
        }

        private static string Env(string name)
        {
            try
            {
                return Environment.GetEnvironmentVariable(name);
            }
            catch
            {
                // Some hosts restrict env access — behave as if unset.
                return null;
            }
        }

        private static string Coalesce(params string[] values)
        {
            foreach (string v in values)
            {
                if (!string.IsNullOrWhiteSpace(v))
                {
                    return v.Trim();
                }
            }
            return "";
        }

        private static bool ParseBool(string v, bool def)
        {
            if (string.IsNullOrWhiteSpace(v))
            {
                return def;
            }
            switch (v.Trim().ToLowerInvariant())
            {
                case "true":
                case "1":
                case "yes":
                case "on":
                    return true;
                case "false":
                case "0":
                case "no":
                case "off":
                    return false;
                default:
                    return def;
            }
        }
    }
}
