using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;
using Protostar.Registry.ServiceDefaults;

namespace Protostar.Registry.Tests.Architecture;

/// <summary>Every application service method an endpoint or MCP tool calls is a span, and every span attribute key is declared (ADR 0011).</summary>
/// <remarks>
/// <para>
/// These tests read the API's IL with <see cref="Il"/>, as <see cref="EndpointArchitectureTests"/> does. A service method is
/// a method of a class whose name ends in <c>Service</c> that an endpoint or tool class's IL calls. Its own IL, or its state
/// machine's <c>MoveNext</c> when it is async, must call <see cref="ProtostarTelemetry.StartService{TService}"/> with its own
/// class as the type argument, so the span is named for it.
/// </para>
/// <para>
/// A method that only returns another method's task (<c>SkillPushService.PushToAsync</c> returning the private
/// <c>PushAsync</c>'s) does not count its callee's span: it starts its own. The callee may be private and spanless, and a
/// public callee's span would carry the other method's name; one rule with no exceptions is also one an agent cannot
/// misread.
/// </para>
/// <para>
/// Attribute keys: every call to <see cref="Activity.SetTag"/>, <see cref="Activity.AddTag(string, object)"/> or
/// <see cref="TagList.Add(string, object)"/> in the API must take its key straight from a string constant (an
/// <c>ldstr</c>, which is what a <c>const</c> compiles to) that <see cref="ProtostarAttributes"/> declares. A key computed at
/// run time, or loaded across a branch, cannot be checked and fails too. Baggage is never set.
/// </para>
/// </remarks>
public sealed class TelemetryArchitectureTests
{
    private static readonly Assembly Api = typeof(SkillEndpoints).Assembly;

    public static TheoryData<string> ServiceMethods()
    {
        var data = new TheoryData<string>();
        foreach (var name in CalledServiceMethods().Select(Describe).Distinct())
            data.Add(name);
        return data;
    }

    [Fact]
    public void The_check_sees_the_service_methods_endpoints_and_tools_call()
    {
        var methods = CalledServiceMethods().Select(Describe).ToList();
        Assert.Contains("SkillPushService.PushAsync", methods);
        Assert.Contains("SearchService.SearchAsync", methods);
        Assert.True(methods.Count >= 60, "Expected the registry's service methods; found " + string.Join(", ", methods));
    }

    [Theory]
    [MemberData(nameof(ServiceMethods))]
    public void Every_service_method_an_endpoint_or_tool_calls_starts_a_span(string serviceMethod)
    {
        var overloads = CalledServiceMethods().Where(m => Describe(m) == serviceMethod).ToList();
        var method = overloads[0];
        Assert.True(
            overloads.All(m => StartsSpan(m, nameof(ProtostarTelemetry.StartService), m.DeclaringType!)),
            $"{serviceMethod} is called by an endpoint or tool but starts no span: begin it with " +
            $"'using var activity = ProtostarTelemetry.StartService<{method.DeclaringType!.Name}>();' (ADR 0011).");
    }

