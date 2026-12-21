using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Concierge;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Tasks;

namespace Yawble.Core.Tests;

/// <summary>
/// The one builder of a tool's definition: the JSON an MCP client lists, key by key and in order, for each kind of
/// parameter, and the definitions of the tool lists that are built through it.
/// </summary>
public sealed class ToolDefinitionTests
{
    [Fact]
    public void A_definition_is_name_description_and_a_closed_object_schema_in_that_order()
    {
        var tool = ToolDefinition.Tool("card_move", "Moves a card.",
            ("card", "integer", "The number of the card.", true),
            ("note", "string", "Why.", false),
            ("column", "string", "Where to.", true));

        Assert.Equal(
            """{"name":"card_move","description":"Moves a card.","inputSchema":{"type":"object","properties":{"card":{"type":"integer","description":"The number of the card."},"note":{"type":"string","description":"Why."},"column":{"type":"string","description":"Where to."}},"required":["card","column"],"additionalProperties":false}}""",
            tool.ToJsonString());
    }

    [Fact]
    public void A_tool_without_parameters_has_empty_properties_and_an_empty_required_list()
    {
        Assert.Equal(
            """{"name":"status","description":"Says how it is.","inputSchema":{"type":"object","properties":{},"required":[],"additionalProperties":false}}""",
            ToolDefinition.Tool("status", "Says how it is.").ToJsonString());
    }

    [Fact]
    public void A_parameter_of_any_type_a_list_of_texts_and_a_schema_of_its_own_are_written_as_given()
    {
        var tool = ToolDefinition.Tool("run", "Runs.",
            ToolParam.Any("input", "Anything."),
            ToolParam.Strings("args", "One per item.", true),
            new ToolParam("kind", new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("a", "b"), ["description"] = "Which." }, true),
            ToolParam.Of("reason", "string", "Why.", false));

        Assert.Equal(
            """{"input":{"description":"Anything."},"args":{"type":"array","description":"One per item.","items":{"type":"string"}},"kind":{"type":"string","enum":["a","b"],"description":"Which."},"reason":{"type":"string","description":"Why."}}""",
            tool["inputSchema"]!["properties"]!.ToJsonString());
        Assert.Equal("""["args","kind"]""", tool["inputSchema"]!["required"]!.ToJsonString());
    }

    [Fact]
    public void Each_call_builds_a_definition_of_its_own()
    {
        var first = McpBusServer.ToolList();
        first[0]!["name"] = "changed";

        Assert.NotEqual("changed", McpBusServer.ToolList()[0]!["name"]!.GetValue<string>());
    }

    /// <summary>Every definition an agent, the Concierge or a companion client lists has exactly the builder's keys, in its order.</summary>
    [Fact]
    public void The_tool_lists_are_definitions_of_the_one_shape()
    {
        JsonNode?[] all =
        [
            .. McpBusServer.ToolList(), .. ConciergeTools.Definitions(withActions: true),
            .. Yawble.Core.Scripts.ScriptCodeTools.Definitions(),
            .. Enum.GetValues<Yawble.Core.Companion.CompanionLevel>().SelectMany(l => Yawble.Core.Companion.CompanionTools.Definitions(l)),
            HostTaskRpc.RequestToolDefinition("program_request", forConcierge: false),
        ];
        Assert.True(all.Length > 100);
        foreach (var node in all)
        {
            var tool = Assert.IsType<JsonObject>(node);
            Assert.Equal(["name", "description", "inputSchema"], tool.Select(kv => kv.Key));
            var schema = Assert.IsType<JsonObject>(tool["inputSchema"]);
            Assert.Equal(["type", "properties", "required", "additionalProperties"], schema.Select(kv => kv.Key));
            Assert.Equal("object", schema["type"]!.GetValue<string>());
            Assert.False(schema["additionalProperties"]!.GetValue<bool>());
            var properties = Assert.IsType<JsonObject>(schema["properties"]);
            Assert.All(Assert.IsType<JsonArray>(schema["required"]), r => Assert.True(properties.ContainsKey(r!.GetValue<string>()), $"{tool["name"]}: {r}"));
        }
    }

    /// <summary>One tool, two audiences: each keeps its own words and its own required parameters.</summary>
    [Fact]
    public void A_program_request_reads_differently_for_a_Manager_and_for_the_Concierge()
    {
        var manager = HostTaskRpc.RequestToolDefinition("program_request", forConcierge: false);
        var concierge = HostTaskRpc.RequestToolDefinition("program_request", forConcierge: true);

        Assert.Equal("""["program","reason"]""", manager["inputSchema"]!["required"]!.ToJsonString());
        Assert.Equal("""["team","program","reason"]""", concierge["inputSchema"]!["required"]!.ToJsonString());
        Assert.Equal(["program", "args", "repo", "folder", "reason", "name", "timeout_s", "secret", "params", "values", "inputs", "reusePassedOf", "maxRunsPerDeliverable", "usualDurationSec", "resultsFile", "printsProgress", "exitCodes"],((JsonObject)manager["inputSchema"]!["properties"]!).Select(kv => kv.Key));
        Assert.Equal("team", ((JsonObject)concierge["inputSchema"]!["properties"]!).First().Key);
        Assert.StartsWith("""{"type":"array","items":{"type":"string"},"description":""", manager["inputSchema"]!["properties"]!["args"]!.ToJsonString());
        Assert.Contains("Only the team's Manager may ask", manager["description"]!.GetValue<string>());
        Assert.Contains("ONLY when the person asked for it", concierge["description"]!.GetValue<string>());
        Assert.StartsWith(HostTaskRpc.RequestToolSays, manager["description"]!.GetValue<string>());
        Assert.StartsWith(HostTaskRpc.RequestToolSays, concierge["description"]!.GetValue<string>());
    }
}
