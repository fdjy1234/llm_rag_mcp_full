using LlmRag.Eval;

namespace LlmRag.Tests.Eval;

public class ScoringTests
{
    private static readonly RankedChunk[] Ranked =
        [new("a.md", "無關"), new("b.md", "退貨 23 天"), new("a.md", "退貨 23 天內\n可辦理"), new("c.md", "運費 80 元")];

    [Fact]
    public void RankOf_RequiresBothFileAndText() =>
        Assert.Equal(3, Scoring.RankOf(Ranked, new Evidence("a.md", "退貨 23 天")));   // b.md 有同樣文字但不是正確來源

    [Fact]
    public void RankOf_IgnoresLineBreaksAndSpaces() =>
        Assert.Equal(3, Scoring.RankOf(Ranked, new Evidence("a.md", "23天內可辦理")));

    [Fact]
    public void RankOf_Missing_IsNull() => Assert.Null(Scoring.RankOf(Ranked, new Evidence("c.md", "沒有這段")));

    [Theory]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void HitAt_NeedsAllEvidence(int k, bool expected) =>
        Assert.Equal(expected, Scoring.HitAt(Ranked, [new("a.md", "23 天內"), new("c.md", "80 元")], k));

    [Fact]
    public void ReciprocalRank_UsesFirstEvidenceFound()
    {
        Assert.Equal(1.0 / 3, Scoring.ReciprocalRank(Ranked, [new("c.md", "80 元"), new("a.md", "23 天內")]), 6);
        Assert.Equal(0, Scoring.ReciprocalRank(Ranked, [new("z.md", "x")]));
    }

    [Theory]
    [InlineData("期限是 **23 天**。", true)]
    [InlineData("期限是二十三天。", true)]
    [InlineData("期限是 123 天。", false)]      // 數字要完整，不能是別的數字的一部分
    [InlineData("期限是 14 天。", false)]
    public void ContainsFacts_MatchesAlternatives(string answer, bool expected) =>
        Assert.Equal(expected, Scoring.ContainsFacts(answer, ["23天|二十三天"]));

    [Fact]
    public void ContainsFacts_NeedsEveryFact_AndIgnoresThousandsSeparator()
    {
        Assert.False(Scoring.ContainsFacts("運費 80 元", ["80", "990"]));
        Assert.True(Scoring.ContainsFacts("滿 1,500 元，運費 80 元", ["80", "1500"]));
    }

    [Theory]
    [InlineData("知識庫中沒有相關資料，我不知道。", true)]
    [InlineData("文件並未提及寵物的規定。", true)]
    [InlineData("很抱歉，目前查不到這項資訊。", true)]
    [InlineData("可以，門市歡迎寵物。", false)]
    [InlineData("婚假為 8 天。", false)]
    public void IsRefusal_DetectsNotKnowing(string answer, bool expected) => Assert.Equal(expected, Scoring.IsRefusal(answer));

    [Theory]
    [InlineData("（來源：員工手冊.md）", true)]
    [InlineData("根據《員工手冊》", true)]
    [InlineData("根據公司規定", false)]
    public void CitesFiles_AcceptsNameWithOrWithoutExtension(string answer, bool expected) =>
        Assert.Equal(expected, Scoring.CitesFiles(answer, [new("員工手冊.md", "x")]));
}
