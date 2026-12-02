using System.Text.Json.Nodes;
using Yawble.Core.Integrations;
using Xunit;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// The Azure CLI's built-in rules: the reads that print setting values are refused whatever any rule says, a named list of
/// reads that print none runs, every other list or show asks; and the values az prints under settings, env, secrets and
/// outputs are blanked before the agent or the log sees them. Fakes only: no real az runs.
/// </summary>
public class AzRulesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly CliEntry Az = CliCatalog.Of("az")!;

    private static string[] Args(string line) => line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static CliRule Allow(string pattern, string layer) => new(pattern, Decisions.Allow, layer);

    public static TheoryData<string> Refused() =>
    [
        "webapp config appsettings list --name app -g rg",
        "functionapp config appsettings list --name fn -g rg",
        "webapp config appsettings set --name app -g rg --settings A=B",
        "webapp config show --name app -g rg",
        "functionapp config show --name fn -g rg",
        "webapp config connection-string list --name app -g rg",
        "functionapp config container show --name fn -g rg",
        "webapp connection-string list -g rg",
        "containerapp show --name ca -g rg",
        "containerapp show --name ca -g rg --query properties.configuration.ingress",
        "containerapp list -g rg",
        "containerapp list",
        "deployment group show -g rg -n main",
        "deployment group list -g rg",
        "deployment sub show -n main",
        "deployment sub list",
        "deployment mg show --management-group-id m -n main",
        "deployment tenant list",
        "deployment show -n main",
        "deployment list",
        "deployment operation group list -g rg -n main",
        "containerapp env list",
        "containerapp env list -g rg",
        "containerapp secret list -n ca -g rg",
        "containerapp secret show -n ca -g rg --secret-name s",
        "keyvault secret show --vault-name v -n s",
        "keyvault secret list --vault-name v",
        "staticwebapp secrets list -n s",
    ];

    [Theory, MemberData(nameof(Refused))]
    public void ReadsThatPrintValues_AreRefused_AlsoWhenARuleAllowsThem(string line)
    {
        foreach (var (team, global) in new (CliRule[], CliRule[])[] { ([], []), ([Allow("*", "team")], [Allow("*", "global")]), ([Allow(line, "team")], []) })
        {
            var (decision, rule) = CliRules.Decide(Args(line), Az, team, global);
            Assert.Equal(Decisions.Deny, decision);
            Assert.Equal("floor", rule!.Layer);
        }
    }

    [Theory]
    [InlineData("--only-show-errors containerapp show -n x -g y")]
    [InlineData("--output json deployment group show -g rg -n main")]
    public void AGlobalOptionBeforeTheCommand_DoesNotSlipPastAFloor(string line)
    {
        var (decision, rule) = CliRules.Decide(Args(line), Az, [Allow("*", "team")], []);
        Assert.Equal(Decisions.Deny, decision);
        Assert.Equal("floor", rule!.Layer);
    }

    [Theory, MemberData(nameof(Refused))]
    public void EveryFloor_HoldsWithLeadingGlobalOptions(string line)
    {
        foreach (var prefix in new[] { "--only-show-errors", "-o json", "--output json", "--output=json", "--query name", "--subscription s", "--verbose --only-show-errors -o tsv",
                     "--", "--only-show-errors --", "-o json --", "-- --only-show-errors", "-- -o json" })
            Assert.Equal(Decisions.Deny, CliRules.Decide(Args(prefix + " " + line), Az, [Allow("*", "team")], []).Decision);
    }

    // az parses with argparse, which takes a "--" before the command and runs it: for az a "--" is skipped like an option.
    [Theory]
    [InlineData("-- containerapp show -n x -g y")]
    [InlineData("--only-show-errors -- containerapp show -n x -g y")]
    [InlineData("-- containerapp list")]
    [InlineData("-- deployment group show -g rg -n m")]
    [InlineData("-o json -- deployment show")]
    [InlineData("-- login")]
    public void ADoubleDashBeforeTheCommand_DoesNotSlipPastAFloor(string line)
    {
        var (decision, rule) = CliRules.Decide(Args(line), Az, [Allow("*", "team")], []);
        Assert.Equal(Decisions.Deny, decision);
        Assert.Equal("floor", rule!.Layer);
    }

    [Theory]
    [InlineData("--debug group list")]
    [InlineData("group list --debug")]
    [InlineData("vm show -n v -g rg --debug -o json")]
    public void Debug_IsRefusedAnywhere_ItsResponseBodiesAreNotJson(string line)
    {
        var (decision, rule) = CliRules.Decide(Args(line), Az, [Allow("*", "team")], []);
        Assert.Equal(Decisions.Deny, decision);
        Assert.Equal("*--debug*", rule!.Pattern);
    }

    [Fact]
    public void ALeadingOption_BeforeANamedRead_StillDoesNotRefuseIt() =>
        Assert.NotEqual(Decisions.Deny, CliRules.Decide(Args("--only-show-errors group list"), Az, [], []).Decision);

    [Theory]
    [InlineData("group list")]
    [InlineData("group list --query [].name -o tsv")]
    [InlineData("group show -n rg")]
    [InlineData("resource list -g rg")]
    [InlineData("acr list -o table")]
    [InlineData("acr repository list -n reg")]
    [InlineData("account show")]
    [InlineData("account list --all")]
    [InlineData("version")]
    [InlineData("containerapp logs show -n ca -g rg --tail 50")]
    public void NamedReads_Run(string line) => Assert.Equal(Decisions.Allow, CliRules.Decide(Args(line), Az, [], []).Decision);

    [Theory]
    [InlineData("vm show -n v -g rg")]
    [InlineData("vm list")]
    [InlineData("webapp show -n app -g rg")]
    [InlineData("webapp list")]
    [InlineData("functionapp list -g rg")]
    [InlineData("storage account show -n s")]
    [InlineData("resource show --ids /subscriptions/x/resourceGroups/rg/providers/Microsoft.App/containerApps/ca")]
    [InlineData("containerapp revision list -n ca -g rg")]
    [InlineData("containerapp revision show -n ca -g rg --revision r")]
    [InlineData("appconfig kv list -n cfg")]
    [InlineData("storage account update -n s")]
    public void OtherReadsAndChanges_Ask(string line) => Assert.Equal(Decisions.Ask, CliRules.Decide(Args(line), Az, [], []).Decision);

    [Theory]
    [InlineData("group delete -n rg --yes")]
    [InlineData("vm delete -n v -g rg")]
    public void Deletes_AreOff(string line)
    {
        var (decision, rule) = CliRules.Decide(Args(line), Az, [], []);
        Assert.Equal(Decisions.Deny, decision);
        Assert.Equal("preset", rule!.Layer);
    }

    [Fact]
    public void TheBuiltInPullRequestRows_AreKept()
    {
        Assert.Equal(Decisions.Allow, CliRules.Decide(["pr_status"], Az, [], []).Decision);
        Assert.Equal(Decisions.Ask, CliRules.Decide(["pr_open"], Az, [], []).Decision);
        // and what pr_status runs passes the floors
        Assert.NotEqual("floor", CliRules.Decide(Args("repos pr list --source-branch team/alpha --status all --top 5 --detect true --output json"), Az, [], []).Rule?.Layer);
    }

    [Fact]
    public void Discover_ClassifiesTheFloorsLocked_TheNamedReadsReadOnly_AndOtherReadsNotReadOnly()
    {
        foreach (var path in new[] { "webapp config appsettings list", "webapp config show", "containerapp show", "containerapp list", "deployment group show", "containerapp env list" })
        {
            var cls = CommandClassifier.Classify("az", Az, path, false);
            Assert.Equal((CommandClass.Credential, ClassSource.Floor), (cls.Class, cls.Source));
        }
        Assert.Equal((CommandClass.ReadOnly, ClassSource.Preset), Pair(CommandClassifier.Classify("az", Az, "group list", false)));
        Assert.NotEqual(CommandClass.ReadOnly, CommandClassifier.Classify("az", Az, "vm show", false).Class);

        static (string, string) Pair(Classification c) => (c.Class, c.Source);
    }

    [Fact]
    public async Task ARowStoredUnderTheOldPreset_TakesTheBuiltInRulesAsTheyAreNow()
    {
        using var rig = new DiscoverRig();
        var o = await rig.Svc.DiscoverAsync("az", new DiscoverOptions { Runner = new FixtureCli("az/2.57").Runner, Version = "azure-cli 2.57.0", Walk = new() { Parallelism = 4, CallTimeout = TimeSpan.FromSeconds(2) } }, null, Ct);
        Assert.Null(o.Error);
        // rows as a walk under the old preset ("* list*" and "* show*" allowed) stored them
        var store = new DiscoverStore(rig.Db.ConnectionString, TimeProvider.System);
        var id = rig.Scalar("SELECT id FROM integrations WHERE name = 'az'");
        var old = new Classification(CommandClass.ReadOnly, ClassSource.Preset, "from the built-in rules of az: \"* list*\" is allow");
        store.UpsertRow(id, "webapp config appsettings list", "webapp config appsettings", "", old, RowOrigin.Found);
        store.UpsertRow(id, "vm show", "vm", "", old, RowOrigin.Found);

        var nodes = rig.Svc.GetChecklist("az", null).Nodes.ToDictionary(n => n.Path);
        Assert.Equal("locked", nodes["webapp config appsettings list"].State);
        Assert.False(nodes["webapp config appsettings list"].Ticked);
        Assert.Equal(RowStates.Never, nodes["webapp config appsettings list"].Effective);
        Assert.False(nodes["vm show"].Ticked);
        Assert.Equal(Decisions.Ask, nodes["vm show"].Effective);
        // saving what the list shows ticked goes through (a stale read-only class would have made the save refuse the floored row)
        rig.Svc.SaveChecklist("az", null, nodes.Values.Where(n => n.Ticked && !n.HasChildren).Select(n => n.Path).ToList());
    }

    // ------------------------------------------------------------------ the values az prints

    private static JsonNode Parse(string text) => JsonNode.Parse(text)!;

    [Fact]
    public void AppSettings_AsAnArrayOfNameValue_KeepNames_AndBlankValues()
    {
        const string text = """
            [
              { "name": "DB_PASSWORD", "slotSetting": false, "value": "hunter2" },
              { "name": "PORT", "slotSetting": false, "value": "8080" }
            ]
            """;
        // az prints the array alone; under a key (as a resource's siteConfig does) it is the same
        var wrapped = "{ \"properties\": { \"appSettings\": " + text + " } }";
        var json = Parse(CliRunner.RedactValues(wrapped));
        var list = json["properties"]!["appSettings"]!.AsArray();
        Assert.Equal(["DB_PASSWORD", "PORT"], list.Select(x => x!["name"]!.GetValue<string>()));
        Assert.All(list, x => Assert.Equal("[redacted]", x!["value"]!.GetValue<string>()));
        Assert.DoesNotContain("hunter2", CliRunner.RedactValues(wrapped));
    }

    [Fact]
    public void AppSettings_AsAMap_KeepKeys_AndBlankValues()
    {
        var json = Parse(CliRunner.RedactValues("""{ "id": "/x/config/appsettings", "name": "appsettings", "properties": {}, "appsettings": { "API_KEY": "abc123", "RETRIES": 3 } }"""));
        Assert.Equal("[redacted]", json["appsettings"]!["API_KEY"]!.GetValue<string>());
        Assert.Equal("[redacted]", json["appsettings"]!["RETRIES"]!.GetValue<string>());
        Assert.Equal("/x/config/appsettings", json["id"]!.GetValue<string>()); // outside the value key: as it was
        Assert.Equal("appsettings", json["name"]!.GetValue<string>());
    }

    [Fact]
    public void ContainerEnv_DeepInATemplate_IsBlanked_SecretRefsAndNamesKept()
    {
        const string text = """
            {
              "name": "ca",
              "properties": {
                "template": {
                  "containers": [
                    {
                      "image": "reg.azurecr.io/app:1",
                      "name": "app",
                      "env": [
                        { "name": "CONN", "value": "Server=db;Password=p4ss" },
                        { "name": "TOKEN", "secretRef": "token-secret" }
                      ]
                    }
                  ]
                },
                "configuration": { "secrets": [ { "name": "token-secret", "value": "s3cr3t" } ] }
              }
            }
            """;
        var output = CliRunner.RedactValues(text);
        var container = Parse(output)["properties"]!["template"]!["containers"]![0]!;
        Assert.Equal("reg.azurecr.io/app:1", container["image"]!.GetValue<string>());
        Assert.Equal("app", container["name"]!.GetValue<string>());
        var env = container["env"]!.AsArray();
        Assert.Equal("CONN", env[0]!["name"]!.GetValue<string>());
        Assert.Equal("[redacted]", env[0]!["value"]!.GetValue<string>());
        Assert.Equal("token-secret", env[1]!["secretRef"]!.GetValue<string>());
        Assert.Equal("[redacted]", Parse(output)["properties"]!["configuration"]!["secrets"]![0]!["value"]!.GetValue<string>());
        Assert.DoesNotContain("p4ss", output);
        Assert.DoesNotContain("s3cr3t", output);
    }

    [Theory]
    [InlineData("{\"appSettings\":{\"Name\":\"S3CRET1\",\"TYPE\":\"S3CRET2\",\"secretRef\":\"S3CRET3\"}}")]
    [InlineData("{\"environmentVariables\":{\"name\":\"S3CRET1\"}}")]
    [InlineData("{\"environmentVariables\":{\"TYPE\":\"S3CRET1\"}}")]
    [InlineData("{\"env\":[{\"name\":\"X\",\"value\":{\"name\":\"S3CRET1\"}}]}")]
    [InlineData("{\"appSettings\":{\"K\":[{\"name\":\"S3CRET1\"}]}}")]
    [InlineData("{\"outputs\":{\"o\":{\"type\":\"S3CRET1\",\"value\":\"S3CRET2\"}}}")]
    public void InAMap_EveryEntryIsBlanked_WhateverItsKey(string json)
    {
        var output = CliRunner.RedactValues(json);
        Assert.DoesNotContain("S3CRET", output);
        Parse(output); // still JSON
    }

    [Fact]
    public void AnArrayOfNameValue_KeepsItsNamesTypesAndSecretRefs()
    {
        var output = CliRunner.RedactValues("""{"env":[{"name":"N1","type":"T1","secretRef":"R1","value":"S3CRET1"}],"appSettings":[{"name":"N2","value":"S3CRET2","slotSetting":false}]}""");
        Assert.DoesNotContain("S3CRET", output);
        var json = Parse(output);
        Assert.Equal("N1", json["env"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("T1", json["env"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("R1", json["env"]![0]!["secretRef"]!.GetValue<string>());
        Assert.Equal("N2", json["appSettings"]![0]!["name"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("\uFEFF{\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    [InlineData("\uFEFF[{\"name\":\"x\",\"properties\":{\"appSettings\":[{\"name\":\"K\",\"value\":\"S3CRET1\"}]}}]")]
    [InlineData("  \uFEFF {\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    public void ABomBeforeTheJson_IsDropped_AndTheValuesBlanked(string text)
    {
        var output = CliRunner.RedactValues(text);
        Assert.DoesNotContain("S3CRET", output);
        Parse(output);
    }

    [Theory]
    [InlineData("{\"x\":NaN,\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    [InlineData("{\"x\":Infinity,\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    [InlineData("{\"a\":1} garbage {\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    [InlineData("[{\"a\":1}]] {\"env\":[{\"name\":\"X\",\"value\":\"S3CRET1\"}]}")]
    public void WhereTheReaderStops_TheRestIsRedacted(string text)
    {
        var output = CliRunner.RedactValues(text);
        Assert.DoesNotContain("S3CRET", output);
        Assert.EndsWith("[redacted]", output);
    }

    [Theory]
    [InlineData("{} \\uFEFF{\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    [InlineData("[] \\uFEFF[{\"env\":[{\"name\":\"X\",\"value\":\"S3CRET1\"}]}]")]
    [InlineData("[[[ NaN {\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    [InlineData("[INFO] x\n{\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    [InlineData("WARNING: x\n{\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    [InlineData("WARNING: [x] y\n[{\"properties\":{\"appSettings\":[{\"name\":\"K\",\"value\":\"S3CRET1\"}]}}]")]
    [InlineData("\f{\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    [InlineData("\v{\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    [InlineData("\u00A0{\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    [InlineData("{} \\uFEFF garbage {\"appSettings\":{\"K\":\"S3CRET1\"}}")]
    public void JsonAfterTextOrBlanksTheReaderRejects_IsStillRedacted(string text)
    {
        var output = CliRunner.RedactValues(text.Replace("\\uFEFF", "\uFEFF"));
        Assert.DoesNotContain("S3CRET", output);
    }

    [Fact]
    public void TextBeforeTheJson_IsKeptAsItIs()
    {
        var output = CliRunner.RedactValues("WARNING: [x] y\n{\"appSettings\":{\"K\":\"S3CRET1\"},\"location\":\"westeurope\"}");
        Assert.StartsWith("WARNING: [x] y\n", output);
        Assert.Equal("westeurope", Parse(output["WARNING: [x] y\n".Length..])["location"]!.GetValue<string>());
    }

    [Fact]
    public void ABomBetweenTopLevelValues_IsDropped_AndBothAreRead()
    {
        var output = CliRunner.RedactValues("{\"a\":1}\n\uFEFF{\"appSettings\":{\"K\":\"S3CRET1\"}}");
        Assert.Equal("{\"a\":1}\n{\"appSettings\":{\"K\":\"[redacted]\"}}", output);
    }

    [Fact]
    public void ASecondTopLevelValue_IsReadAndBlankedToo()
    {
        var output = CliRunner.RedactValues("{\"a\":1}\n{\"appSettings\":[{\"name\":\"K\",\"value\":\"S3CRET1\"}]}");
        Assert.DoesNotContain("S3CRET", output);
        Assert.Contains("\"name\":\"K\"", output);
        Assert.StartsWith("{\"a\":1}\n", output);
    }

    [Fact]
    public void DeploymentOutputs_AreBlanked_TypesToo()
    {
        const string text = """
            {
              "name": "main",
              "properties": {
                "provisioningState": "Succeeded",
                "outputs": {
                  "storageKey": { "type": "String", "value": "k3y==" },
                  "ports": { "type": "Array", "value": [ 80, 443 ] },
                  "conn": { "type": "Object", "value": { "host": "db", "password": "pw" } }
                }
              }
            }
            """;
        var output = CliRunner.RedactValues(text);
        var outputs = Parse(output)["properties"]!["outputs"]!;
        // outputs is a map: everything in an entry is blanked, its type too (only an array of {name, value} keeps names)
        Assert.Equal("[redacted]", outputs["storageKey"]!["type"]!.GetValue<string>());
        Assert.Equal("[redacted]", outputs["storageKey"]!["value"]!.GetValue<string>());
        Assert.All(outputs["ports"]!["value"]!.AsArray(), x => Assert.Equal("[redacted]", x!.GetValue<string>()));
        Assert.Equal("[redacted]", outputs["conn"]!["value"]!["password"]!.GetValue<string>());
        Assert.Equal("Succeeded", Parse(output)["properties"]!["provisioningState"]!.GetValue<string>());
        Assert.DoesNotContain("k3y", output);
    }

    [Fact]
    public void AValueKeyWithAPlainValue_IsBlanked_AndItsSiblingsAreNot()
    {
        var json = Parse(CliRunner.RedactValues("""{ "env": "prod-password", "location": "westeurope", "outputs": null }"""));
        Assert.Equal("[redacted]", json["env"]!.GetValue<string>());
        Assert.Equal("westeurope", json["location"]!.GetValue<string>());
        Assert.Null(json["outputs"]);
    }

    [Fact]
    public void OutputCutShort_InsideAValueKey_EndsRedacted()
    {
        const string text = """{ "properties": { "appSettings": [ { "name": "A", "value": "first" }, { "name": "B", "value": "seco""";
        var output = CliRunner.RedactValues(text);
        Assert.DoesNotContain("first", output);
        Assert.DoesNotContain("seco", output);
        Assert.EndsWith("[redacted]", output);
        Assert.Contains("\"name\": \"A\"", output);
    }

    [Theory]
    [InlineData("Name    ResourceGroup\n------  ---------\nca      rg\n")]
    [InlineData("hunter2\tDB_PASSWORD\n")]
    [InlineData("")]
    [InlineData("[redacted] is not JSON")]
    [InlineData("[INFO] starting the container app\n[INFO] done\n")]
    public void TextThatIsNotJson_IsUnchanged(string text) => Assert.Equal(text, CliRunner.RedactValues(text));

    [Fact]
    public void AKeyNamedLikeAValueKey_IsBlankedWherever_ItIs()
    {
        // a tag named env is blanked too: the redaction errs on the safe side
        const string text = "{ \"location\": \"westeurope\", \"tags\": { \"env\": \"prod\", \"team\": \"web\" } }";
        Assert.Equal(text.Replace("\"prod\"", "\"[redacted]\""), CliRunner.RedactValues(text));
    }

    [Fact]
    public void OtherJson_IsByteForByteTheSame()
    {
        const string text = "[\n  {\n    \"id\": \"/subscriptions/x/resourceGroups/rg\",\n    \"location\": \"westeurope\",\n    \"name\": \"rg\",\n    \"properties\": { \"provisioningState\": \"Succeeded\" },\n    \"tags\": null\n  }\n]\n";
        Assert.Equal(text, CliRunner.RedactValues(text));
    }

    [Fact]
    public async Task RunAsync_BlanksValuesOnlyWhenAsked()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-az-redact-").FullName;
        try
        {
            const string json = "{\"appSettings\":[{\"name\":\"DB_PASSWORD\",\"value\":\"hunter2\"}]}";
            var file = Path.Combine(dir, "out.json");
            await File.WriteAllTextAsync(file, json, Ct);
            var (program, args) = OperatingSystem.IsWindows()
                ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", new[] { "/d", "/c", "type", file })
                : ("/bin/cat", new[] { file });
            var plain = await CliRunner.RunAsync(program, args, dir, null, TimeSpan.FromSeconds(20), Ct);
            Assert.Contains("hunter2", plain.Stdout);
            var az = await CliRunner.RunAsync(program, args, dir, null, TimeSpan.FromSeconds(20), Ct, redactValues: true);
            Assert.DoesNotContain("hunter2", az.Stdout);
            Assert.Contains("DB_PASSWORD", az.Stdout);
        }
        finally { Directory.Delete(dir, true); }
    }
}
