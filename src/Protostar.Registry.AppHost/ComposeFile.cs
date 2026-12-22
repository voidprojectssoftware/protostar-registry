using System.Text.RegularExpressions;
using Aspire.Hosting.Docker.Resources.ComposeNodes;
using Aspire.Hosting.Docker.Resources.ServiceNodes;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;

/// <summary>The Compose file a registry on somebody's own server runs from, <c>deploy/compose/compose.yaml</c> (ADR 0019).</summary>
/// <remarks>
/// <para>
/// It is this AppHost's publish mode: <c>scripts/compose-file.sh</c> writes the file, and CI fails when the committed one differs. It is not the
/// local stack with other values. A server runs the released image, keeps session content in a folder instead of an object store, has Caddy in
/// front, and has no docs site, no development certificate and no GitHub placeholder, so the resources are its own.
/// </para>
/// <para>
/// People read this file before they run it. Aspire's writer has no comments and quotes every value, so <see cref="Readable"/> goes over the
/// text last. Any setting that is not here goes into the reader's own <c>compose.override.yaml</c>, which Compose reads by itself.
/// </para>
/// </remarks>
internal static partial class ComposeFile
{
    private const string FileName = "compose.yaml";
    private const string Image = "ghcr.io/voidprojectssoftware/protostar-registry";
    private const string CaddyTag = "2.11.9";
    private const string Host = "${REGISTRY_HOST:?set it in .env}";
    private const string Port = "${HTTPS_PORT:-443}";
    private const string Password = "${POSTGRES_PASSWORD:?set it in .env}";
    private const string Data = "/var/lib/protostar-registry";

    /// <summary>Caddy's configuration. Compose fills in the variables, so Caddy sees none.</summary>
    /// <remarks>
    /// Without a word after <c>tls</c>, Caddy gets a certificate for a public name from Let's Encrypt, and makes one itself for an IP address and for a
    /// name it knows no authority certifies. Those last 12 hours, so the key has to stay the same for a client that remembers it.
    /// </remarks>
    private const string Caddyfile =
        $$"""
        {
          # A client that connects to an IP address does not say which name it wants.
          default_sni ${REGISTRY_HOST}
        }

        https://${REGISTRY_HOST}:{{Port}} {
          tls ${CERTIFICATE:-} {
            # The key's fingerprint stays the same when the certificate is renewed.
            reuse_private_keys
          }
          reverse_proxy registry:8080
        }

        """;

    /// <summary>What the file says about itself, and what it says above the first line that starts with each key.</summary>
    private static readonly (string Line, string Comment)[] Comments =
    [
        ("services:",
            """
            # A protostar registry on your own server: the registry, its database, and Caddy for HTTPS.
            #
            # Put two values in a file named .env beside this one:
            #   REGISTRY_HOST=registry.example.com    the name or IP address people will use, without https://
            #   POSTGRES_PASSWORD=...                 letters and digits, for example from: openssl rand -hex 24
            # Then start it, and print the link that makes the first administrator's account:
            #   docker compose up -d --wait
            #   docker compose run --rm registry create-invite --admin
            #
            # Also read from .env, when the defaults do not fit:
            #   HTTPS_PORT=7443                       another port than 443
            #   CERTIFICATE=internal                  for a name that only your network knows, such as registry.lan
            #
            # Put your own changes in compose.override.yaml, which Compose reads by itself, and leave this file as it is.
            # Every setting: https://docs.voidprojects.ai/registry/reference/settings. Generated from src/Protostar.Registry.AppHost.

            """),
        ("      PublicOrigin:", "      # The address the registry names itself by. It also decides how people sign in: a passkey, or a password for an IP address."),
        ("      ObjectStore__Provider:", "      # Session content is files in the volume below, not in an object store."),
        ("      OpenIddict__KeysFolder:", "      # The registry makes the keys it signs with here, on its first start. Without them everybody signs in again."),
        ("      POSTGRES_USER:", "      # Used when the volume is new. Changing them later changes nothing in the database."),
        ("      - \"80:80\"", "      # Port 80 is for getting a certificate, and sends http to https."),
        ("volumes:", "# Everything that has to be kept: registry (session content and keys), postgres, and caddy (certificates)."),
    ];

