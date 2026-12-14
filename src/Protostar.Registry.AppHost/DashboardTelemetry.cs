using Aspire.Hosting.ApplicationModel;

/// <summary>Tells a developer how to send a local CLI's telemetry to this stack's dashboard, so a command and the registry show as one trace (registry#174).</summary>
/// <remarks>
/// <para>
/// The dashboard's OTLP endpoint is the one the AppHost gives the API (<c>OTEL_EXPORTER_OTLP_ENDPOINT</c>), read back from the
/// API resource after it starts, because off the default port the launch profile's fixed endpoint is replaced by a random
/// one (<c>ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL=https://127.0.0.1:0</c>). It is gRPC, so the CLI needs
/// <c>OTEL_EXPORTER_OTLP_PROTOCOL=grpc</c> (its own default is <c>http/protobuf</c>).
/// </para>
/// <para>
/// The dashboard accepts telemetry only with its API key (<c>x-otlp-api-key</c>). The key is never printed, which would put it
/// in terminal scrollback and CI logs: the three variables go into a file only the user can read, and the message names
/// the file. The key changes with every AppHost run unless <c>AppHost:OtlpApiKey</c> is set in the AppHost's user secrets.
/// </para>
/// </remarks>
internal static class DashboardTelemetry
{
    private const string Endpoint = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private const string Protocol = "OTEL_EXPORTER_OTLP_PROTOCOL";
    private const string Headers = "OTEL_EXPORTER_OTLP_HEADERS";

    /// <summary>Writes the CLI's variables for <paramref name="api"/>'s dashboard to a private file and prints how to use it.</summary>
    public static async Task PrintAsync(IResourceWithEnvironment api, int apiPort)
    {
        Dictionary<string, string> environment;
        try
        {
            environment = await api.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Run);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"  CLI telemetry: could not read the dashboard's OTLP endpoint ({exception.GetType().Name}).");
            return;
        }

        if (!environment.TryGetValue(Endpoint, out var endpoint) || string.IsNullOrEmpty(endpoint))
        {
            Console.WriteLine("  CLI telemetry: this stack's dashboard has no OTLP endpoint.");
            return;
        }

        var lines = new List<string> { $"{Endpoint}={endpoint}", $"{Protocol}={environment.GetValueOrDefault(Protocol, "grpc")}" };
        if (environment.TryGetValue(Headers, out var headers) && !string.IsNullOrEmpty(headers))
            lines.Add($"{Headers}={headers}");

        var file = Path.Combine(Path.GetTempPath(), $"protostar-registry-{apiPort}-cli-telemetry.env");
        File.Delete(file);
        await using (var stream = new FileStream(file, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        await using (var writer = new StreamWriter(stream))
        {
            foreach (var line in lines)
                await writer.WriteLineAsync(line);
        }

        Console.WriteLine($"  CLI telemetry into this dashboard: OTLP {endpoint} (gRPC, the dashboard's API key in x-otlp-api-key).");
        Console.WriteLine($"    The variables, key included, are in {file} (only you can read it):");
        Console.WriteLine($"    set -a; . {file}; set +a        then run protostar in that shell.");
        Console.WriteLine("    The endpoint serves the ASP.NET Core development certificate; on Linux the CLI trusts it with");
        Console.WriteLine("    SSL_CERT_DIR=$HOME/.aspnet/dev-certs/trust:/etc/ssl/certs (after dotnet dev-certs https --trust).");
    }
}
