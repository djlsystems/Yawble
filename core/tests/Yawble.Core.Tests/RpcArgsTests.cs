using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Ipc;

namespace Yawble.Core.Tests;

/// <summary>
/// The reader of a call's arguments: what each read answers for an argument that is there, absent, null, of another
/// type, empty, or out of range, and the one error a required read throws.
/// </summary>
public sealed class RpcArgsTests
{
    /// <summary>Arguments as the window sends them: parsed from JSON text.</summary>
    private static RpcArgs Parsed(string json, ArgErrors? errors = null) => new(JsonNode.Parse(json), errors);

    private static RpcException Refused(Action read) => Assert.Throws<RpcException>(read);

    private static void RefusedWith(string message, Action read)
    {
        var e = Refused(read);
        Assert.Equal("bad_params", e.Code);
        Assert.Equal(message, e.Message);
    }

    [Fact]
    public void No_arguments_read_as_absent_everywhere()
    {
        foreach (var a in new[] { new RpcArgs(null), default, new RpcArgs(JsonNode.Parse("[1]")), new RpcArgs(JsonValue.Create("x")), (JsonObject?)null })
        {
            Assert.Null(a.Object);
            Assert.Null(a["x"]);
            Assert.False(a.Has("x"));
            Assert.Null(a.OptStr("x"));
            Assert.Null(a.OptFilled("x"));
            Assert.Null(a.OptText("x"));
            Assert.Null(a.OptOneOf("x", ["a"]));
            Assert.Null(a.OptLong("x"));
            Assert.Null(a.OptInt("x"));
            Assert.Null(a.OptBool("x"));
            Assert.False(a.Flag("x"));
            Assert.Empty(a.Strings("x"));
            Assert.Empty(a.Longs("x"));
            Assert.Null(a.OptObj("x"));
            Assert.Null(a.Sub("x").Object);
            Assert.Empty(a.Subs("x"));
            RefusedWith("x is required", () => a.Str("x"));
        }
    }

    [Fact]
    public void An_object_converts_to_a_reader_on_its_own()
    {
        static string Name(RpcArgs a) => a.Str("name");

        Assert.Equal("Ann", Name(new JsonObject { ["name"] = "Ann" }));
    }

    [Fact]
    public void Has_and_the_indexer_see_a_value_and_not_a_null()
    {
        var a = Parsed("""{ "a": 0, "b": null, "c": "" }""");

        Assert.True(a.Has("a"));
        Assert.False(a.Has("b"));
        Assert.True(a.Has("c"));
        Assert.False(a.Has("d"));
        Assert.Equal(0, a["a"]!.GetValue<int>());
        Assert.Null(a["b"]);
    }

    [Fact]
    public void Str_is_the_text_as_it_came_the_empty_text_included()
    {
        var a = Parsed("""{ "name": " Ann ", "empty": "", "nothing": null, "number": 3, "flag": true, "list": ["x"], "object": {} }""");

        Assert.Equal(" Ann ", a.Str("name"));
        Assert.Equal("", a.Str("empty"));
        Assert.Equal("", a.OptStr("empty"));
        foreach (var key in new[] { "missing", "nothing", "number", "flag", "list", "object" })
        {
            Assert.Null(a.OptStr(key));
            RefusedWith($"{key} is required", () => a.Str(key));
        }
    }

    [Fact]
    public void Filled_counts_the_empty_text_as_absent_and_keeps_spaces()
    {
        var a = Parsed("""{ "name": " Ann ", "empty": "", "spaces": "  ", "number": 3 }""");

        Assert.Equal(" Ann ", a.Filled("name"));
        Assert.Equal("  ", a.Filled("spaces"));
        Assert.Null(a.OptFilled("empty"));
        Assert.Null(a.OptFilled("number"));
        RefusedWith("empty is required", () => a.Filled("empty"));
        RefusedWith("missing is required", () => a.Filled("missing"));
    }

    [Fact]
    public void Text_counts_spaces_as_absent_and_cuts_the_spaces_around()
    {
        var a = Parsed("""{ "name": " Ann ", "empty": "", "spaces": " \t ", "number": 3 }""");

        Assert.Equal("Ann", a.Text("name"));
        Assert.Equal("Ann", a.OptText("name"));
        Assert.Equal(" Ann ", a.Text("name", trim: false));
        Assert.Equal(" Ann ", a.OptText("name", trim: false));
        foreach (var key in new[] { "empty", "spaces", "number", "missing" })
        {
            Assert.Null(a.OptText(key));
            Assert.Null(a.OptText(key, trim: false));
            RefusedWith($"{key} is required", () => a.Text(key));
        }
    }

