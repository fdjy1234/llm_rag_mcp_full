using LlmRag.Core.Models;

namespace LlmRag.Tests.Core;

public class ModelGatewayTests
{
    [Theory]
    [InlineData(ModelTrust.Internal, PersonalDataRule.Unchanged)]
    [InlineData(ModelTrust.External, PersonalDataRule.Mask)]
    public void CasesAndChat_FollowTheSameRule(ModelTrust trust, PersonalDataRule expected) =>
        Assert.All(Enum.GetValues<DataKind>(), data => Assert.Equal(expected, PersonalDataPolicy.For(data, trust)));

    [Fact]
    public void UnknownOrUnsetModel_IsMasked()
    {
        Assert.Equal(PersonalDataRule.Mask, PersonalDataPolicy.For(DataKind.Case, default));
        Assert.Equal(PersonalDataRule.Mask, PersonalDataPolicy.For((DataKind)99, ModelTrust.Internal));
        Assert.Equal(PersonalDataRule.Mask, PersonalDataPolicy.For(DataKind.Case, (ModelTrust)99));
    }
}
