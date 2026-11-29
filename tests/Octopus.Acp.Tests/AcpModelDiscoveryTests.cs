using Octopus.Acp.Process;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Tests;

public sealed class AcpModelDiscoveryTests
{
    [Fact]
    public void UsesModelConfigOptionsAndPreservesOpaqueIds()
    {
        var started = new AcpSessionStartResult
        {
            ConfigOptions =
            [
                new() { Id = "reasoning", Category = "thought_level", Options = [new() { Value = "high" }] },
                new()
                {
                    Id = "preferred_model", Category = "model",
                    Options =
                    [
                        new() { Value = "custom:route::model/one", Name = "Model One" },
                        new() { Value = "custom:route::model/one", Name = "Duplicate" },
                        new() { Value = " ", Name = "Invalid" },
                        new() { Value = "openrouter::model/one", Name = "Other provider" },
                    ],
                },
            ],
            Models = new() { AvailableModels = [new() { ModelId = "legacy" }] },
        };

        var options = AcpModelDiscovery.ReadOptions(started);
        Assert.Collection(options,
            option =>
            {
                Assert.Equal("custom:route::model/one", option.Id);
                Assert.Equal("Model One", option.Label);
            },
            option => Assert.Equal("openrouter::model/one", option.Id));
    }

    [Fact]
    public void FallsBackToLegacyModelListIfConfigDoesNotDeclareModel()
    {
        var started = new AcpSessionStartResult
        {
            Models = new() { AvailableModels = [new() { ModelId = "legacy", Name = "Legacy choice" }] },
        };

        Assert.Equal("legacy", Assert.Single(AcpModelDiscovery.ReadOptions(started)).Id);
        Assert.Empty(AcpModelDiscovery.ReadOptions(new()));
    }
}
