using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Aspire.Hosting.ApplicationModel;

/// <summary>Serves the documentation site from this stack, with this checkout's <c>docs/</c> read in place so an edit shows at once.</summary>
/// <remarks>
/// The site is another repository, protostar-docs, and needs Node. Neither is needed to work on the API, so without them the
/// stack starts as usual and prints how to get the docs. The site's <c>scripts/live.mjs</c> does the work: it installs the
/// packages on the first run, reads this checkout's docs, and finds the CLI's docs beside itself or on GitHub.
/// </remarks>
internal static class DocsSite
{
    private const string DirectoryVariable = "PROTOSTAR_DOCS_DIR";
    private const string LiveScript = "scripts/live.mjs";

    /// <summary>Adds the <c>docs</c> resource, or prints why it is missing.</summary>
    /// <param name="builder">The AppHost's builder.</param>
    /// <param name="port">The site's port, or null for any free one.</param>
    /// <param name="stackName">Names the site's working files. Stacks that run at the same time need different names.</param>
    public static void AddDocsSite(this IDistributedApplicationBuilder builder, int? port, string stackName)
    {
        var registry = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", ".."));
        var setting = Environment.GetEnvironmentVariable(DirectoryVariable);
        var site = Path.GetFullPath(string.IsNullOrEmpty(setting) ? Path.Combine(registry, "..", "protostar-docs") : setting);

        if (WhyNot(site) is { } reason)
        {
            Console.WriteLine();
            Console.WriteLine($"  Documentation: not served, {reason}");
            Console.WriteLine();
            return;
        }

        var docs = builder.AddExecutable("docs", "node", site, LiveScript,
            "--source", $"protostar-registry={Path.Combine(registry, "docs")}",
            "--name", stackName,
            "--host", "0.0.0.0");
        docs
            // All interfaces, so the docs can be read from another machine. They are public; the API stays on localhost.
            .WithHttpEndpoint(port: port)
            .WithEndpoint("http", endpoint => endpoint.TargetHost = "0.0.0.0")
            .WithArgs("--port", docs.GetEndpoint("http").Property(EndpointProperty.TargetPort))
            .WithHttpHealthCheck("/")
            .ExcludeFromManifest()
            .WithUrls(context =>
            {
                var http = context.GetEndpoint("http")!;
                context.Urls.Clear();
                context.Urls.Add(new() { Url = $"http://localhost:{http.Port}/registry", DisplayText = "Documentation", Endpoint = http });
                if (LanAddress() is { } lan)
                    context.Urls.Add(new() { Url = $"http://{lan}:{http.Port}/registry", DisplayText = "Documentation (from another machine)", Endpoint = http });
            })
            .OnResourceReady((_, _, _) =>
            {
                var sitePort = docs.GetEndpoint("http").Port;
                Console.WriteLine();
                Console.WriteLine($"  Documentation: http://localhost:{sitePort}/registry" +
                    (LanAddress() is { } lan ? $"   (from another machine: http://{lan}:{sitePort}/registry)" : string.Empty));
                Console.WriteLine($"    Live from {Path.Combine(registry, "docs")}: save a Markdown file and the page changes.");
                Console.WriteLine();
                return Task.CompletedTask;
            });
    }

    private static string? WhyNot(string site)
    {
        if (!Directory.Exists(site))
            return $"no protostar-docs checkout at {site}. To get it:{Environment.NewLine}" +
                $"    git clone https://github.com/voidprojectssoftware/protostar-docs.git \"{site}\"{Environment.NewLine}" +
                $"    or set {DirectoryVariable} to a checkout elsewhere, then restart the AppHost.";
        if (!File.Exists(Path.Combine(site, LiveScript)))
            return $"{site} has no {LiveScript}. Update that checkout (git pull), then restart the AppHost.";
        if (!IsOnPath(OperatingSystem.IsWindows() ? "node.exe" : "node"))
            return "Node.js is not on the PATH. Install Node.js 20 or newer (https://nodejs.org), then restart the AppHost.";
        return null;
    }

    private static bool IsOnPath(string command) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => File.Exists(Path.Combine(directory, command)));

    /// <summary>This machine's address on the network its default route uses, or null when it has none.</summary>
    /// <remarks>Only an interface with a gateway counts, which leaves out Docker's bridges.</remarks>
    private static IPAddress? LanAddress() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up)
            .Select(network => network.GetIPProperties())
            .Where(properties => properties.GatewayAddresses.Any(gateway => !gateway.Address.Equals(IPAddress.Any)))
            .SelectMany(properties => properties.UnicastAddresses)
            .Select(unicast => unicast.Address)
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork);
}
