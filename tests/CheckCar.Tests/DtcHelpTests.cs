using CheckCar.Core.Checkup;
using CheckCar.Core.Dtc;

namespace CheckCar.Tests;

public class DtcHelpTests
{
    [Theory]
    [InlineData("P0301", "Ratés d'allumage")]
    [InlineData("P0171", "Mélange trop pauvre (trop d'air ou pas assez d'essence)")]
    [InlineData("p0420", "Catalyseur peu efficace")]
    [InlineData("P0133", "Sonde lambda (à oxygène)")]
    [InlineData("P20EE", "Système AdBlue (dépollution des diesels récents)")]
    [InlineData("U0121", "Communication entre calculateurs")]
    [InlineData("C0035", "Capteur de vitesse de roue (ABS)")]
    public void Find_KnownCodes(string code, string title)
    {
        var help = DtcHelpDatabase.Find(code);

        Assert.False(help.Generic);
        Assert.Equal(title, help.Title);
        Assert.NotEmpty(help.Causes);
        Assert.NotEmpty(help.Checks);
        Assert.NotNull(help.Driving);
        Assert.NotNull(help.Cost);
    }

    [Fact]
    public void ExactCode_BeatsWiderRange()
    {
        // P0128 (thermostat) est dans la même zone que la plage du capteur de température.
        Assert.Equal("Moteur qui chauffe trop lentement (thermostat)", DtcHelpDatabase.Find("P0128").Title);
        // P0016 a sa propre fiche, distincte de la plage P0010-P0015.
        Assert.Contains("distribution", DtcHelpDatabase.Find("P0016").Title);
        Assert.Contains("Calage variable", DtcHelpDatabase.Find("P0012").Title);
    }

    [Theory]
    [InlineData("B1A47", true)]
    [InlineData("P0999", false)]
    public void UnknownCode_GetsGenericAdvice(string code, bool manufacturer)
    {
        var help = DtcHelpDatabase.Find(code);

        Assert.True(help.Generic);
        Assert.Empty(help.Causes);
        Assert.Contains(help.Checks, c => c.Contains(code));
        Assert.Equal(manufacturer, help.Checks.Any(c => c.Contains("propre à la marque")));
    }

    [Fact]
    public void File_HasManyCards_AllComplete()
    {
        Assert.True(DtcHelpDatabase.Count >= 30);
    }

    [Fact]
    public void Parse_IgnoresInvalidRanges()
    {
        var entries = DtcHelpDatabase.Parse("""
            [P0100-C0200, X1, P0105]
            titre: Test
            cause: A
            """);

        var entry = Assert.Single(entries);
        Assert.Equal('P', entry.Letter);
        Assert.Equal(0x105, entry.From);
    }

    [Fact]
    public void ReportEcuCode_UsesBaseCode()
    {
        var code = new ReportEcuCode("C0035-1F", "Capteur", "Circuit intermittent", "mémorisé", false, true, DtcSeverity.Moderate);
        Assert.Equal("Capteur de vitesse de roue (ABS)", code.Help.Title);
    }
}
