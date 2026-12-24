using System;
using System.Text.Json;
using SiemensMCPServer.Mcp;
using Xunit;

public sealed class PlcsimLanguagePolicyTests
{
    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"overwriteTargetLanguages\":false}", false)]
    [InlineData("{\"overwriteTargetLanguages\":true}", true)]
    [InlineData("{\"OverwriteTargetLanguages\":true}", false)]
    public void ConsentIsExplicit(string json, bool expected)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expected, PlcsimLanguagePolicy.ReadConsent(doc.RootElement));
    }

    [Theory]
    [InlineData("{\"overwriteTargetLanguages\":\"true\"}")]
    [InlineData("{\"overwriteTargetLanguages\":1}")]
    [InlineData("{\"overwriteTargetLanguages\":null}")]
    [InlineData("{\"overwriteTargetLanguages\":false,\"overwriteTargetLanguages\":true}")]
    public void RejectsInvalidOrAmbiguousConsent(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<ArgumentException>(() => PlcsimLanguagePolicy.ReadConsent(doc.RootElement));
    }

    [Fact]
    public void DirectLocalSimulatorIsAllowed()
    {
        PlcsimLanguagePolicy.RequireDirectSimulator("PN/IE", "PLCSIM", "1 X1", "", "PLCSIM", 1, "1 X1");
    }

    [Theory]
    [InlineData("MPI", "PLCSIM", "1 X1", "", "PLCSIM", 1, "1 X1")]
    [InlineData("PN/IE", "PLCSIM Adapter", "1 X1", "", "PLCSIM", 1, "1 X1")]
    [InlineData("PN/IE", "PLCSIM", "", "", "PLCSIM", 1, "1 X1")]
    [InlineData("PN/IE", "PLCSIM", "1 X1", "net", "PLCSIM", 1, "1 X1")]
    [InlineData("PN/IE", "PLCSIM", "1 X1", "", "PLCSIM Ethernet", 1, "1 X1")]
    [InlineData("PN/IE", "PLCSIM", "1 X1", "", "PLCSIM", 2, "1 X1")]
    [InlineData("PN/IE", "PLCSIM", "1 X1", "", "PLCSIM", 1, "1 X2")]
    public void RejectsFallbackOrDifferentTargets(string mode, string pc, string target, string subnet,
        string actualPc, int number, string actualTarget)
    {
        Assert.Throws<UnauthorizedAccessException>(() =>
            PlcsimLanguagePolicy.RequireDirectSimulator(mode, pc, target, subnet, actualPc, number, actualTarget));
    }
}
