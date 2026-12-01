using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Clearr.Mutation;

[TestClass]
public class SafetyTest
{
    // Every safety scenario and the randomized worlds checked against the independent oracle.
    // A mutant "survives" when this still passes with the rule broken: a gap in the tests.
    [TestMethod]
    public async Task DeletionRulesHold()
    {
        var fails = await Clearr.Tests.SafetyTests.RunAsync();
        Assert.AreEqual(0, fails, "safety checks failed");
    }
}
