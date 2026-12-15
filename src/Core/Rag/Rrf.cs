namespace LlmRag.Core.Rag;

/// <summary>
/// Reciprocal Rank Fusion：把多份「排序過的結果」合併成一份。
/// 每個項目的分數 = Σ 1 / (k + 名次)，名次從 1 開始；同時出現在多份清單的項目分數會累加。
/// </summary>
public static class Rrf
{
    public static IReadOnlyList<(Guid Id, double Score)> Merge(
        IReadOnlyList<Guid> vectorRanked, IReadOnlyList<Guid> keywordRanked, int k = 60)
    {
        var scores = new Dictionary<Guid, double>();
        foreach (var list in new[] { vectorRanked, keywordRanked })
            for (var i = 0; i < list.Count; i++)
                scores[list[i]] = scores.GetValueOrDefault(list[i]) + 1.0 / (k + i + 1);

        return scores.Select(kv => (kv.Key, kv.Value)).OrderByDescending(x => x.Value).ToList();
    }
}
