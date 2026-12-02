using Xunit;

namespace Yawble.Core.Tests;

/// <summary>
/// The name check's allowance for the sandbox's own telemetry fields lets through the
/// ten listed field names only, never another lowercase word after the same prefix.
/// </summary>
public sealed partial class NameLeakTests
{
    private static bool FlaggedByNameCheck(string line) => Vendor().IsMatch(VendorNames().Replace(line, ""));

    [Fact]
    public void Verify887_TheFieldListIsExactlyTheTenNames()
    {
        var p = "mx" + "c.";
        Assert.Equal(
            new[] { "session_id", "sandbox_kind", "backend", "capture_denials", "outcome", "exit_code", "duration_ms", "failure_reason", "phase", "error_type" }
                .Select(f => p + f),
            Yawble.Core.Sandboxing.SandboxTelemetry.FieldNames);
    }

    [Theory]
    [InlineData("session_id")]
    [InlineData("sandbox_kind")]
    [InlineData("backend")]
    [InlineData("capture_denials")]
    [InlineData("outcome")]
    [InlineData("exit_code")]
    [InlineData("duration_ms")]
    [InlineData("failure_reason")]
    [InlineData("phase")]
    [InlineData("error_type")]
    public void Verify887_EachListedField_Passes(string field)
    {
        var p = "mx" + "c.";
        Assert.False(FlaggedByNameCheck($"`{p}{field}`"), field);
        Assert.False(FlaggedByNameCheck($"the {p}{field}, and {p}{field}."), field);
        Assert.False(FlaggedByNameCheck($"\"{p}{field}\": 1"), field);
    }

    [Theory]
    [InlineData("spi" + "ke")]
    [InlineData("phases")]
    [InlineData("anything")]
    [InlineData("anything_at_all")]
    [InlineData("exit_codes")]
    [InlineData("phase_two")]
    [InlineData("session")]
    [InlineData("session_idx")]
    [InlineData("backends")]
    [InlineData("error")]
    [InlineData("outcome2")]
    [InlineData("Phase")]
    [InlineData("PHASE")]
    [InlineData("_phase")]
    [InlineData("")]
    public void Verify887_AnyOtherWord_IsFlagged(string word)
    {
        var p = "mx" + "c.";
        Assert.True(FlaggedByNameCheck(p + word), word);
        Assert.True(FlaggedByNameCheck($"see `{p}{word}` here"), word);
    }

    [Theory]
    [InlineData("MX" + "C.phase")]       // the upper-case prefix is not the field's
    [InlineData("Mx" + "c.phase")]
    [InlineData("xmx" + "c.phase")]      // not at a word start
    [InlineData("mx" + "c.phase mx" + "c.spi" + "ke")] // one listed field does not hide another word on the line
    [InlineData("mx" + "c .phase")]
    [InlineData("mx" + "c-phase")]
    public void Verify887_NearMisses_AreFlagged(string line) =>
        Assert.True(FlaggedByNameCheck(line), line);
}
