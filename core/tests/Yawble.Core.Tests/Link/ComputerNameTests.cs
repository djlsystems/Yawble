using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Link;

/// <summary>A computer's name is always its machine name, whatever name the link was attached under.</summary>
public class ComputerNameTests
{
    [Fact]
    public async Task TheDesktopShowsTheMachineName_WithALinkThatHasAnotherInstanceName()
    {
        var dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-compname-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "cloud-link.json"), JsonSerializer.Serialize(
                new LinkSettings("https://cloud.example.test/", "inst-1", "secret-1", "Old typed name", "Acme", "Group"),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            await using var link = new CloudLink(dir, (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents());
            Assert.Equal("Old typed name", link.InstanceName);
            var d = new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], link: link) { MachineName = () => "FAKE-PC" };

            var info = await d.DispatchAsync("core.getInfo", null, CancellationToken.None);

            Assert.Equal("FAKE-PC", info!["computerName"]!.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