    /// <summary>Adds the registry, Postgres and Caddy as the Compose file has them.</summary>
    /// <param name="builder">The AppHost's builder, in publish mode.</param>
    /// <param name="postgresTag">The Postgres version, which the local stack runs too.</param>
    public static void AddComposeFile(this IDistributedApplicationBuilder builder, string postgresTag)
    {
        builder.AddDockerComposeEnvironment("compose")
            .WithDashboard(enabled: false)
            .ConfigureComposeFile(file =>
            {
                file.AddConfig(new Config { Name = "caddyfile", Content = Caddyfile });

                // Compose's own default network does the same, and a service added in an override file joins it.
                file.Networks.Clear();
                foreach (var service in file.Services.Values)
                {
                    service.Restart = "unless-stopped";
                    service.Networks.Clear();
                    service.Expose.Clear();
                }
            });

        builder.AddContainer("registry", Image, $"v{Version(builder)}")
            .WithVolume("registry", Data)
            .PublishAsDockerComposeService((_, service) =>
            {
                service.AddEnvironmentalVariable("PublicOrigin", $"https://{Host}:{Port}");
                // GSS Encryption Mode=Disable: the image has no Kerberos library, and without it Npgsql logs a load error.
                service.AddEnvironmentalVariable("ConnectionStrings__registrydb",
                    $"Host=postgres;Database=registry;Username=registry;Password={Password};GSS Encryption Mode=Disable");
                service.AddEnvironmentalVariable("ObjectStore__Provider", "filesystem");
                service.AddEnvironmentalVariable("ObjectStore__Root", $"{Data}/blobs");
                service.AddEnvironmentalVariable("OpenIddict__KeysFolder", $"{Data}/keys");
                // The image's own check, more often, so that `up --wait` notices the start soon.
                service.Healthcheck = new Healthcheck { Interval = "10s", Timeout = "5s", Retries = 6, StartPeriod = "30s" };
                service.DependsOn = new() { ["postgres"] = new() { Condition = "service_healthy" } };
            });

        builder.AddContainer("postgres", "postgres", postgresTag)
            // Postgres 18 images keep data under /var/lib/postgresql/18/docker, so the parent is mounted.
            .WithVolume("postgres", "/var/lib/postgresql")
            .PublishAsDockerComposeService((_, service) =>
            {
                service.AddEnvironmentalVariable("POSTGRES_USER", "registry");
                service.AddEnvironmentalVariable("POSTGRES_DB", "registry");
                service.AddEnvironmentalVariable("POSTGRES_PASSWORD", Password);
                service.Healthcheck = new Healthcheck
                {
                    // Over TCP: while it makes the database on the first start, Postgres answers on its socket only, and then restarts.
                    Test = ["CMD", "pg_isready", "-h", "localhost", "-U", "registry", "-d", "registry"],
                    Interval = "5s",
                    Timeout = "5s",
                    Retries = 24,
                    StartPeriod = "30s",
                };
            });

        builder.AddContainer("caddy", "caddy", CaddyTag)
            .WithVolume("caddy", "/data")
            .PublishAsDockerComposeService((_, service) =>
            {
                service.Ports = [$"{Port}:{Port}", "80:80"];
                service.AddConfig(new ConfigReference { Source = "caddyfile", Target = "/etc/caddy/Caddyfile" });
                // Healthy, so that Caddy does not ask an authority for a certificate while the registry refuses the address in .env.
                service.DependsOn = new() { ["registry"] = new() { Condition = "service_healthy" } };
            });

#pragma warning disable ASPIREPIPELINES001, ASPIREPIPELINES004 // The pipeline API is marked experimental. An Aspire upgrade that changes it fails here, in the build.
        builder.Pipeline.AddStep("readable-compose-file", async context =>
        {
            var folder = context.Services.GetRequiredService<IPipelineOutputService>().GetOutputDirectory();
            var written = Path.Combine(folder, "docker-compose.yaml");
            await File.WriteAllTextAsync(Path.Combine(folder, FileName), Readable(await File.ReadAllTextAsync(written, context.CancellationToken)), context.CancellationToken);
            File.Delete(written);
            // Aspire lists the variables it knows of here. It knows none of these.
            File.Delete(Path.Combine(folder, ".env"));
        }, dependsOn: "publish-compose", requiredBy: WellKnownPipelineSteps.Publish);
#pragma warning restore ASPIREPIPELINES001, ASPIREPIPELINES004
    }

