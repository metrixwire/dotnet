using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MetrixWire
{
    /// <summary>
    /// The optional DI one-liner for teams who prefer explicit registration over
    /// the <c>DOTNET_STARTUP_HOOKS</c> zero-config path. Functionally identical: it
    /// boots the same SDK and the same DiagnosticSource subscription.
    ///
    /// <code>
    /// builder.Services.AddMetrixWire();          // reads env + MetrixWire:* config
    /// </code>
    ///
    /// This is NOT a manual span API — it only bootstraps the automatic
    /// instrumentation. Requests, queries and outbound calls are still captured
    /// with zero code changes to your handlers.
    /// </summary>
    public static class ServiceCollectionExtensions
    {
        /// <summary>
        /// Initialize MetrixWire. Configuration precedence: explicit
        /// <c>MetrixWire:*</c> settings (appsettings.json / user secrets / env) win
        /// over the bare <c>METRIXWIRE_*</c> environment variables, which win over
        /// defaults. Idempotent and never throws.
        /// </summary>
        public static IServiceCollection AddMetrixWire(this IServiceCollection services)
        {
            return AddMetrixWire(services, null);
        }

        /// <summary>
        /// Initialize MetrixWire, binding from an explicit <see cref="IConfiguration"/>
        /// (the <c>MetrixWire</c> section). Values here override the environment.
        /// </summary>
        public static IServiceCollection AddMetrixWire(this IServiceCollection services, IConfiguration configuration)
        {
            try
            {
                string apiKey = null;
                string endpoint = null;
                bool? enabled = null;

                if (configuration != null)
                {
                    IConfigurationSection section = configuration.GetSection("MetrixWire");
                    apiKey = section["ApiKey"] ?? section["Key"];
                    endpoint = section["Endpoint"];
                    string enabledRaw = section["Enabled"];
                    if (!string.IsNullOrWhiteSpace(enabledRaw) && bool.TryParse(enabledRaw, out bool e))
                    {
                        enabled = e;
                    }
                }

                MetrixWire.Init(Config.FromEnvironment(apiKey, endpoint, enabled));
            }
            catch
            {
                // Registration must never break app startup.
            }
            return services;
        }
    }
}
