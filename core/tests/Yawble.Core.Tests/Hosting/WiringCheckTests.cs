using Yawble.Core.Hosting;
using Xunit;

namespace Yawble.Core.Tests.Hosting;

/// <summary>The check of the late-bound members, on stand-ins.</summary>
public class WiringCheckTests
{
    [Fact]
    public void ARequiredMemberThatIsNotSet_IsNamedWithWhoSetsIt()
    {
        var check = new WiringCheck()
            .Required("Engine.Fuel", new object(), "BindFuel")
            .Required("Engine.Spark", null, "BindSpark")
            .Required(new Late<string>("Engine's starter", "BindStarter"));

        Assert.Equal(["Engine.Spark is not set (BindSpark sets it)", "Engine's starter is not set (BindStarter sets it)"], check.Missing);
        var e = Assert.Throws<CoreWiringException>(check.Verify);
        Assert.Equal(
            "The core's services are not wired completely: Engine.Spark is not set (BindSpark sets it); Engine's starter is not set (BindStarter sets it).",
            e.Message);
        Assert.Equal(check.Missing, e.Missing);
    }

    [Fact]
    public void AnOptionalMemberThatIsNotSet_PassesAndSaysWhenItIsAbsent()
    {
        var late = new Late<string>("Engine's heater", "BindHeater");
        var check = new WiringCheck()
            .Required("Engine.Fuel", new object(), "BindFuel")
            .RequiredWhen(false, "Engine.Turbo", null, "BindTurbo", "when the car has none")
            .Optional("Engine.Radio", null, "BindRadio", "until somebody fits one")
            .Optional(late, "in summer");

        check.Verify();
        Assert.Empty(check.Missing);
        Assert.Equal(
            [("Engine.Fuel", true, true, null), ("Engine.Turbo", false, false, "when the car has none"),
                ("Engine.Radio", false, false, "until somebody fits one"), ("Engine's heater", false, false, "in summer")],
            check.Entries.Select(e => (e.Member, e.Required, e.IsSet, e.AbsentWhen)));
    }

    [Fact]
    public void AMemberNeededInThisStart_IsRequired()
    {
        var check = new WiringCheck().RequiredWhen(true, "Engine.Turbo", null, "BindTurbo", "when the car has none");

        Assert.Equal(["Engine.Turbo is not set (BindTurbo sets it)"], check.Missing);
        Assert.Null(check.Entries[0].AbsentWhen);
    }

    [Fact]
    public void ALateReference_GivesItsServiceOnceBound_AndNamesItselfBefore()
    {
        var late = new Late<string>("Engine's starter", "BindStarter");

        Assert.False(late.IsBound);
        Assert.Null(late.OrNull);
        var e = Assert.Throws<CoreWiringException>(() => late.Value);
        Assert.Equal(["Engine's starter is not set (BindStarter sets it)"], e.Missing);

        late.Bind("crank");

        Assert.True(late.IsBound);
        Assert.Equal("crank", late.OrNull);
        Assert.Equal("crank", late.Value);
    }
}
