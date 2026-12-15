namespace LlmRag.Core.Rag;

/// <summary>
/// 把長文字切成固定長度、彼此有重疊的段落。重疊可避免一句話剛好被切在兩段中間而失去語意。
/// 切點不會落在 surrogate pair（例如 emoji）中間。
/// </summary>
public static class TextChunker
{
    public static IReadOnlyList<string> Split(string text, int chunkSize = 500, int overlap = 100)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(overlap);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(chunkSize, overlap);

        text = text.Trim();
        if (text.Length == 0) return [];

        var chunks = new List<string>();
        var start = 0;
        while (true)
        {
            var end = Math.Min(start + chunkSize, text.Length);
            if (end < text.Length && char.IsLowSurrogate(text[end])) end--;   // 不要切斷 emoji
            chunks.Add(text[start..end]);
            if (end >= text.Length) break;

            var next = end - overlap;
            if (char.IsLowSurrogate(text[next])) next++;
            start = Math.Max(next, start + 1);                               // 保證一定前進
        }
        return chunks;
    }
}
