using LlmRag.Core.Advice;

namespace LlmRag.Tests.Core;

public class PersonalDataTests
{
    [Theory]
    [InlineData("身分證A123456789已核對", "身分證〔身分證字號〕已核對")]
    [InlineData("a223456780", "〔身分證字號〕")]                       // 小寫；檢查碼不對也要遮
    [InlineData("居留證 AC12345678、A812345678", "居留證 〔身分證字號〕、〔身分證字號〕")]
    [InlineData("Ａ１２３４５６７８９", "〔身分證字號〕")]
    [InlineData("手機0912345678，或 0912-345-678", "手機〔電話〕，或 〔電話〕")]
    [InlineData("0912 345 678 / 09-1234-5678 / +886 912 345 678", "〔電話〕 / 〔電話〕 / 〔電話〕")]
    [InlineData("０９１２３４５６７８", "〔電話〕")]
    [InlineData("電話-0912345678", "電話-〔電話〕")]
    [InlineData("(02)2345-6789、02-23456789、0223456789", "〔電話〕、〔電話〕、〔電話〕")]
    [InlineData("037-123456 轉 12、049-2345678、+886-2-2345-6789", "〔電話〕 轉 12、〔電話〕、〔電話〕")]
    [InlineData("寄到wang.test+1@example.com.tw。", "寄到〔電子郵件〕。")]
    [InlineData("卡號 4111-1111-1111-1111", "卡號 〔卡號〕")]
    [InlineData("車號ABC-1234與1234-AB、機車 ABC-123", "車號〔車牌〕與〔車牌〕、機車 〔車牌〕")]
    [InlineData("台北市信義區信義路五段7號12樓之3失火", "台北市信義區信義路五段〔門牌〕失火")]
    [InlineData("中山路12巷3弄5-1號", "中山路12巷3弄〔門牌〕")]
    public void Mask_KnownFormats(string text, string expected)
    {
        Assert.Equal(expected, PersonalData.Mask(text));
        Assert.Equal(expected, PersonalData.Mask(expected));   // 重複遮蔽不會再改變
    }

    [Theory]
    [InlineData("事故日期 2026-10-03，通知日期 2026/10/11 08:30")]
    [InlineData("修車估價新臺幣 1,200,000 元，保險金額 18000000 元")]
    [InlineData("酒測每公升 0.42 毫克，第三條第2項")]
    [InlineData("案件 CLM-2026-0002，保單 SIM-CAR-260815")]
    [InlineData("國道一號與高速公路1號 125 公里處追撞")]
    [InlineData("通過 ISO-9001、CNS-1234 認證")]
    public void Mask_LeavesFactsAlone(string text) => Assert.Equal(text, PersonalData.Mask(text));

    [Fact]
    public void Mask_DoesNotChangeEvaluationCases()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "eval", "advice-cases.json"))) dir = dir.Parent;
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "eval", "advice-cases.json")));

        foreach (var c in json.RootElement.EnumerateArray().Select(q => q.GetProperty("case")))
            foreach (var text in c.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("value").GetString()!)
                .Append(c.GetProperty("title").GetString()!).Append(c.GetProperty("summary").GetString()!))
                Assert.Equal(text, PersonalData.Mask(text));
    }

    [Fact]
    public void Find_ListsEachKindOnce() =>
        Assert.Equal(["身分證字號", "電話"], PersonalData.Find("A123456789，0912345678，02-23456789"));
}