    [Fact]
    public void OneOf_takes_a_word_of_the_set_and_refuses_any_other_text()
    {
        string[] lanes = ["todo", "doing", "done"];
        var a = Parsed("""{ "lane": "doing", "other": "Doing", "empty": "", "number": 2 }""");

        Assert.Equal("doing", a.OneOf("lane", lanes));
        Assert.Equal("doing", a.OptOneOf("lane", lanes));
        RefusedWith("other must be one of: todo, doing, done", () => a.OneOf("other", lanes));
        RefusedWith("other must be one of: todo, doing, done", () => a.OptOneOf("other", lanes));
        RefusedWith("empty must be one of: todo, doing, done", () => a.OptOneOf("empty", lanes));
        RefusedWith("say a lane", () => a.OptOneOf("other", lanes, "say a lane"));
        Assert.Null(a.OptOneOf("missing", lanes));
        Assert.Null(a.OptOneOf("number", lanes));
        RefusedWith("missing is required", () => a.OneOf("missing", lanes));
        RefusedWith("number is required", () => a.OneOf("number", lanes));
    }

    [Fact]
    public void Long_takes_a_whole_number_parsed_from_json()
    {
        var a = Parsed("""
            { "small": 7, "negative": -7, "zero": 0, "large": 9007199254740993, "most": 9223372036854775807, "wholeFraction": 3.0, "exponent": 1e3,
              "fraction": 3.5, "huge": 1e30, "beyond": 9223372036854775808, "text": "12", "empty": "", "flag": true, "nothing": null, "list": [1] }
            """);

        Assert.Equal(7, a.Long("small"));
        Assert.Equal(-7, a.Long("negative"));
        Assert.Equal(0, a.Long("zero"));
        Assert.Equal(9007199254740993, a.Long("large"));
        Assert.Equal(long.MaxValue, a.Long("most"));
        Assert.Equal(3, a.Long("wholeFraction"));
        Assert.Equal(1000, a.Long("exponent"));
        foreach (var key in new[] { "fraction", "huge", "beyond", "text", "empty", "flag", "nothing", "list", "missing" })
        {
            Assert.Null(a.OptLong(key));
            RefusedWith($"{key} must be a number", () => a.Long(key));
        }
    }

    [Fact]
    public void Long_takes_a_number_built_in_memory_whatever_its_type()
    {
        var a = new RpcArgs(new JsonObject { ["int"] = 5, ["long"] = 6L, ["double"] = 7.0, ["fraction"] = 7.5, ["short"] = (short)8 });

        Assert.Equal(5, a.Long("int"));
        Assert.Equal(6, a.Long("long"));
        Assert.Equal(7, a.Long("double"));
        Assert.Null(a.OptLong("fraction"));
        Assert.Null(a.OptLong("short"));
    }

    [Fact]
    public void Long_from_text_also_takes_text_that_reads_as_a_whole_number()
    {
        var a = Parsed("""{ "id": "12", "negative": "-3", "padded": " 4 ", "number": 5, "word": "twelve", "fraction": "1.5", "empty": "", "grouped": "1,000" }""");

        Assert.Equal(12, a.Long("id", fromText: true));
        Assert.Equal(-3, a.OptLong("negative", fromText: true));
        Assert.Equal(4, a.OptLong("padded", fromText: true));
        Assert.Equal(5, a.OptLong("number", fromText: true));
        foreach (var key in new[] { "word", "fraction", "empty", "grouped", "missing" })
        {
            Assert.Null(a.OptLong(key, fromText: true));
            RefusedWith($"{key} must be a number", () => a.Long(key, fromText: true));
        }
    }

