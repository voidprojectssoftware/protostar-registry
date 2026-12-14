using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Tests.Architecture;
/// <summary>Endpoint handlers and MCP tools map a request to an application service call and back, so every rule is a service's (ADR 0007).</summary>
/// <summary>Endpoint handlers map a request to an application service call and back, so every rule is a service's (ADR 0007).</summary>
/// <remarks>
/// services. These tests read the IL of each endpoint class and each MCP tool class (its handlers, and the state machines and lambdas the compiler
/// services. These tests read the IL of each endpoint class (its handlers, and the state machines and lambdas the compiler
/// makes of them) and fail on three things a handler must leave to a service: calling behavior of a domain type, reaching the
/// database, and reading the caller from claims instead of through <see cref="RegistryCaller.From"/>.
/// <para>
/// A domain type is one declared under a feature's <c>Domain/</c> folder; the source tree is the only place that says which
/// those are, since a feature keeps one namespace across its folders. Reading a domain value (a property getter, a constant
/// in an endpoint's description) is mapping, so it is allowed; calling any other method or constructor of one is a rule.
/// </para>
/// </remarks>
public sealed partial class EndpointArchitectureTests
{
    // The OAuth server's own endpoints: sign-in protocol plumbing that issues principals rather than serving resources.
    private static readonly string[] ProtocolEndpoints = ["AuthEndpoints", "LoginPageEndpoints", "ConsentPageEndpoints"];

    private static readonly Assembly Api = typeof(SkillEndpoints).Assembly;

    public static TheoryData<string> EndpointClasses()
    {
        var data = new TheoryData<string>();
        foreach (var type in Endpoints())
            data.Add(type.Name);
        return data;
    }

    [Fact]
    public void Every_feature_with_endpoints_is_checked()
    {
        Assert.Contains("SkillEndpoints", Endpoints().Select(t => t.Name));
        Assert.Contains("SessionTools", Endpoints().Select(t => t.Name));
        Assert.True(Endpoints().Count() >= 8, "Expected the registry's resource endpoint classes; found " + string.Join(", ", Endpoints().Select(t => t.Name)));
        Assert.NotEmpty(DomainTypes());
    }

    [Theory]
    [MemberData(nameof(EndpointClasses))]
    public void An_endpoint_calls_no_behavior_of_a_domain_type(string endpoints)
    {
        var domain = DomainTypes();
        var calls = MembersUsedBy(Endpoint(endpoints))
            .OfType<MethodBase>()
            .Where(m => m.DeclaringType is { } t && domain.Contains(Definition(t)))
            .Where(m => !(m is MethodInfo { IsSpecialName: true } getter && getter.Name.StartsWith("get_", StringComparison.Ordinal)))
            .Select(Describe)
            .Distinct()
            .ToList();

        Assert.True(calls.Count == 0, $"{endpoints} decides something a service should: it calls {string.Join(", ", calls)}.");
    }

    [Theory]
    [MemberData(nameof(EndpointClasses))]
    public void An_endpoint_reaches_the_database_only_through_a_service(string endpoints)
    {
        var uses = MembersUsedBy(Endpoint(endpoints))
            .Where(m => m.DeclaringType is { } t &&
                (t == typeof(RegistryDbContext) || Definition(t) == typeof(DbSet<>) || t == typeof(EntityFrameworkQueryableExtensions)))
            .Select(Describe)
            .Distinct()
            .ToList();

        Assert.True(uses.Count == 0, $"{endpoints} queries the database itself: {string.Join(", ", uses)}.");
    }

    [Theory]
    [MemberData(nameof(EndpointClasses))]
    public void An_endpoint_learns_who_calls_only_from_a_registry_caller(string endpoints)
    {
        var reads = MembersUsedBy(Endpoint(endpoints))
            .Where(m => m.DeclaringType is { } t &&
                (t == typeof(ClaimsPrincipal) || t == typeof(ClaimsIdentity) || t.Namespace?.StartsWith("OpenIddict", StringComparison.Ordinal) == true))
            .Select(Describe)
            .Distinct()
            .ToList();

        Assert.True(reads.Count == 0, $"{endpoints} reads claims itself instead of through RegistryCaller.From: {string.Join(", ", reads)}.");
    }

