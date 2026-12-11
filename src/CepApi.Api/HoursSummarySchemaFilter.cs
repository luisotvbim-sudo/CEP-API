using CepApi.Application;
using CepApi.Domain;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace CepApi.Api;

public sealed class HoursSummarySchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema input, SchemaFilterContext context)
    {
        var type = context.Type;
        if (type == typeof(TimeAnalysisResponse) && input is OpenApiSchema analysis && analysis.Properties is not null)
        {
            analysis.Properties["percentageAssessment"] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object | JsonSchemaType.Null,
                AllOf = [analysis.Properties["percentageAssessment"]]
            };
            return;
        }
        if (type != typeof(HoursSummaryResponse) && type != typeof(HoursPersonResponse) &&
            type != typeof(HoursTeamMemberResponse) && type != typeof(HoursTeamResponse) &&
            type != typeof(HoursTotals) && type != typeof(HoursTeamSummaryResponse) &&
            type != typeof(HoursPanelResponse) && type != typeof(HoursPanelPerson) &&
            type != typeof(HoursPanelDay) && type != typeof(HoursPercentage) &&
            type != typeof(HoursPanelPreview) && type != typeof(HoursPanelRecipient) &&
            type != typeof(HoursPanelSent) && type != typeof(HoursPanelNoticeRequest) &&
            type != typeof(HoursPanelAssessment) && type != typeof(HoursPanelExclusion)) return;
        if (input is not OpenApiSchema schema || schema.Properties is null) return;
        schema.Required = schema.Properties.Keys.ToHashSet();
        foreach (var pair in schema.Properties)
        {
            if (pair.Value is not OpenApiSchema property ||
                type == typeof(HoursPanelNoticeRequest) && pair.Key == "day") continue;
            if (property.Type is { } flags && (flags.HasFlag(JsonSchemaType.Array) || flags.HasFlag(JsonSchemaType.String)))
                property.Type = flags & ~JsonSchemaType.Null;
        }
    }
}