    [Fact]
    public void Int_refuses_a_number_outside_its_range()
    {
        var a = Parsed("""{ "days": 30, "none": 0, "many": 366, "below": -1, "beyondInt": 3000000000, "fraction": 1.5, "text": "3" }""");

        Assert.Equal(30, a.Int("days", 1, 365));
        Assert.Equal(30, a.OptInt("days", 1, 365));
        Assert.Equal(366, a.Int("many"));
        Assert.Equal(-1, a.Int("below"));
        RefusedWith("none must be from 1 to 365", () => a.Int("none", 1, 365));
        RefusedWith("many must be from 1 to 365", () => a.OptInt("many", 1, 365));
        RefusedWith("below must be from 0 to 2147483647", () => a.Int("below", min: 0));
        RefusedWith("beyondInt must be from -2147483648 to 2147483647", () => a.Int("beyondInt"));
        RefusedWith("beyondInt must be from -2147483648 to 2147483647", () => a.OptInt("beyondInt"));
        RefusedWith("days: 1 to 7", () => a.Int("days", 1, 7, "days: 1 to 7"));
        foreach (var key in new[] { "fraction", "text", "missing" })
        {
            Assert.Null(a.OptInt(key, 1, 365));
            RefusedWith($"{key} must be a number", () => a.Int(key, 1, 365));
        }
    }

    [Fact]
    public void Bool_takes_true_and_false_only()
    {
        var a = Parsed("""{ "on": true, "off": false, "text": "true", "number": 1, "nothing": null }""");

        Assert.True(a.Bool("on"));
        Assert.False(a.Bool("off"));
        Assert.True(a.OptBool("on"));
        Assert.False(a.OptBool("off"));
        Assert.True(a.Flag("on"));
        Assert.False(a.Flag("off"));
        foreach (var key in new[] { "text", "number", "nothing", "missing" })
        {
            Assert.Null(a.OptBool(key));
            Assert.False(a.Flag(key));
            RefusedWith($"{key} must be true or false", () => a.Bool(key));
        }
        RefusedWith("say on or off", () => a.Bool("text", "say on or off"));
    }

    [Fact]
    public void Strings_is_the_list_as_it_came_and_refuses_an_item_that_is_not_text()
    {
        var a = Parsed("""{ "names": ["b", "", " a "], "none": [], "mixed": ["a", 1], "holes": ["a", null], "text": "a", "nothing": null }""");

        Assert.Equal(["b", "", " a "], a.Strings("names"));
        Assert.Empty(a.Strings("none"));
        Assert.Empty(a.Strings("text"));
        Assert.Empty(a.Strings("nothing"));
        Assert.Empty(a.Strings("missing"));
        RefusedWith("mixed must be a list of texts", () => a.Strings("mixed"));
        RefusedWith("holes must be a list of texts", () => a.Strings("holes"));
        RefusedWith("names only", () => a.Strings("mixed", "names only"));
    }

    [Fact]
    public void Longs_is_the_list_as_it_came_and_refuses_an_item_that_is_not_a_whole_number()
    {
        var a = Parsed("""{ "ids": [3, 1, 2.0], "none": [], "mixed": [1, "2"], "fractions": [1.5], "number": 4 }""");

        Assert.Equal([3L, 1L, 2L], a.Longs("ids"));
        Assert.Empty(a.Longs("none"));
        Assert.Empty(a.Longs("number"));
        Assert.Empty(a.Longs("missing"));
        RefusedWith("mixed must be a list of numbers", () => a.Longs("mixed"));
        RefusedWith("fractions must be a list of numbers", () => a.Longs("fractions"));
        RefusedWith("ids only", () => a.Longs("mixed", "ids only"));
    }

    [Fact]
    public void Obj_and_Sub_read_an_object_inside_the_arguments()
    {
        var a = Parsed("""{ "manager": { "name": "Ann", "cli": 3 }, "text": "x", "list": [{ "name": "Bo" }, 4, null, { "name": "Cy" }] }""");

        Assert.Equal("Ann", a.Obj("manager")["name"]!.GetValue<string>());
        Assert.Equal("Ann", a.Sub("manager").Str("name"));
        RefusedWith("cli is required", () => a.Sub("manager").Str("cli"));
        Assert.Null(a.OptObj("text"));
        Assert.Null(a.OptObj("missing"));
        Assert.Null(a.Sub("text").OptStr("name"));
        RefusedWith("text is required", () => a.Obj("text"));
        RefusedWith("missing is required", () => a.Obj("missing"));
        RefusedWith("who manages?", () => a.Obj("missing", "who manages?"));
        Assert.Equal(["Bo", "Cy"], a.Subs("list").Select(m => m.Str("name")));
        Assert.Empty(a.Subs("manager"));
    }

