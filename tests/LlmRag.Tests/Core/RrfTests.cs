using LlmRag.Core.Rag;

namespace LlmRag.Tests.Core;

public class RrfTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), C = Guid.NewGuid();

    [Fact]
    public void Merge_ItemInBothLists_RanksFirst()
    {
        // B 在向量結果排第 1，但 A 兩份清單都有 → A 勝出
        var merged = Rrf.Merge([B, A], [A, C]);

        Assert.Equal(A, merged[0].Id);
        Assert.Equal(3, merged.Count);
    }

    [Fact]
    public void Merge_EmptyInputs_ReturnsEmpty()
    {
        Assert.Empty(Rrf.Merge([], []));
    }

    [Fact]
    public void Merge_UsesReciprocalFormula()
    {
        var merged = Rrf.Merge([A], []);

        Assert.Equal(1.0 / 61, merged.Single().Score, precision: 9);
    }

    [Fact]
    public void Merge_SortsByScoreDescending()
    {
        var merged = Rrf.Merge([A, B, C], []);

        Assert.Equal([A, B, C], merged.Select(m => m.Id));
    }
}