    /// <summary>Aspire's text in the short forms people write by hand, and with <see cref="Comments"/>.</summary>
    /// <remarks>Text, because the model Aspire writes from has no place for a comment. A comment whose line is gone fails the build rather than disappearing.</remarks>
    private static string Readable(string yaml)
    {
        yaml = yaml.ReplaceLineEndings("\n");
        yaml = LongVolume().Replace(yaml, "      - $2:$1\n");
        yaml = LongList().Replace(yaml, list => $"{list.Groups[1].Value} [{string.Join(", ", ListItem().Matches(list.Groups[2].Value).Select(item => item.Groups[1].Value))}]\n");
        yaml = OneLineContent().Replace(yaml, _ => "    content: |\n" + string.Concat(Caddyfile.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').Select(line => line.Length == 0 ? "\n" : $"      {line}\n")));
        var lines = yaml.TrimEnd('\n').Split('\n')
            .Where(line => line is not "    driver: \"local\"")
            .Select(line => Unquotable().Replace(line, "$1$2"))
            .Select(line => line.StartsWith($"    image: {Image}:", StringComparison.Ordinal) ? $"{line} # x-release-please-version" : line)
            .ToList();

        // An empty line before each service but the first, and before each part of the file.
        var services = lines.IndexOf("volumes:");
        for (var at = lines.Count - 1; at > 1; at--)
        {
            if (Heading().IsMatch(lines[at]) && (at < services || !lines[at].StartsWith(' ')))
                lines.Insert(at, "");
        }

        foreach (var (start, comment) in Comments)
        {
            var at = lines.FindIndex(line => line.StartsWith(start, StringComparison.Ordinal));
            if (at < 0)
                throw new InvalidOperationException($"The Compose file has no line that starts with '{start}', which has a comment in {nameof(ComposeFile)}.");
            lines.Insert(at, comment);
        }

        return string.Join('\n', lines) + "\n";
    }

    /// <summary>The release in <c>version.txt</c>, which release-please changes here and in the committed file at once.</summary>
    private static string Version(IDistributedApplicationBuilder builder) =>
        File.ReadAllText(Path.Combine(builder.AppHostDirectory, "..", "..", "version.txt")).Trim();

    // A quoted value that means the same without: it starts with a letter, a slash or a variable, or is a time, and has nothing YAML reads as its own.
    [GeneratedRegex("""^(\s*(?:- )?(?:[A-Za-z_]+: )?)"((?:[A-Za-z/]|\$\{|\d+s$)(?:[^":#\\]|:(?! ))*|\d+s)"$""")]
    private static partial Regex Unquotable();

    [GeneratedRegex("""      - type: "volume"\n        target: "([^"]+)"\n        source: "([^"]+)"\n        read_only: false\n""")]
    private static partial Regex LongVolume();

    // The one list of words, a health check's command.
    [GeneratedRegex("""(      test:)\n((?:        - ".*"\n)+)""")]
    private static partial Regex LongList();

    [GeneratedRegex("""- (".*")\n""")]
    private static partial Regex ListItem();

    [GeneratedRegex("""    content: ".*"\n?""")]
    private static partial Regex OneLineContent();

    [GeneratedRegex("""^(?:  )?[a-z]+:$""")]
    private static partial Regex Heading();
}