    [Fact]
    public void A_readers_own_errors_set_the_code_and_the_words_and_reach_the_objects_inside()
    {
        var errors = new ArgErrors("invalid_params", "'{0}' is needed", "'{0}' is a card's number");
        var a = Parsed("""{ "inner": { "x": 1 }, "list": [{}] }""", errors);

        void Is(string message, Action read)
        {
            var e = Refused(read);
            Assert.Equal("invalid_params", e.Code);
            Assert.Equal(message, e.Message);
        }

        Is("'name' is needed", () => a.Str("name"));
        Is("'name' is needed", () => a.Filled("name"));
        Is("'name' is needed", () => a.Text("name"));
        Is("'name' is needed", () => a.OneOf("name", ["a"]));
        Is("'name' is needed", () => a.Obj("name"));
        Is("'card' is a card's number", () => a.Long("card"));
        Is("'card' is a card's number", () => a.Int("card"));
        Is("on must be true or false", () => a.Bool("on"));
        Is("'name' is needed", () => a.Sub("inner").Str("name"));
        Is("'name' is needed", () => a.Subs("list").Single().Str("name"));
        Is("say who", () => a.Str("name", "say who"));
        Is("say which", () => a.Long("card", message: "say which"));
        Is("not like that", () => throw a.Bad("not like that"));
    }

    [Fact]
    public void The_standard_errors_are_bad_params()
    {
        Assert.Equal("bad_params", ArgErrors.BadParams);
        Assert.Equal("bad_params", ArgErrors.Standard.Code);
        Assert.Equal("bad_params", Assert.IsType<RpcException>(new RpcArgs(null).Bad("x")).Code);
    }

    [Fact]
    public void A_tools_errors_are_argument_exceptions_with_the_name_in_quotes()
    {
        var a = Parsed("""{ "blank": "  ", "inner": {}, "list": [{}], "big": 5000000000, "items": [1] }""", ArgErrors.Tool);

        void Is(string message, Action read)
        {
            var e = Assert.Throws<ArgumentException>(read);
            Assert.Equal(message, e.Message);
            Assert.Null(e.ParamName);
        }

        Is("'name' is required", () => a.Str("name"));
        Is("'name' is required", () => a.Filled("name"));
        Is("'blank' is required", () => a.Text("blank"));
        Is("'blank' is required", () => a.Text("blank", trim: false));
        Is("'name' is required", () => a.OneOf("name", ["a"]));
        Is("'name' is required", () => a.Obj("name"));
        Is("'card' must be a number", () => a.Long("card"));
        Is("'card' must be a number", () => a.Int("card"));
        Is("big must be from 0 to 9", () => a.OptInt("big", 0, 9));
        Is("blank must be one of: a, b", () => a.OptOneOf("blank", ["a", "b"]));
        Is("on must be true or false", () => a.Bool("on"));
        Is("items must be a list of texts", () => a.Strings("items"));
        Is("'name' is required", () => a.Sub("inner").Str("name"));
        Is("'name' is required", () => a.Subs("list").Single().Str("name"));
        Is("say who", () => a.Str("name", "say who"));
        Is("not like that", () => throw a.Bad("not like that"));
        Assert.Null(a.OptText("blank"));
        Assert.Null(a.OptLong("card"));
    }

    [Fact]
    public void True_or_false_given_as_text_counts_only_when_asked_for()
    {
        var a = Parsed("""{ "yes": "true", "no": "False", "spaced": " TRUE ", "word": "yes", "one": 1, "empty": "", "on": true, "off": false }""");

        Assert.True(a.OptBool("yes", fromText: true));
        Assert.False(a.OptBool("no", fromText: true));
        Assert.True(a.OptBool("spaced", fromText: true));
        Assert.True(a.Flag("yes", fromText: true));
        Assert.False(a.Flag("no", fromText: true));
        Assert.True(a.Bool("spaced", fromText: true));
        Assert.True(a.Bool("on", fromText: true));
        Assert.False(a.OptBool("off", fromText: true));
        foreach (var key in new[] { "word", "one", "empty", "missing" })
        {
            Assert.Null(a.OptBool(key, fromText: true));
            Assert.False(a.Flag(key, fromText: true));
            RefusedWith($"{key} must be true or false", () => a.Bool(key, fromText: true));
        }
        foreach (var key in new[] { "yes", "no", "spaced" })
        {
            Assert.Null(a.OptBool(key));
            Assert.False(a.Flag(key));
            RefusedWith($"{key} must be true or false", () => a.Bool(key));
        }
    }
}
