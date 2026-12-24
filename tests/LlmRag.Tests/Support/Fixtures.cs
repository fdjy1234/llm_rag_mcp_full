namespace LlmRag.Tests.Support;

/// <summary>由 Word 與瀏覽器實際產生的檔案（內容皆為虛構）。</summary>
public static class Fixtures
{
    public static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
}
