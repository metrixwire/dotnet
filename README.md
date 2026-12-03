# MetrixWire (.NET)

Zero-config APM SDK for **.NET 6+**. Add one package and set two environment
variables, and every HTTP request, database query and outbound HTTP call is
instrumented automatically. There is **no manual span API** and no application
code to change. Non-blocking: if the MetrixWire endpoint is down, your app keeps
running normally.

## Install

```bash
dotnet add package MetrixWire
```

## Usage — zero-config (recommended)

The primary path uses a **startup hook**: the runtime loads the SDK *before* your
`Main` runs (the .NET analog of Java's `-javaagent` or PHP's `auto_prepend_file`),
so there are zero code changes. Point `DOTNET_STARTUP_HOOKS` at the installed
`MetrixWire.dll` and set your API key:

```bash
export DOTNET_STARTUP_HOOKS=/path/to/MetrixWire.dll
export METRIXWIRE_KEY=mw_your_key
dotnet run                                         # or: dotnet YourApp.dll
```

> The startup-hook path expects the **assembly path** of `MetrixWire.dll`. After
> `dotnet publish`, it sits next to your app's DLLs; in development it is under
> `~/.nuget/packages/metrixwire/<version>/lib/<tfm>/MetrixWire.dll`. Set
> `DOTNET_STARTUP_HOOKS` to that full path.

That's it. Every incoming request becomes a **trace**, and every query / outbound
HTTP call within it becomes a **span**. No attributes, no middleware to register.

## Usage — DI one-liner (alternative)

If you prefer explicit registration, call `AddMetrixWire()` in your host builder.
It boots the exact same automatic instrumentation:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddMetrixWire();               // reads METRIXWIRE_* env + MetrixWire:* config

var app = builder.Build();
app.MapControllers();
app.Run();
```

Bind from configuration instead of / on top of the environment:

```csharp
builder.Services.AddMetrixWire(builder.Configuration);
```

```jsonc
// appsettings.json
{
  "MetrixWire": {
    "ApiKey": "mw_your_key",
    "Endpoint": "https://metrixwire.com",
    "Enabled": true
  }
}
```

This is **not** a manual span API — it only bootstraps the automatic capture.

## How the automatic tracing works

The SDK subscribes to the .NET **DiagnosticSource** bus
(`DiagnosticListener.AllListeners`) — one central diagnostic bus that every
in-box framework already writes to. A trace is opened for **every incoming
ASP.NET Core request**, and spans are correlated to it through
`System.Diagnostics.Activity` (which flows across `await` and thread-pool hops),
with no per-route setup.

| What | Traced automatically | How |
|---|---|---|
| **ASP.NET Core** (Minimal API, MVC, Razor, gRPC-over-HTTP) | ✅ | `Microsoft.AspNetCore` → `HttpRequestIn.Start`/`.Stop` opens/closes a trace. Route from the matched endpoint's `RoutePattern` (e.g. `/users/{id}`), method + HTTP status captured. |
| **Kestrel / framework-less Minimal API** | ✅ | Same `Microsoft.AspNetCore` diagnostics — no framework niceties required. |
| **EF Core** | ✅ | `Microsoft.EntityFrameworkCore` → `CommandExecuting`/`CommandExecuted` → `db_query` span with the SQL and a best-effort `rowCount`. |
| **Raw ADO.NET · Dapper · `Microsoft.Data.SqlClient` / `System.Data.SqlClient`** | ✅ | `SqlClientDiagnosticListener` → `db_query` span (covers Dapper and hand-written ADO.NET at the command level). |
| **Outbound `HttpClient`** | ✅ | `System.Net.Http` → `HttpRequestOut.Start`/`.Stop` → `http_call` span with the target URL + `statusCode`. |
| **Unhandled exceptions** | ✅ | `Microsoft.AspNetCore` unhandled-exception diagnostics → trace status `error` + `meta.exception` (`type` / `message` / top stack frames). |

Each request trace also records a best-effort **memory delta** (`memoryMb`, from
`GC.GetTotalMemory`) and any **unhandled exception** — the signals the MetrixWire
detectors key on (`slow_db_query`, `n_plus_one_query`, `too_many_queries`,
`large_result_set`, `long_transaction`, `slow_endpoint`, `large_response_payload`,
`memory_spike`, `unhandled_exception`, …).

## Configuration

Read from environment variables (and, with `AddMetrixWire(configuration)`, from
the `MetrixWire` config section which takes precedence):

| Env var | Config key | Default | Meaning |
|---|---|---|---|
| `METRIXWIRE_KEY` | `MetrixWire:ApiKey` | *(none)* | Your project API key. **Required** — without it the SDK stays disabled (with a warning). |
| `METRIXWIRE_ENDPOINT` | `MetrixWire:Endpoint` | `https://metrixwire.com/ingest` | Ingest URL. A base URL is fine — `/ingest` is appended if missing. Only needed for a self-hosted instance — the default is MetrixWire. |
| `METRIXWIRE_ENABLED` | `MetrixWire:Enabled` | `true` | Master switch. Set to `false` to disable entirely. |
| `METRIXWIRE_ENVIRONMENT` | — | *(none)* | Free-form label for where the app runs (`production`, `staging`, a client's name…). Data and issues are then kept per environment. |
| `METRIXWIRE_VISITOR` | — | `on` | Set to `off` to stop forwarding visitor details (device, language, location headers). The IP address is never stored. |

## Escape hatch (optional)

The SDK captures unhandled exceptions automatically. If a framework catches its
own exception before the diagnostics can see it, you can attach it to the active
trace manually — this is **not** a manual span API:

```csharp
try
{
    // ...
}
catch (Exception ex)
{
    MetrixWire.MetrixWire.CaptureException(ex); // never throws
    throw;
}
```

## Non-blocking behavior

- Traces are batched and flushed on a **background task** (every ~5s, or as soon
  as ~20 are queued), off the request path, over a shared `HttpClient` with a
  short timeout.
- The queue is bounded and drops oldest under pressure — monitoring never
  back-pressures your app.
- **All** transport and instrumentation errors are swallowed — monitoring never
  throws into or blocks your application.
- A best-effort final flush runs on process exit.

## Source location

Span source locations are best-effort from the current stack trace. In Release
builds without a PDB they may be empty — that's acceptable and does not affect
capture.

## Building

```bash
dotnet build sdks/dotnet/MetrixWire.csproj -c Release
# multi-targets net6.0 and net8.0; no third-party runtime deps for the core
```

The core instrumentation has **no** third-party runtime dependencies — trace
serialization is a tiny hand-rolled JSON writer, and everything else
(`DiagnosticSource`, `HttpClient`, `Channels`) is in-box on .NET 6+. The optional
`AddMetrixWire()` extension references only the lightweight
`Microsoft.Extensions.*.Abstractions` interface packages.
