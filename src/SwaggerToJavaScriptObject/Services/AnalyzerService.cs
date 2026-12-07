using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;
using RamlToOpenApiConverter;
using SwaggerToJavaScriptObject.Models;

namespace SwaggerToJavaScriptObject.Services;

public class AnalyzerService
{
    public async Task<AnalyzeResult> AnalyzeAsync(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new AnalyzeResult { Error = "Please enter a full Swagger/OpenAPI JSON document or a RAML or YAML document." };
        }

        var inputTrimmed = input.TrimStart();
        string openApiJson;
        if (inputTrimmed.StartsWith('{'))
        {
            openApiJson = input;
        }
        else if (inputTrimmed.StartsWith("#%RAML") && !TryConvertRamlToOpenApiJson(input, out openApiJson))
        {
            return new AnalyzeResult { Error = "Error converting input to OpenAPI JSON. Ensure you provided valid RAML." };
        }

        var (Success, OpenApiJson, Error) = await TryConvertYamlToOpenApiAsync(inputTrimmed);
        if (!Success)
        {
            return new AnalyzeResult { Error = $"Error converting input to OpenAPI JSON. Ensure you provided valid YAML. Error(s): {Error}" };
        }

        openApiJson = OpenApiJson;

        try
        {
            using var doc = JsonDocument.Parse(openApiJson);
            var root = doc.RootElement;
            var types = new List<TypeDefinition>();

            // Swagger 2.0: definitions
            if (root.TryGetProperty("definitions", out var definitions))
            {
                foreach (var prop in definitions.EnumerateObject())
                {
                    types.Add(new TypeDefinition { Name = prop.Name });
                }
            }
            // OpenAPI 3.0: components.schemas
            else if (root.TryGetProperty("components", out var components) &&
                     components.TryGetProperty("schemas", out var schemas))
            {
                foreach (var prop in schemas.EnumerateObject())
                {
                    types.Add(new TypeDefinition { Name = prop.Name });
                }
            }
            else
            {
                return new AnalyzeResult
                {
                    Error = "No definitions found. Make sure the document has a 'definitions' section (Swagger 2.0) or 'components.schemas' section (OpenAPI 3.0)."
                };
            }

            // Extract inline path response schemas and inject into the named schemas section
            var (modifiedJson, pathTypeNames) = InjectPathResponseSchemas(openApiJson);
            openApiJson = modifiedJson;
            types.AddRange(pathTypeNames.Select(n => new TypeDefinition { Name = n }));

            return new AnalyzeResult
            {
                Types = [.. types.OrderBy(t => t.Name)],
                OpenApiJson = openApiJson
            };
        }
        catch (JsonException ex)
        {
            return new AnalyzeResult { Error = $"Invalid JSON: {ex.Message}" };
        }
        catch (Exception ex)
        {
            return new AnalyzeResult { Error = $"Error analyzing document: {ex.Message}" };
        }
    }

    private static (string ModifiedJson, List<string> AddedTypeNames) InjectPathResponseSchemas(string openApiJson)
    {
        var root = JsonNode.Parse(openApiJson)!.AsObject();
        var addedNames = new List<string>();

        if (root["paths"] is not JsonObject paths)
        {
            return (openApiJson, addedNames);
        }

        // Ensure components/schemas node exists
        if (root["components"] is not JsonObject components)
        {
            components = new JsonObject();
            root["components"] = components;
        }

        if (components["schemas"] is not JsonObject schemas)
        {
            schemas = new JsonObject();
            components["schemas"] = schemas;
        }

        foreach (var pathEntry in paths)
        {
            if (pathEntry.Value is not JsonObject pathItem)
            {
                continue;
            }

            // Build type-name prefix: "/pet/findByStatus" -> "pet_findByStatus"
            var pathName = pathEntry.Key
                .TrimStart('/')
                .Replace('/', '_')
                .Replace("{", string.Empty)
                .Replace("}", string.Empty);

            foreach (var methodEntry in pathItem)
            {
                if (methodEntry.Value is not JsonObject operation)
                {
                    continue;
                }

                if (operation["responses"] is not JsonObject responses)
                {
                    continue;
                }

                foreach (var responseEntry in responses)
                {
                    if (responseEntry.Key == "default")
                    {
                        continue;
                    }

                    if (responseEntry.Value is not JsonObject response)
                    {
                        continue;
                    }

                    if (response["content"] is not JsonObject content)
                    {
                        continue;
                    }

                    if (content["application/json"] is not JsonObject jsonContent)
                    {
                        continue;
                    }

                    if (jsonContent["schema"] is not JsonObject schema)
                    {
                        continue;
                    }

                    // Skip pure $ref schemas — already covered by named schemas
                    if (schema.ContainsKey("$ref"))
                    {
                        continue;
                    }

                    var typeName = $"{pathName}_{responseEntry.Key}";

                    // Skip if already present (e.g. multiple methods sharing the same path+status)
                    if (schemas.ContainsKey(typeName))
                    {
                        continue;
                    }

                    // Clone the schema node (JsonNode cannot have two parents)
                    schemas[typeName] = JsonNode.Parse(schema.ToJsonString());
                    addedNames.Add(typeName);
                }
            }
        }

        if (addedNames.Count == 0)
        {
            return (openApiJson, addedNames);
        }

        return (root.ToJsonString(), addedNames);
    }

    private static bool TryConvertRamlToOpenApiJson(string input, out string openApiJson)
    {
        var tempFilePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.raml");

        try
        {
            File.WriteAllText(tempFilePath, input);
            openApiJson = new RamlConverter().Convert(tempFilePath, OpenApiSpecVersion.OpenApi3_2);
            return true;
        }
        catch (Exception)
        {
            openApiJson = string.Empty;
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempFilePath))
                {
                    File.Delete(tempFilePath);
                }
            }
            catch
            {
                // Ignore cleanup failures (e.g., file locked by converter)
            }
        }
    }

    private static async Task<(bool Success, string OpenApiJson, string? Error)> TryConvertYamlToOpenApiAsync(string input)
    {
        var settings = new OpenApiReaderSettings();
        settings.AddYamlReader();

        try
        {
            using var stream = new MemoryStream(Encoding.Default.GetBytes(input));
            var (document, diagnostic) = await OpenApiDocument.LoadAsync(stream, settings: settings);

            if (document == null)
            {
                return (false, string.Empty, "document is null");
            }

            if (diagnostic?.Errors.Count > 0)
            {
                return (false, string.Empty, string.Join(", ", diagnostic.Errors.Select(e => e.Message)));
            }

            return (true, await document.SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_2), null);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }
    }
}