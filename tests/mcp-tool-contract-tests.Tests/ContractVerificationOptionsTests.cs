namespace McpToolContractTests.Tests;

[Collection("ContractUpdateEnv")]
public sealed class ContractVerificationOptionsTests
{
    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("TRUE", true)]
    [InlineData(" yes ", true)]
    [InlineData("on", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("2", false)]
    public void UpdateSnapshotEnvVar_IsParsedLeniently(string? value, bool expected)
    {
        Assert.Equal(expected, ContractVerificationOptions.IsTruthy(value));
    }

    [Fact]
    public void UpdateSnapshotEnvVar_WhenSetToTrueInMixedCase_DefaultsToUpdate()
    {
        const string name = "MCP_CONTRACT_UPDATE";
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, "True");

            Assert.True(new ContractVerificationOptions().UpdateSnapshot);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }
}
