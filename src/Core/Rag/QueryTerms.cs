using System.Text.RegularExpressions;

namespace LlmRag.Core.Rag;

/// <summary>
/// 把查詢拆成關鍵字搜尋用的詞。中文沒有空白分詞，所以 CJK 詞會再切成「兩個字一組」(bigram)。
/// 型號與錯誤代碼（E-17、NV300）另外保留完整寫法，不因連字號或緊鄰中文而被拆散。
/// </summary>
public static partial class QueryTerms
{
    private const int MaxTerms = 30;

    public static IReadOnlyList<string> Extract(string query)
    {
        var terms = AsciiRunRegex().Matches(query).Select(m => m.Value).Where(IsCode).ToList();
        foreach (var token in SplitTokens(query))
        {
            var hasCjk = token.Any(IsCjk);
            if (!hasCjk)
            {
                if (token.Length >= 2) terms.Add(token);
                continue;
            }

            terms.Add(token);
            for (var i = 0; i + 1 < token.Length; i++)
            {
                if (IsCjk(token[i]) && IsCjk(token[i + 1]))
                    terms.Add(token.Substring(i, 2));
            }
        }
        return terms.Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxTerms).ToList();
    }

    /// <summary>是否為型號、錯誤代碼或電話：有數字，並帶有字母或分隔符號。純數字太常見，不算。</summary>
    public static bool IsCode(string term) =>
        term.Length >= 3 && term.Any(char.IsAsciiDigit) && term.Any(c => !char.IsAsciiDigit(c)) && AsciiRunRegex().Match(term).Value == term;

    [GeneratedRegex("[A-Za-z0-9]+(?:[-._][A-Za-z0-9]+)*")]
    private static partial Regex AsciiRunRegex();

    /// <summary>把 LIKE/ILIKE 的特殊字元跳脫成一般文字（預設跳脫字元為反斜線）。</summary>
    public static string EscapeLike(string term) =>
        term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static IEnumerable<string> SplitTokens(string text)
    {
        var current = new System.Text.StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch)) current.Append(ch);
            else if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static bool IsCjk(char c) =>
        c is >= '㐀' and <= '䶿'      // 擴充 A
        or >= '一' and <= '鿿'        // 常用漢字
        or >= '぀' and <= 'ヿ'        // 日文假名
        or >= '가' and <= '힯';       // 韓文
}
