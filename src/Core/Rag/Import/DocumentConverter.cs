using System.Text;

namespace LlmRag.Core.Rag.Import;

/// <summary>檔案本身不合規定（格式、大小、編碼、沒有文字）。此時資料庫不會有任何變動。</summary>
public class ImportException(string message) : Exception(message);

/// <summary>
/// 把上傳的檔案轉成可以切段的文字。.md 與 .txt 原樣使用；
/// .pdf 與 .docx 轉成帶標題的 Markdown，PDF 的頁與頁之間用換頁字元（\f）單獨一行隔開，讓切段時知道頁碼。
/// </summary>
public static class DocumentConverter
{
    private const int MaxTextFileMb = 2;
    private const int MaxOfficeFileMb = 20;
    private const int MaxTextLength = 5_000_000;   // 壓縮過的檔案展開後可能非常大

    public static readonly IReadOnlyList<string> Extensions = [".md", ".txt", ".pdf", ".docx"];

    /// <summary>所有格式中最大的上限；個別格式的限制由 ToText 檢查。</summary>
    public const int MaxBytes = MaxOfficeFileMb * 1024 * 1024;

    public static string ToText(string fileName, byte[] bytes)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (!Extensions.Contains(extension)) throw new ImportException("只支援 .md、.txt、.pdf 與 .docx 檔案。");

        var limitMb = extension is ".pdf" or ".docx" ? MaxOfficeFileMb : MaxTextFileMb;
        if (bytes.Length > limitMb * 1024 * 1024) throw new ImportException($"檔案超過 {limitMb} MB 上限。");

        var text = extension switch
        {
            ".pdf" => PdfConverter.Convert(bytes),
            ".docx" => DocxConverter.Convert(bytes),
            _ => DecodeUtf8(bytes),
        };
        if (string.IsNullOrWhiteSpace(text)) throw new ImportException("檔案內容是空的。");
        if (text.Length > MaxTextLength) throw new ImportException("檔案的文字內容過長（超過 500 萬字）。");
        return text;
    }

    private static string DecodeUtf8(byte[] bytes)
    {
        string content;
        try
        {
            var span = bytes.AsSpan();
            if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) span = span[3..];
            content = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(span);
        }
        catch (DecoderFallbackException)
        {
            throw new ImportException("檔案不是有效的 UTF-8 文字。");
        }

        if (content.Contains('\0'))   // PostgreSQL 的 text 欄位不接受 NUL，這代表檔案其實是二進位
            throw new ImportException("檔案不是有效的文字檔（含有二進位內容）。");
        return content;
    }
}
