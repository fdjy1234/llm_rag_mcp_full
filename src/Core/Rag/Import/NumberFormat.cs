using System.Globalization;
using System.Text;

namespace LlmRag.Core.Rag.Import;

/// <summary>Word 自動編號的數字格式。沒列出的格式用阿拉伯數字。</summary>
internal static class NumberFormat
{
    public static string Format(int n, string? format) => format switch
    {
        "chineseCounting" or "chineseCountingThousand" or "taiwaneseCounting" or "taiwaneseCountingThousand"
            or "japaneseCounting" or "ideographDigital" or "taiwaneseDigital" => Chinese(n),
        "lowerLetter" => Letters(n).ToLowerInvariant(),
        "upperLetter" => Letters(n),
        "lowerRoman" => Roman(n).ToLowerInvariant(),
        "upperRoman" => Roman(n),
        _ => n.ToString(CultureInfo.InvariantCulture),
    };

    private static string Chinese(int n)
    {
        if (n is <= 0 or > 9999) return n.ToString(CultureInfo.InvariantCulture);
        const string digits = "零一二三四五六七八九";
        var sb = new StringBuilder();
        var pendingZero = false;
        foreach (var (unit, name) in new[] { (1000, "千"), (100, "百"), (10, "十"), (1, "") })
        {
            var digit = n / unit % 10;
            if (digit == 0) { pendingZero = sb.Length > 0; continue; }
            if (pendingZero) sb.Append('零');
            pendingZero = false;
            if (!(unit == 10 && digit == 1 && sb.Length == 0)) sb.Append(digits[digit]);   // 十二，不是一十二
            sb.Append(name);
        }
        return sb.ToString();
    }

    private static string Letters(int n) => n <= 0 ? "" : new string((char)('A' + (n - 1) % 26), (n - 1) / 26 + 1);

    private static string Roman(int n)
    {
        if (n is <= 0 or > 3999) return n.ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        foreach (var (value, symbol) in new[] { (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I") })
            for (; n >= value; n -= value) sb.Append(symbol);
        return sb.ToString();
    }
}
