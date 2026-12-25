using System.Text.RegularExpressions;

namespace LlmRag.Core.Advice;

/// <summary>
/// 找出文字裡有固定格式的個資並換成名稱。姓名、生日與銀行帳號沒有可靠的格式，認不出來。
/// 寧可多遮：號碼寫錯一碼仍是個資，所以不驗證檢查碼。\d 也包含全形數字。
/// </summary>
public static partial class PersonalData
{
    // 順序有意義：較長、較明確的格式先處理，避免卡號的一部分被當成電話
    private static readonly (string Label, Regex Pattern)[] Patterns =
    [
        ("電子郵件", Email()), ("身分證字號", NationalId()), ("卡號", Card()),
        ("電話", Mobile()), ("電話", Landline()), ("車牌", Plate()), ("門牌", HouseNumber()),
    ];

    public static string Mask(string text)
    {
        foreach (var (label, pattern) in Patterns) text = pattern.Replace(text, $"〔{label}〕");
        return text;
    }

    /// <summary>文字裡有哪幾種個資，供畫面提醒。</summary>
    public static IReadOnlyList<string> Find(string text)
    {
        var found = new List<string>();
        foreach (var (label, pattern) in Patterns)
        {
            var masked = pattern.Replace(text, $"〔{label}〕");
            if (masked != text && !found.Contains(label)) found.Add(label);
            text = masked;
        }
        return found;
    }

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Sep = @"[ 　.\-－–‐]?";

    [GeneratedRegex(@"[A-Z0-9._%+\-]+[@＠][A-Z0-9\-]+(?:\.[A-Z0-9\-]+)+", Options)]
    private static partial Regex Email();

    /// <summary>身分證與新式居留證：一個字母、1/2/8/9、八個數字；舊式居留證前兩碼是字母。</summary>
    [GeneratedRegex(@"(?<![A-ZＡ-Ｚ\d])[A-ZＡ-Ｚ]" + Sep + @"[1289１２８９A-DＡ-Ｄ](?:" + Sep + @"\d){8}(?!\d)", Options)]
    private static partial Regex NationalId();

    [GeneratedRegex(@"(?<!\d)\d{4}(?:" + Sep + @"\d{4}){3}(?!\d)", Options)]
    private static partial Regex Card();

    [GeneratedRegex(@"(?<!\d)(?:[+＋]?886" + Sep + @"(?:\(0\)|0)?|[0０])" + Sep + @"[9９](?:" + Sep + @"\d){8}(?!\d)", Options)]
    private static partial Regex Mobile();

    /// <summary>有括號或分隔的區碼，或連續九到十碼。前面是「數字-」的不算，避免誤遮其他編號的一部分。</summary>
    [GeneratedRegex(@"(?<!\d|\d[\-－])(?:[(（][0０][2-8２-８]\d{0,2}[)）]|[+＋]?886" + Sep + @"[2-8２-８]|[0０][2-8２-８]\d{0,2}[ 　\-－–‐]|[0０][2-8２-８])(?:" + Sep + @"\d){7,8}(?!\d)", Options)]
    private static partial Regex Landline();

    /// <summary>一定要有連字號。排除 ISO、CNS 之類的標準編號。</summary>
    [GeneratedRegex(@"(?<![A-Z\d\-])(?!ISO|CNS|NFPA)(?:[A-Z]{2,3}[\-－]\d{3,4}|\d{3,4}[\-－][A-Z]{2,3}|[A-Z]\d[\-－]\d{4}|\d{4}[\-－][A-Z]\d)(?![A-Z\d\-])", Options)]
    private static partial Regex Plate();

    /// <summary>只遮門牌號碼，保留路名：地點可能影響判斷。「高速公路一號」不是門牌。</summary>
    [GeneratedRegex(@"(?<=(?<!公)路|[街巷弄段])\s*[\d一二三四五六七八九十百]+(?:\s*[之\-－]\s*[\d一二三四五六七八九十]+)?\s*號(?:\s*之\s*[\d一二三四五六七八九十]+)?(?:\s*[\d一二三四五六七八九十]+\s*樓(?:\s*之\s*[\d一二三四五六七八九十]+)?)?", Options)]
    private static partial Regex HouseNumber();
}
