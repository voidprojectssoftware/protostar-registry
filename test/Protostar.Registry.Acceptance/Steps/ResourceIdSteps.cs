using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for ResourceIds.feature: the guard that no object the API answers with ships without an <c>id</c> by accident (ADR 0009).</summary>
/// <remarks>
/// Reads the OpenAPI document the registry generates, as <c>/openapi/v1.json</c> serves it in Development, from the host's own document
/// provider: the acceptance host runs as Production, which does not map that route.
/// </remarks>
[Binding]
public sealed class ResourceIdSteps
{
    private readonly RegistryScenario _scenario;

    public ResourceIdSteps(RegistryScenario scenario) => _scenario = scenario;

    [Then("every object schema a successful answer returns has an {string} property, except these")]
    public async Task ThenEveryReturnedObjectHasAnId(string property, DataTable allowed)
    {
        var provider = _scenario.Factory.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");
        var document = await provider.GetOpenApiDocumentAsync(CancellationToken.None);

        var returned = new SortedDictionary<string, IOpenApiSchema>(StringComparer.Ordinal);
        foreach (var (path, item) in document.Paths)
        {
            foreach (var (method, operation) in item.Operations ?? [])
            {
                foreach (var (status, response) in operation.Responses ?? [])
                {
                    if (!status.StartsWith('2'))
                        continue;
                    foreach (var (_, media) in response.Content ?? new Dictionary<string, OpenApiMediaType>())
                    {
                        if (media.Schema is { } schema)
                            Collect(schema, $"{method.Method} {path} {status}", returned);
                    }
                }
            }
        }

        var lacking = returned.Where(s => s.Value.Properties is { Count: > 0 } properties && !properties.ContainsKey(property)).Select(s => s.Key).ToList();
        var exempt = allowed.Rows.Select(r => r["schema"]).ToList();

        // Both ways: a new object without an id fails here until it gets one or is listed with its reason, and a listed name that has
        // since gained an id, or is no longer returned, must leave the list so it cannot hide a later one of the same name.
        Assert.True(
            lacking.Order(StringComparer.Ordinal).SequenceEqual(exempt.Order(StringComparer.Ordinal)),
            $"Returned without `{property}` but not listed: {string.Join(", ", lacking.Except(exempt))}. " +
            $"Listed but not returned without `{property}`: {string.Join(", ", exempt.Except(lacking))}.");
    }

    // Every object schema reachable from a schema, by component name, or by where it sits when it is inline.
    private static void Collect(IOpenApiSchema schema, string where, IDictionary<string, IOpenApiSchema> found)
    {
        var name = schema is OpenApiSchemaReference reference ? reference.Reference.Id ?? where : where;
        if (schema.Properties is { Count: > 0 } && !found.TryAdd(name, schema))
            return;

        foreach (var (key, child) in schema.Properties ?? new Dictionary<string, IOpenApiSchema>())
            Collect(child, $"{name}.{key}", found);
        if (schema.Items is { } items)
            Collect(items, $"{name}[]", found);
        if (schema.AdditionalProperties is { } values)
            Collect(values, $"{name}{{}}", found);
        foreach (var part in (schema.AllOf ?? []).Concat(schema.AnyOf ?? []).Concat(schema.OneOf ?? []))
            Collect(part, name, found);
    }
}
