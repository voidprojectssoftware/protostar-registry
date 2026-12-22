using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ServiceDiscovery;
using Microsoft.Extensions.Logging.Console;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Protostar.Registry.ServiceDefaults;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Microsoft.Extensions.Hosting;

// Adds common Aspire services: service discovery, resilience, health checks, and OpenTelemetry.
// This project should be referenced by each service project in your solution.
// To learn more about using this project, see https://aka.ms/aspire/service-defaults
public static class Extensions
{
    private const string HealthEndpointPath = "/health";

    /// <summary>Where the liveness check answers: the process alone, never the database.</summary>
    public const string AlivenessEndpointPath = "/alive";

    /// <summary>Adds service discovery, resilience, health checks and OpenTelemetry.</summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="serviceVersion">The <c>service.version</c> resource attribute: the build's version.</param>
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder, string? serviceVersion = null) where TBuilder : IHostApplicationBuilder
    {
        builder.ConfigureConsoleLogging();

        builder.ConfigureOpenTelemetry(serviceVersion);

        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();

        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            // Turn on resilience by default
            http.AddStandardResilienceHandler();

            // Turn on service discovery by default
            http.AddServiceDiscovery();
        });

        // Uncomment the following to restrict the allowed schemes for service discovery.
        // builder.Services.Configure<ServiceDiscoveryOptions>(options =>
        // {
        //     options.AllowedSchemes = ["https"];
        // });

        return builder;
    }

    /// <summary>Sets the console's format: JSON lines with the trace and span ids outside Development, the simple format in it.</summary>
    /// <remarks>
    /// <para>
    /// Every log scope carries the current trace and span ids (<see cref="ActivityTrackingOptions"/>), and the JSON formatter
    /// writes scopes, so a line in <c>docker logs</c> or Loki can be found from a trace and the other way round. Development
    /// keeps the simple, readable format. Where the console writes (stdout, or stderr for <c>migrate</c>, whose
    /// <c>--script</c> writes SQL to stdout) is <see cref="ConsoleLoggerOptions.LogToStandardErrorThreshold"/>, which
    /// does not depend on the format.
    /// </para>
    /// <para>
    /// In every environment the console provider is <see cref="RedactingConsoleLoggerProvider"/>, which writes a library
    /// exception without its message, as the OTLP records are written (<see cref="ForeignExceptionLogProcessor"/>).
    /// </para>
    /// </remarks>
    public static TBuilder ConfigureConsoleLogging<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.Configure(options => options.ActivityTrackingOptions = ActivityTrackingOptions.TraceId | ActivityTrackingOptions.SpanId);
        if (!builder.Environment.IsDevelopment())
        {
            builder.Logging.AddJsonConsole(options =>
            {
                options.IncludeScopes = true;
                options.UseUtcTimestamp = true;
                options.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffZ";
            });
        }

        builder.Services.RedactConsoleExceptions();
        return builder;
    }

    /// <summary>The <c>service.name</c> the registry reports, unless <c>OTEL_SERVICE_NAME</c> names another (the AppHost names its resource).</summary>
    public const string ServiceName = "protostar-registry";

    /// <summary>Adds OpenTelemetry logging, metrics and tracing, exported over OTLP when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set, each signal unless <c>OTEL_{SIGNAL}_EXPORTER=none</c>.</summary>
    /// <remarks>
    /// <c>OTEL_SDK_DISABLED=true</c> adds none of it: no provider, no listener, so the registry's own spans are never even
    /// created. Traced sources: the API's own (<c>Protostar.Registry.Api</c>, the application name), ASP.NET Core, HttpClient,
    /// <c>Npgsql</c> (which the Aspire component also adds; listed so it is explicit) and the MCP SDK's
    /// <c>Experimental.ModelContextProtocol</c>. Every query value is replaced by <c>Redacted</c> on the server and client spans
    /// (<see cref="RedactQuery"/>), and ADR 0011 keeps the libraries' other defaults on: no SQL parameter values, no MCP
    /// tool arguments or results, and ASP.NET Core's <c>RecordException</c> off (the service span records the exception).
    /// </remarks>
    /// <param name="builder">The host builder.</param>
    /// <param name="serviceVersion">The <c>service.version</c> resource attribute.</param>
    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder, string? serviceVersion = null) where TBuilder : IHostApplicationBuilder
    {
        if (SdkDisabled(builder.Configuration))
            return builder;

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        // Before AddOpenTelemetryExporters adds the exporter, so a library exception's message is gone before a record is exported.
        builder.Services.ConfigureOpenTelemetryLoggerProvider(logging => logging.AddProcessor(new ForeignExceptionLogProcessor()));

        // The libraries' own exception events (HttpClient's, Npgsql's) lose a library message as they are recorded.
        ForeignExceptionSpanEvents.Install();

        var serviceName = builder.Configuration["OTEL_SERVICE_NAME"] is { Length: > 0 } configured ? configured : ServiceName;
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName, serviceVersion: serviceVersion, autoGenerateServiceInstanceId: false))
            .WithMetrics(metrics =>
            {
                // The API's own meter (the telemetry relay's drop counter), named as its ActivitySource is.
                metrics.AddMeter(builder.Environment.ApplicationName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();
            })
            .WithTracing(tracing =>
            {
                tracing.AddSource(builder.Environment.ApplicationName)
                    .AddSource("Npgsql")
                    .AddSource("Experimental.ModelContextProtocol")
                    .AddAspNetCoreInstrumentation(tracing =>
                    {
                        // Exclude health check requests from tracing
                        tracing.Filter = context =>
                            !context.Request.Path.StartsWithSegments(HealthEndpointPath)
                            && !context.Request.Path.StartsWithSegments(AlivenessEndpointPath);
                        // The instrumentation redacts only a few signature keys; a query value can be search text.
                        tracing.EnrichWithHttpRequest = (activity, request) =>
                        {
                            if (request.QueryString.HasValue)
                                activity.SetTag(UrlQuery, RedactQuery(request.QueryString.Value));
                        };
                    })
                    .AddHttpClientInstrumentation(tracing =>
                        tracing.EnrichWithHttpRequestMessage = (activity, request) =>
                        {
                            if (request.RequestUri is { IsAbsoluteUri: true, Query.Length: > 0 } uri)
                                activity.SetTag(UrlFull, uri.GetLeftPart(UriPartial.Path) + RedactQuery(uri.Query));
                        });
            });

        builder.AddOpenTelemetryExporters();
        builder.AddRequestTelemetryFlush();

        return builder;
    }

    /// <summary>With <c>Telemetry:FlushEachRequest</c> on, flushes every provider at the end of each request (<see cref="RequestTelemetryFlush"/>).</summary>
    /// <remarks>
    /// After <see cref="AddOpenTelemetryExporters{TBuilder}"/>, so the flushing processor comes after the exporters' and a request's
    /// server span is in the batch before it is flushed. Refused at startup when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is not on
    /// loopback: a flush per request is for a collector next to the process (such as a forwarder in the Lambda image), never one across the internet.
    /// </remarks>
    private static TBuilder AddRequestTelemetryFlush<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        if (!RequestTelemetryFlush.IsOn(builder.Configuration))
            return builder;
        var endpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        if (!string.IsNullOrWhiteSpace(endpoint) && !RequestTelemetryFlush.IsLoopback(endpoint))
            throw new InvalidOperationException(
                $"{RequestTelemetryFlush.Setting} flushes at the end of every request, so it needs a collector on loopback " +
                "(such as a forwarder in the same Lambda image); OTEL_EXPORTER_OTLP_ENDPOINT is not on this machine.");

        builder.Services.AddSingleton<RequestTelemetryFlush>();
        builder.Services.ConfigureOpenTelemetryTracerProvider((services, tracing) =>
            tracing.AddProcessor(new ServerSpanFlushProcessor(services.GetRequiredService<RequestTelemetryFlush>())));
        builder.Services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, RequestTelemetryFlushStartupFilter>();
        return builder;
    }

    private const string UrlQuery = "url.query";
    private const string UrlFull = "url.full";

    /// <summary>A query string with every value replaced by <c>Redacted</c> and the keys kept: <c>?q=Redacted&amp;kind=Redacted</c>.</summary>
    /// <remarks>
    /// ADR 0011's never-record list includes search text, which <c>GET /v1/search?q=...</c> carries. The ASP.NET Core and
    /// HttpClient instrumentations redact only a few signature keys by default, so every value goes; the keys stay, which says
    /// what was asked for without what was searched.
    /// </remarks>
    public static string RedactQuery(string? query)
    {
        if (string.IsNullOrEmpty(query))
            return string.Empty;
        var pairs = query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        return "?" + string.Join('&', pairs.Select(pair => pair.Split('=', 2)[0] + "=Redacted"));
    }

    /// <summary>Adds the OTLP exporter to each signal that exports: one with <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> set and <c>OTEL_{SIGNAL}_EXPORTER</c> not <c>none</c>.</summary>
    /// <remarks>
    /// <para>
    /// Per signal rather than <c>UseOtlpExporter</c>, which always exports all three: an operator whose logs already reach
    /// their backend from the console (Alloy or Promtail shipping <c>docker logs</c> to Loki) sets <c>OTEL_LOGS_EXPORTER=none</c>
    /// so each line arrives once, and one whose collector takes only traces (Tempo's own OTLP receiver) sets
    /// <c>OTEL_METRICS_EXPORTER=none</c> too. <c>OTEL_TRACES_EXPORTER</c>, <c>OTEL_METRICS_EXPORTER</c> and
    /// <c>OTEL_LOGS_EXPORTER</c> are the specification's variables; the .NET SDK does not read them, so this does, for the
    /// values <c>otlp</c> (the default) and <c>none</c>.
    /// </para>
    /// <para>
    /// Each exporter reads the standard variables itself: <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> (a base URL; with
    /// <c>http/protobuf</c> it appends <c>/v1/traces</c>, <c>/v1/metrics</c>, <c>/v1/logs</c>), <c>OTEL_EXPORTER_OTLP_PROTOCOL</c>
    /// (the .NET default is <c>grpc</c>), <c>OTEL_EXPORTER_OTLP_HEADERS</c> and <c>OTEL_EXPORTER_OTLP_TIMEOUT</c>.
    /// </para>
    /// </remarks>
    private static TBuilder AddOpenTelemetryExporters<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        if (Exports(builder.Configuration, "TRACES"))
            builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddOtlpExporter());
        if (Exports(builder.Configuration, "METRICS"))
            builder.Services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddOtlpExporter());
        // Registered after ForeignExceptionLogProcessor, so the exporter is the last processor and sees records without library messages.
        if (Exports(builder.Configuration, "LOGS"))
            builder.Services.ConfigureOpenTelemetryLoggerProvider(logging => logging.AddOtlpExporter());

        return builder;
    }

    /// <summary>Whether <paramref name="signal"/> (<c>TRACES</c>, <c>METRICS</c>, <c>LOGS</c>) is exported over OTLP.</summary>
    /// <remarks>An endpoint is required; then any value of <c>OTEL_{signal}_EXPORTER</c> but <c>none</c> exports, as unset does.</remarks>
    public static bool Exports(IConfiguration configuration, string signal) =>
        !string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"])
        && !string.Equals(configuration[$"OTEL_{signal}_EXPORTER"]?.Trim(), "none", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether any signal is exported over OTLP: <see cref="Exports"/> for one of them, and <c>OTEL_SDK_DISABLED</c> not <c>true</c>.</summary>
    public static bool ExportsAnything(IConfiguration configuration) =>
        !SdkDisabled(configuration)
        && (Exports(configuration, "TRACES") || Exports(configuration, "METRICS") || Exports(configuration, "LOGS"));

    private static bool SdkDisabled(IConfiguration configuration) =>
        string.Equals(configuration["OTEL_SDK_DISABLED"], "true", StringComparison.OrdinalIgnoreCase);

    public static TBuilder AddDefaultHealthChecks<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddHealthChecks()
            // Add a default liveness check to ensure app is responsive
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

        return builder;
    }

    /// <summary>Maps <c>/health</c>, which runs every health check, and <c>/alive</c>, which runs only the process's own.</summary>
    /// <param name="app">The app.</param>
    /// <param name="health">What else <c>/health</c> needs, such as authorization; <c>null</c> for nothing.</param>
    public static WebApplication MapDefaultEndpoints(this WebApplication app, Action<IEndpointConventionBuilder>? health = null)
    {
        // Mapped in every environment: the container's HEALTHCHECK and the reverse proxy probe /health. The
        // response is only the aggregate status word ("Healthy", "Degraded", "Unhealthy"), no check details, so
        // exposing it publicly reveals nothing beyond whether the service and its database are up.
        // See https://aka.ms/aspire/healthchecks.

        // All health checks must pass for app to be considered ready to accept traffic after starting
        var all = app.MapHealthChecks(HealthEndpointPath);
        health?.Invoke(all);

        // Only health checks tagged with the "live" tag must pass for app to be considered alive
        app.MapHealthChecks(AlivenessEndpointPath, new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains("live")
        });

        return app;
    }
}
