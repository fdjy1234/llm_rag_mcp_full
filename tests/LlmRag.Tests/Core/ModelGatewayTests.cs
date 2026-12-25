using LlmRag.Core.Models;

namespace LlmRag.Tests.Core;

public class ModelGatewayTests
{
    [Fact]
    public void Case_IsMaskedForEveryKindOfModel() =>
        Assert.All(Enum.GetValues<ModelTrust>(), trust => Assert.Equal(PersonalDataRule.Mask, PersonalDataPolicy.For(DataKind.Case, trust)));

    [Fact]
    public void UnknownCombination_IsMasked() =>
        Assert.Equal(PersonalDataRule.Mask, PersonalDataPolicy.For((DataKind)99, (ModelTrust)99));
}