    [Fact]
    public void Every_domain_event_handler_starts_a_span()
    {
        var handlers = Api.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } &&
                t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>)))
            .ToList();
        Assert.NotEmpty(handlers);

        var spanless = handlers
            .SelectMany(h => h.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => m.Name == "HandleAsync"))
            .Where(m => !StartsSpan(m, nameof(ProtostarTelemetry.StartHandler), m.DeclaringType!))
            .Select(Describe)
            .ToList();

        Assert.True(spanless.Count == 0, $"Domain event handlers without a span: {string.Join(", ", spanless)}. Begin HandleAsync with ProtostarTelemetry.StartHandler<TheHandler>().");
    }

    [Fact]
    public void Every_background_pass_starts_a_root_span()
    {
        var services = Api.GetTypes().Where(t => typeof(BackgroundService).IsAssignableFrom(t) && !t.IsAbstract).ToList();
        Assert.NotEmpty(services);

        var spanless = services
            .Where(s => !Il.MethodsOf(s).Any(m => StartsSpan(m, nameof(ProtostarTelemetry.StartPass), s)))
            .Select(s => s.Name)
            .ToList();

        Assert.True(spanless.Count == 0, $"Background services without a pass span: {string.Join(", ", spanless)}. Start each pass with ProtostarTelemetry.StartPass<TheService>().");
    }

    [Fact]
    public void Every_attribute_key_is_declared()
    {
        var declared = Declared();
        var tagCalls = 0;
        var problems = new List<string>();
        foreach (var type in Api.GetTypes())
        {
            foreach (var method in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)).Where(m => m.GetMethodBody() is not null))
            {
                var instructions = Il.Instructions(method);
                for (var i = 0; i < instructions.Count; i++)
                {
                    if (instructions[i].OpCode.OperandType != OperandType.InlineMethod || Il.Resolve(method, instructions[i].Operand) is not MethodInfo callee)
                        continue;
                    if (IsBaggage(callee))
                    {
                        problems.Add($"{Describe(method)} sets baggage, which is never set (ADR 0011)");
                        continue;
                    }

                    if (!IsTag(callee))
                        continue;
                    tagCalls++;
                    var key = Il.Producer(method, instructions, i, fromTop: 2);
                    if (key is not { } ldstr || ldstr.OpCode != OpCodes.Ldstr)
                        problems.Add($"{Describe(method)} calls {callee.DeclaringType!.Name}.{callee.Name} at IL_{instructions[i].Offset:x4} with a key that is not a constant");
                    else if (!declared.Contains(Il.String(method, ldstr)))
                        problems.Add($"{Describe(method)} sets '{Il.String(method, ldstr)}', which ProtostarAttributes does not declare");
                }
            }
        }

        Assert.True(tagCalls > 0, "Expected tag calls in ProtostarTelemetry; the check read none.");
        Assert.True(problems.Count == 0, "Undeclared span attribute keys: " + string.Join("; ", problems) + ".");
    }

    [Fact]
    public void No_log_call_bypasses_the_source_generator()
    {
        var calls = new List<string>();
        var generated = 0;
        foreach (var assembly in new[] { Api, typeof(ForeignExceptionMessages).Assembly })
        {
            foreach (var type in assembly.GetTypes())
            {
                foreach (var method in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)).Where(m => m.GetMethodBody() is not null))
                {
                    if (method.GetCustomAttribute<LoggerMessageAttribute>() is not null)
                        generated++;
                    foreach (var callee in Il.MembersUsedBy(method).OfType<MethodInfo>())
                    {
                        if (callee.DeclaringType == typeof(LoggerExtensions) && callee.Name.StartsWith("Log", StringComparison.Ordinal))
                            calls.Add($"{Describe(method)} calls LoggerExtensions.{callee.Name}");
                    }
                }
            }
        }

        Assert.True(generated > 0, "Expected the generated [LoggerMessage] methods; the check read none.");
        Assert.True(calls.Count == 0,
            "Log calls that bypass the source generator: " + string.Join("; ", calls.Distinct()) +
            ". Declare a [LoggerMessage] method in the feature's *Log class instead (ADR 0011).");
    }

    [Fact]
    public void Only_the_S3_store_calls_the_AWS_SDK()
    {
        var reached = new List<string>();
        var sdkCalls = 0;
        foreach (var type in Api.GetTypes().Where(t => !IsCompilerGenerated(t)))
        {
            foreach (var member in Il.MembersUsedBy(type))
            {
                if (member is not MethodBase callee || callee.DeclaringType?.Namespace?.StartsWith("Amazon", StringComparison.Ordinal) != true)
                    continue;
                if (type == typeof(S3BlobStore))
                    sdkCalls++;
                else
                    reached.Add($"{type.Name} calls {callee.DeclaringType.Name}.{callee.Name}");
            }
        }

        Assert.True(sdkCalls > 0, "Expected S3BlobStore's calls into the AWS SDK; the check read none.");
        Assert.True(reached.Count == 0,
            "Object store calls outside S3BlobStore, which only TracedBlobStore calls: " + string.Join("; ", reached.Distinct()) +
            ". Go through IBlobStore, so the call is a span (ADR 0011).");
    }

    [Fact]
    public void Only_TracedBlobStore_reaches_an_object_store_adapter()
    {
        Type[] adapters = [typeof(FileSystemBlobStore), typeof(S3BlobStore)];
        Type[] allowed = [.. adapters, typeof(TracedBlobStore), typeof(ObjectStoreRegistration)];
        var reached = Api.GetTypes()
            .Where(t => !IsCompilerGenerated(t) && !allowed.Contains(t))
            .Where(t => Il.MembersUsedBy(t).Any(m => adapters.Any(adapter => RefersTo(m, adapter))))
            .Select(t => t.Name)
            .ToList();

        Assert.True(reached.Count == 0,
            $"Code that reaches an object store adapter without TracedBlobStore: {string.Join(", ", reached)}. Take an IBlobStore instead (ADR 0011, ADR 0013).");

        // A new adapter is added here and to the contract suite (BlobStoreContract in the acceptance project).
        var stores = Api.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IBlobStore).IsAssignableFrom(t)).ToList();
        // GatedBlobStore goes around TracedBlobStore, not around an adapter.
        Assert.Equal([typeof(FileSystemBlobStore), typeof(GatedBlobStore), typeof(S3BlobStore), typeof(TracedBlobStore)], stores.OrderBy(t => t.Name));
    }

    [Fact]
    public void Every_object_store_call_is_a_span()
    {
        var map = typeof(TracedBlobStore).GetInterfaceMap(typeof(IBlobStore));
        Assert.NotEmpty(map.TargetMethods);
        var spanless = map.TargetMethods
            .Where(m => !Il.MembersUsedBy(Il.Body(m)).OfType<MethodInfo>().Any(c => c.DeclaringType == typeof(TracedBlobStore) && c.Name == "Start"))
            .Select(Describe)
            .ToList();

        Assert.True(spanless.Count == 0, $"TracedBlobStore methods without a span: {string.Join(", ", spanless)}.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("s3")]
    [InlineData("filesystem")]
    public void The_host_resolves_the_object_store_as_TracedBlobStore(string? provider)
    {
        var services = new ServiceCollection();
        services.AddOptions<ObjectStoreOptions>().Configure(o =>
        {
            if (provider is not null)
                o.Provider = provider;
            o.ServiceUrl = "http://127.0.0.1:9";
            o.AccessKey = "key";
            o.SecretKey = "secret";
            o.Root = Path.Combine(Path.GetTempPath(), "protostar-unused-root");
        });
        services.AddObjectStore();
        using var built = services.BuildServiceProvider();

        Assert.IsType<TracedBlobStore>(built.GetService<IBlobStore>());
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IBlobStore) && d.ImplementationType != typeof(TracedBlobStore) && d.ImplementationType is not null);
    }

    private static bool RefersTo(MemberInfo member, Type adapter) => member switch
    {
        MethodBase method => method.DeclaringType == adapter ||
            (method.IsGenericMethod && method.GetGenericArguments().Contains(adapter)) ||
            (method.DeclaringType is { IsGenericType: true } owner && owner.GetGenericArguments().Contains(adapter)),
        FieldInfo field => field.DeclaringType == adapter || field.FieldType == adapter,
        _ => false,
    };

    // A lambda, state machine or display class belongs to the type that declares it; Il.MembersUsedBy reads it there.
    private static bool IsCompilerGenerated(Type type) =>
        type.IsNested && (type.Name.Contains('<') || type.GetCustomAttribute<System.Runtime.CompilerServices.CompilerGeneratedAttribute>() is not null);

    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    // The keys ProtostarAttributes declares (its own and the semantic conventions it names), nested value lists excluded.
    private static HashSet<string> Declared() =>
        typeof(ProtostarAttributes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToHashSet(StringComparer.Ordinal);

    private static bool IsTag(MethodInfo callee) =>
        (callee.DeclaringType == typeof(Activity) && callee.Name is nameof(Activity.SetTag) or nameof(Activity.AddTag)) ||
        (callee.DeclaringType == typeof(TagList) && callee.Name == nameof(TagList.Add) && callee.GetParameters().Length == 2) ||
        (callee.DeclaringType == typeof(ActivityTagsCollection) && callee.Name is "Add" && callee.GetParameters().Length == 2);

    private static bool IsBaggage(MethodInfo callee) =>
        callee.DeclaringType == typeof(Activity) && callee.Name is nameof(Activity.SetBaggage) or nameof(Activity.AddBaggage);

    /// <summary>The methods of <c>*Service</c> classes that an endpoint or tool class's IL calls.</summary>
    private static List<MethodInfo> CalledServiceMethods() =>
        EndpointArchitectureTests.Endpoints()
            .SelectMany(Il.MembersUsedBy)
            .OfType<MethodInfo>()
            .Where(m => m.DeclaringType is { IsClass: true } t && t.Assembly == Api && t.Name.EndsWith("Service", StringComparison.Ordinal) && !t.IsNested)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.IsGenericMethod ? m.GetGenericMethodDefinition() : m)
            .Distinct()
            .OrderBy(Describe, StringComparer.Ordinal)
            .ToList();

    /// <summary>Whether the body of <paramref name="method"/> calls <c>ProtostarTelemetry.{starter}&lt;owner&gt;</c>.</summary>
    private static bool StartsSpan(MethodBase method, string starter, Type owner) =>
        Il.MembersUsedBy(Il.Body(method))
            .OfType<MethodInfo>()
            .Any(m => m.DeclaringType == typeof(ProtostarTelemetry) && m.Name == starter && m.IsGenericMethod &&
                Definition(m.GetGenericArguments()[0]) == Definition(owner));

    private static Type Definition(Type type) => type.IsGenericType ? type.GetGenericTypeDefinition() : type;

    private static string Describe(MethodBase method) => $"{method.DeclaringType?.Name.Split('`')[0]}.{method.Name}";
}
