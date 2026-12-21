using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace WhisperAPIHandler.Api.Swagger;

public sealed class RawAudioOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var path = context.ApiDescription.RelativePath;
        if (context.ApiDescription.HttpMethod != "POST" || path is not ("api/transcriptions" or "api/transcriptions/timestamps"))
        {
            return;
        }

        var withTimestamps = path == "api/transcriptions/timestamps";
        operation.Summary = withTimestamps ? "Transcribe an audio file with segment and word timestamps" : "Transcribe an audio file";
        operation.Description = withTimestamps
            ? "Upload a WAV or Ogg/Opus recording as the raw request body. Returns segments with start/end times in seconds from the audio start."
            : "Upload a WAV or Ogg/Opus recording as the raw request body.";
        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["audio/ogg"] = new() { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" } },
                ["audio/wav"] = new() { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" } },
                ["application/octet-stream"] = new() { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" } }
            }
        };

        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = "language",
            In = ParameterLocation.Query,
            Required = false,
            Description = "Recognition language: auto, ru, or en.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
        });

        if (withTimestamps)
        {
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = "words",
                In = ParameterLocation.Query,
                Required = false,
                Description = "Include word-level timestamps in each segment. Default: false.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.Boolean }
            });
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = "vad",
                In = ParameterLocation.Query,
                Required = false,
                Description = "Drop segments that voice activity detection does not mark as speech. Default: true.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.Boolean }
            });
        }
    }
}
