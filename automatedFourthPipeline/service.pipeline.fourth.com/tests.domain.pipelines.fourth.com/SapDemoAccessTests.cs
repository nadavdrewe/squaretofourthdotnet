using NUnit.Framework;
using web.pipeline.fourth.com.Models;

namespace tests.domain.pipelines.fourth.com;

[TestFixture]
public sealed class SapDemoAccessTests
{
    const string SquareHash = "CB00963DC9D7E4036A325933D6867C403D96CC6FCE45FDAED9EFE107F50EED84";

    [Test]
    public void ConfiguredCodeMatchesWithoutCaseOrSurroundingWhitespace()
    {
        var options = new SapDemoAccessOptions { Enabled = true, CodeHash = SquareHash };
        Assert.That(options.Matches(" square "), Is.True);
    }

    [TestCase("OTHER")]
    [TestCase("SQUAR1")]
    [TestCase("")]
    public void InvalidCodesDoNotMatch(string code)
    {
        var options = new SapDemoAccessOptions { Enabled = true, CodeHash = SquareHash };
        Assert.That(options.Matches(code), Is.False);
    }

    [Test]
    public void DisabledDemoAccessNeverMatches()
    {
        var options = new SapDemoAccessOptions { Enabled = false, CodeHash = SquareHash };
        Assert.That(options.Matches("SQUARE"), Is.False);
    }
}
