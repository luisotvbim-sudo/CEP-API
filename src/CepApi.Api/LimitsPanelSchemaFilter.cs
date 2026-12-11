using CepApi.Application;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace CepApi.Api;

public sealed class LimitsPanelSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema input, SchemaFilterContext context)
    {
        if (input is not OpenApiSchema schema || schema.Properties is null) return;
        if (context.Type == typeof(LimitsPanelSummaryResponse))
            schema.Required = schema.Properties.Keys.ToHashSet();
        else if (context.Type == typeof(LimitsPanelResponse))
            (schema.Required ??= new HashSet<string>()).Add("summary");
    }
}
