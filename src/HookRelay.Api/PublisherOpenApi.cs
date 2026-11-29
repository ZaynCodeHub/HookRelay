using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace HookRelay.Api;

internal sealed class PublisherOpenApi : IOperationFilter
{
    internal const string Scheme = "PublisherApiKey";

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.ApiDescription.HttpMethod != "POST" ||
            context.ApiDescription.RelativePath != "api/v1/events")
            return;

        operation.Security =
        [
            new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(Scheme)] = [] }
        ];
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = "Idempotency-Key",
            In = ParameterLocation.Header,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = 120 },
            Description = "Identical requests using the same key return the original acceptance result."
        });
    }
}
