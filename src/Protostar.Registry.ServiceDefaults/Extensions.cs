using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ServiceDiscovery;
using OpenTelemetry;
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
    private const string AlivenessEndpointPath = "/alive";

    /// <summary>Adds service discovery, resilience, health checks and OpenTelemetry.</summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="serviceVersion">The <c>service.version</c> resource attribute: the build's version.</param>
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder, string? serviceVersion = null) where TBuilder : IHostApplicationBuilder
    {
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

    /// <summary>The <c>service.name</c> the registry reports, unless <c>OTEL_SERVICE_NAME</c> names another (the AppHost names its resource).</summary>
    public const string ServiceName = "protostar-registry";

    /// <summary>Adds OpenTelemetry logging, metrics and tracing, exported over OTLP when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set.</summary>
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
        if (string.Equals(builder.Configuration["OTEL_SDK_DISABLED"], "true", StringComparison.OrdinalIgnoreCase))
            return builder;

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        var serviceName = builder.Configuration["OTEL_SERVICE_NAME"] is { Length: > 0 } configured ? configured : ServiceName;
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName, serviceVersion: serviceVersion, autoGenerateServiceInstanceId: false))
            .WithMetrics(metrics =>
            {
                metrics.AddAspNetCoreInstrumentation()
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

    private static TBuilder AddOpenTelemetryExporters<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        var useOtlpExporter = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

        if (useOtlpExporter)
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        // Uncomment the following lines to enable the Azure Monitor exporter (requires the Azure.Monitor.OpenTelemetry.AspNetCore package)
        //if (!string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
        //{
        //    builder.Services.AddOpenTelemetry()
        //       .UseAzureMonitor();
        //}

        return builder;
    }

    public static TBuilder AddDefaultHealthChecks<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddHealthChecks()
            // Add a default liveness check to ensure app is responsive
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

        return builder;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        // Mapped in every environment: the container's HEALTHCHECK and the reverse proxy probe /health. The
        // response is only the aggregate status word ("Healthy", "Degraded", "Unhealthy"), no check details, so
        // exposing it publicly reveals nothing beyond whether the service and its database are up.
        // See https://aka.ms/aspire/healthchecks.

        // All health checks must pass for app to be considered ready to accept traffic after starting
        app.MapHealthChecks(HealthEndpointPath);

        // Only health checks tagged with the "live" tag must pass for app to be considered alive
        app.MapHealthChecks(AlivenessEndpointPath, new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains("live")
        });

        return app;
    }
}
