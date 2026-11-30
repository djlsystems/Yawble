using System.Text.Json.Nodes;

namespace Yawble.Core.Ipc;

/// <summary>
/// One parameter of a tool: its name, its JSON schema, and whether a call must give it. A tuple of name, type,
/// description and required converts to one on its own, so a tool's parameters are written as tuples.
/// <para>A parameter's schema becomes part of the one definition it is given to: each definition gets its own.</para>
/// </summary>
public sealed record ToolParam(string Name, JsonObject Schema, bool Required)
{
    public static implicit operator ToolParam((string Name, string Type, string Description, bool Required) p) =>
        Of(p.Name, p.Type, p.Description, p.Required);

    /// <summary>A parameter of one JSON type.</summary>
    public static ToolParam Of(string name, string type, string description, bool required) =>
        new(name, new JsonObject { ["type"] = type, ["description"] = description }, required);

    /// <summary>An optional parameter that takes a value of any type.</summary>
    public static ToolParam Any(string name, string description) => new(name, new JsonObject { ["description"] = description }, false);

    /// <summary>A parameter that is a list of texts.</summary>
    public static ToolParam Strings(string name, string description, bool required) =>
        new(name, new JsonObject { ["type"] = "array", ["description"] = description, ["items"] = new JsonObject { ["type"] = "string" } }, required);
}

/// <summary>
/// Builds a tool's definition as an MCP client lists it: name, description, and an input schema that is an object
/// of the given parameters, names the required ones in the order given, and takes no other property.
/// </summary>
public static class ToolDefinition
{
    public static JsonObject Tool(string name, string description, params ToolParam[] parameters)
    {
        var properties = new JsonObject();
        foreach (var p in parameters) properties[p.Name] = p.Schema;
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(parameters.Where(p => p.Required).Select(p => (JsonNode)JsonValue.Create(p.Name)!).ToArray()),
                ["additionalProperties"] = false,
            },
        };
    }
}