    private static IEnumerable<Type> Endpoints() => Api.GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: true, IsSealed: true, IsNested: false } && t.Name.EndsWith("Endpoints", StringComparison.Ordinal)
            || t.IsDefined(typeof(McpServerToolTypeAttribute), inherit: false))
        .Where(t => !ProtocolEndpoints.Contains(t.Name))
        .OrderBy(t => t.Name);

    private static Type Endpoint(string name) => Endpoints().Single(t => t.Name == name);

    private static Type Definition(Type type) => type.IsGenericType ? type.GetGenericTypeDefinition() : type;

    private static string Describe(MemberInfo member) => $"{member.DeclaringType?.Name}.{member.Name}";

    /// <summary>The types declared in the API's <c>*/Domain/</c> source folders, nested ones included.</summary>
    private static HashSet<Type> DomainTypes([CallerFilePath] string thisFile = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "..", "src", "Protostar.Registry.Api"));
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var feature in Directory.GetDirectories(root))
        {
            var domain = Path.Combine(feature, "Domain");
            if (!Directory.Exists(domain))
                continue;
            foreach (var file in Directory.GetFiles(domain, "*.cs", SearchOption.AllDirectories))
            {
                foreach (Match match in Declaration().Matches(File.ReadAllText(file)))
                    declared.Add(match.Groups["name"].Value);
            }
        }

        var types = Api.GetTypes().Where(t => declared.Contains(t.Name.Split('`')[0]) && t.Namespace?.StartsWith("Protostar.Registry.Api", StringComparison.Ordinal) == true);
        return types.Where(t => !t.IsDefined(typeof(CompilerGeneratedAttribute), false)).ToHashSet();
    }

    /// <summary>Every method, constructor and field the IL of <paramref name="type"/> and its compiler-generated nested types refers to.</summary>
    private static IEnumerable<MemberInfo> MembersUsedBy(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        foreach (var nested in new[] { type }.Concat(Nested(type)))
        {
            foreach (var method in nested.GetMethods(all).Cast<MethodBase>().Concat(nested.GetConstructors(all)))
            {
                if (method.GetMethodBody()?.GetILAsByteArray() is not { } il)
                    continue;
                foreach (var token in Tokens(il))
                {
                    if (Resolve(method, token) is { } member)
                        yield return member;
                }
            }
        }
    }

    private static IEnumerable<Type> Nested(Type type) =>
        type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(n => new[] { n }.Concat(Nested(n)));

    private static MemberInfo? Resolve(MethodBase method, int token)
    {
        var typeArgs = method.DeclaringType is { IsGenericType: true } t ? t.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        try
        {
            return method.Module.ResolveMember(token, typeArgs, methodArgs) as MemberInfo;
        }
        catch (ArgumentException)
        {
            // A token for a type or a signature rather than a member.
            return null;
        }
    }

    // The metadata tokens of the instructions that name a method or field: call, newobj, ldftn, ldfld and the like.
    private static IEnumerable<int> Tokens(byte[] il)
    {
        var position = 0;
        while (position < il.Length)
        {
            OpCode opCode;
            if (il[position] == 0xFE)
            {
                opCode = TwoByte[il[position + 1]];
                position += 2;
            }
            else
            {
                opCode = OneByte[il[position]];
                position += 1;
            }

            if (opCode.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok)
                yield return BitConverter.ToInt32(il, position);

            position += opCode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, position)),
                _ => 4,
            };
        }
    }

    private static readonly OpCode[] OneByte = OpCodeTable(twoByte: false);
    private static readonly OpCode[] TwoByte = OpCodeTable(twoByte: true);

    private static OpCode[] OpCodeTable(bool twoByte)
    {
        var table = new OpCode[256];
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var opCode = (OpCode)field.GetValue(null)!;
            var value = (ushort)opCode.Value;
            if (twoByte ? opCode.Size == 2 : opCode.Size == 1)
                table[value & 0xFF] = opCode;
        }

        return table;
    }

    [GeneratedRegex(@"\b(?:class|record|struct|interface|enum)\s+(?<name>[A-Z]\w*)")]
    private static partial Regex Declaration();
}
