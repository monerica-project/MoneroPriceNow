using CryptoPriceNow.Web.Support;
using Xunit;

namespace CryptoPriceNow.Tests;

public class MonericaDirectoryTests
{
    private const string Sample = """
    {"name":"x","listings":[
      {"name":"GhostSwap","slug":"ghostswap","status":"Verified","kycPolicy":"Shotgun KYC","liquidity":"Third Party","rates":"Float",
       "javascript":"Required","otherLinks":[{"label":"Tor","url":"http://abc.onion/"}],
       "restrictions":{"countriesNotServed":["CU","IR"]},"founded":"2024-10-18","added":"2026-01-06",
       "description":"Anonymous swaps.","rating":{"average":4.2,"reviews":14}},
      {"name":"Bare","slug":"bare","status":"Admitted"},
      {"name":"Bad","slug":"bad","status":"Scam","kycPolicy":"Guaranteed No KYC"},
      {"name":"No slug"}
    ]}
    """;

    [Fact]
    public void Parse_ReadsEveryFieldWeShow()
    {
        var all = MonericaDirectoryService.Parse(Sample);

        Assert.Equal(3, all.Count);
        var g = all["ghostswap"];
        Assert.Equal("Shotgun KYC", g.KycPolicy);
        Assert.Equal("Third Party", g.Liquidity);
        Assert.Equal("Float", g.Rates);
        Assert.True(g.HasTorMirror);
        Assert.Equal(new DateOnly(2024, 10, 18), g.Founded);
        Assert.Equal(new DateOnly(2026, 1, 6), g.Added);
        Assert.Equal(4.2, g.Rating);
        Assert.Equal(14, g.Reviews);
        Assert.Equal(new[] { "CU", "IR" }, g.CountriesNotServed);
        Assert.Equal("https://monerica.com/site/ghostswap", g.ProfileUrl);
        Assert.True(g.InGoodStanding);
        Assert.False(all["bad"].InGoodStanding);
    }

    [Fact]
    public void Parse_ToleratesAFileWithoutListings()
    {
        Assert.Empty(MonericaDirectoryService.Parse("{\"name\":\"x\"}"));
    }

    [Fact]
    public void Facts_AnswerOnlyWhatTheListingStates()
    {
        var all = MonericaDirectoryService.Parse(Sample);

        var facts = MonericaDirectoryService.Facts(all["ghostswap"], "GhostSwap");
        Assert.Equal(6, facts.Count);
        Assert.Contains(facts, f => f.Question == "Does GhostSwap require KYC?" && f.Answer.StartsWith("Not up front"));
        Assert.Contains(facts, f => f.Answer.Contains("routes swaps through other exchanges"));
        Assert.Contains(facts, f => f.Answer.StartsWith("Floating."));
        Assert.Contains(facts, f => f.Question == "Can I use GhostSwap over Tor?" && !f.Answer.Contains("JavaScript"));
        Assert.Contains(facts, f => f.Answer.Contains("2 countries") && f.Answer.Contains("CU, IR"));
        Assert.Contains(facts, f => f.Answer.Contains("14 reviews") && f.Answer.Contains("4.2 out of 5"));

        Assert.Empty(MonericaDirectoryService.Facts(all["bare"], "Bare"));
    }

    [Theory]
    [InlineData("Guaranteed No KYC", "No.")]
    [InlineData("Rare KYC", "Rarely.")]
    [InlineData("Mandatory KYC", "Yes.")]
    public void Facts_KycAnswerMatchesThePolicy(string policy, string start)
    {
        var listing = new MonericaListing("x", "X", "Verified", null, policy, null, null, null, false, null, null, null, 0, Array.Empty<string>());

        var fact = Assert.Single(MonericaDirectoryService.Facts(listing, "X"));
        Assert.StartsWith(start, fact.Answer);
    }

    [Fact]
    public void Facts_SkipUnknownPolicyValues()
    {
        var listing = new MonericaListing("x", "X", "Verified", null, "Not Stated", "Unknown", "Unknown", "Unknown", false, null, null, null, 0, Array.Empty<string>());

        Assert.Empty(MonericaDirectoryService.Facts(listing, "X"));
    }
}
