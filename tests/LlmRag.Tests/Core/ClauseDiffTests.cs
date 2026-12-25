using LlmRag.Core.Cases.Simulated;
using LlmRag.Core.Clauses;
using System.Text;

namespace LlmRag.Tests.Core;

public class ClauseDiffTests
{
    private static string Marked(IEnumerable<DiffPart> parts) =>
        string.Concat(parts.Select(p => p.Kind switch { DiffKind.Removed => $"[-{p.Text}]", DiffKind.Added => $"[+{p.Text}]", _ => p.Text }));

    private static string Squash(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));

    [Fact]
    public void SampleCarTerms_ShowsExactlyTheThreeRevisedArticles()
    {
        var versions = SampleClause.All.Where(s => s.Line.Contains("車") && s.Kind == LlmRag.Core.Data.ClauseKind.PolicyTerms).OrderBy(s => s.EffectiveFrom)
            .Select(s => Encoding.UTF8.GetString(s.ReadBytes())).ToList();

        var diff = ClauseDiff.Compare(versions[0], versions[1]);

        Assert.Equal(["第二條 自負額", "第四條 事故通知義務", "第五條 理賠應備文件"], diff.Changes.Select(c => c.NewTitle));
        Assert.All(diff.Changes, c => Assert.Equal(SectionChangeKind.Changed, c.Kind));
        Assert.Contains("新臺幣[-三千][+五千]元", Marked(diff.Changes[0].Parts));
        Assert.Contains("發生後[-五][+十]日內", Marked(diff.Changes[1].Parts));
        Assert.EndsWith("[+六、行車紀錄器影像；未裝設者，應以書面說明。]", Marked(diff.Changes[2].Parts));
        Assert.Equal(4, diff.UnchangedSections);   // 文件標題與第一、三、六條
    }

    [Fact]
    public void InsertedArticle_DoesNotMarkRenumberedOnesAsChanged()
    {
        var diff = ClauseDiff.Compare(
            "## 第一條 承保\n甲乙丙丁\n## 第二條 自負額\n三千元\n## 第三條 文件\n估價單",
            "## 第一條 承保\n甲乙丙丁\n## 第二條 定義\n全新內容在此\n## 第三條 自負額\n三千元\n## 第四條 文件\n估價單與照片");

        Assert.Equal(
            [(SectionChangeKind.Added, "第二條 定義"), (SectionChangeKind.Renamed, "第三條 自負額"), (SectionChangeKind.Changed, "第四條 文件")],
            diff.Changes.Select(c => (c.Kind, c.NewTitle!)));
        Assert.Equal("第二條 自負額", diff.Changes[1].OldTitle);
    }

    [Fact]
    public void RemovedArticle_IsListedAtItsOldPosition()
    {
        var diff = ClauseDiff.Compare("## 第一條 甲\n一一一\n## 第二條 乙\n被刪除的內容\n## 第三條 丙\n三三三", "## 第一條 甲\n改改改\n## 第二條 丙\n三三三");

        Assert.Equal([SectionChangeKind.Changed, SectionChangeKind.Removed, SectionChangeKind.Renamed], diff.Changes.Select(c => c.Kind));
        Assert.Equal(("第二條 乙", null), (diff.Changes[1].OldTitle, diff.Changes[1].NewTitle));
    }

    [Fact]
    public void UntitledArticles_AreMatchedByContent()
    {
        var diff = ClauseDiff.Compare(
            "第一條\n本公司對被保險人負賠償之責。\n第二條\n被保險人應於五日內通知本公司並報警處理。",
            "第一條\n名詞定義如附件所示。\n第二條\n本公司對被保險人負賠償之責。\n第三條\n被保險人應於十日內通知本公司並報警處理。");

        Assert.Equal([SectionChangeKind.Added, SectionChangeKind.Renamed, SectionChangeKind.Changed], diff.Changes.Select(c => c.Kind));
        Assert.Equal("被保險人應於[-五][+十]日內通知本公司並報警處理。", Marked(diff.Changes[2].Parts));
    }

    [Fact]
    public void SameArticleNamesUnderDifferentParts_AreNotMixedUp()
    {
        const string old = "# 甲附加條款\n## 第一條 承保範圍\n竊盜損失\n# 乙附加條款\n## 第一條 承保範圍\n颱風洪水損失";

        var diff = ClauseDiff.Compare(old, old.Replace("颱風洪水損失", "颱風洪水與地震損失"));

        Assert.Equal("颱風洪水[+與地震]損失", Marked(Assert.Single(diff.Changes).Parts));
    }

    [Fact]
    public void LineBreaksSpacesAndPageBreaks_AreNotChanges()
    {
        var diff = ClauseDiff.Compare("## 第一條 範圍\n因碰撞所致之毀損，\n本公司負賠償之責。", "## 第一條　範圍\r\n因碰撞所致之毀損，本公司\r\n\f\r\n負賠償之責。\r\n");

        Assert.Empty(diff.Changes);
        Assert.Equal(1, diff.UnchangedSections);
    }

    [Fact]
    public void Parts_AlwaysRebuildBothVersions()
    {
        var random = new Random(7);
        const string alphabet = "甲乙丙三五千。；\n 12a";
        string Next(int max) => string.Concat(Enumerable.Range(0, random.Next(max)).Select(_ => alphabet[random.Next(alphabet.Length)]));
        for (var i = 0; i < 2000; i++)
        {
            var before = Next(40);
            var cut = random.Next(before.Length + 1);
            var after = i % 2 == 0 ? Next(40) : before[..cut] + Next(8) + before[Math.Min(before.Length, cut + random.Next(5))..];

            var parts = ClauseDiff.DiffText(before, after);

            Assert.Equal(Squash(before), Squash(string.Concat(parts.Where(p => p.Kind != DiffKind.Added).Select(p => p.Text))));
            Assert.Equal(Squash(after), Squash(string.Concat(parts.Where(p => p.Kind != DiffKind.Removed).Select(p => p.Text))));
        }
    }

    [Fact]
    public void VeryLongDocuments_StayWithinBoundedWork()
    {
        string Build(int seed) => string.Join('\n', Enumerable.Range(1, 3000).Select(i => $"## 第{i}條 事項{i}\n" + string.Concat(Enumerable.Repeat($"內容{i * seed}與規定。", 20))));
        var huge = string.Concat(Enumerable.Range(0, 200_000).Select(i => $"句{i}。"));
        var reversed = string.Concat(huge.Reverse());
        var (first, second) = (Build(1), Build(2));
        // 比對表格的大小就是工作量，所以看配置的記憶體；用時間判斷會受同時執行的其他測試影響
        var before = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(3000, ClauseDiff.Compare(first, second).Changes.Count);
        Assert.NotEmpty(ClauseDiff.Compare(huge, reversed).Changes);

        var megabytes = (GC.GetAllocatedBytesForCurrentThread() - before) >> 20;
        Assert.True(megabytes < 1500, $"{megabytes} MB");
    }
}
