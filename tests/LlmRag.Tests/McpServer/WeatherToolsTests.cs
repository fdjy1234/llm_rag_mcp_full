using System.Net;
using LlmRag.McpServer.Tools;
using LlmRag.Tests.Support;

namespace LlmRag.Tests.McpServer;

public class WeatherToolsTests
{
    private const string GeocodeTaichung = """
        {"results":[{"name":"台中市","latitude":24.14,"longitude":120.68,"country":"台灣","admin1":"台中市"}]}
        """;

    private const string ForecastClear = """
        {"current_units":{"temperature_2m":"°C","wind_speed_10m":"km/h"},
         "current":{"time":"2026-12-15T20:00","temperature_2m":24.3,"weather_code":0,"wind_speed_10m":12.1}}
        """;

    [Fact]
    public async Task GetWeather_Success_ContainsCityTemperatureAndDescription()
    {
        var factory = new FakeHttpFactory()
            .On("geocoding", _ => FakeHttpFactory.Json(GeocodeTaichung))
            .On("weather", _ => FakeHttpFactory.Json(ForecastClear));
        var tools = new WeatherTools(factory);

        var text = await tools.GetWeatherAsync("台中");

        Assert.Contains("台中市", text);
        Assert.Contains("24.3", text);
        Assert.Contains("°C", text);
        Assert.Contains("晴", text);
        Assert.Contains("12.1", text);
    }

    [Fact]
    public async Task GetWeather_SendsCityAndCoordinatesToTheRightApis()
    {
        var factory = new FakeHttpFactory()
            .On("geocoding", _ => FakeHttpFactory.Json(GeocodeTaichung))
            .On("weather", _ => FakeHttpFactory.Json(ForecastClear));

        await new WeatherTools(factory).GetWeatherAsync("台中 市");

        var geo = factory.Requests[0].RequestUri!;
        Assert.Equal("/v1/search", geo.AbsolutePath);
        Assert.Contains("name=" + Uri.EscapeDataString("台中 市"), geo.Query);
        var forecast = factory.Requests[1].RequestUri!;
        Assert.Equal("/v1/forecast", forecast.AbsolutePath);
        Assert.Contains("latitude=24.14", forecast.Query);
        Assert.Contains("longitude=120.68", forecast.Query);
    }

    [Theory]
    [InlineData("""{"generationtime_ms":0.3}""")]        // Open-Meteo 查無結果時不會有 results
    [InlineData("""{"results":[]}""")]
    public async Task GetWeather_UnknownCity_ReturnsError(string geocodeBody)
    {
        var factory = new FakeHttpFactory().On("geocoding", _ => FakeHttpFactory.Json(geocodeBody));

        var text = await new WeatherTools(factory).GetWeatherAsync("不存在的城市");

        // 要提示模型改用英文名稱重試：Open-Meteo 只認英文名或完整的在地名（例如「臺中市」），查「台中」會落空
        Assert.StartsWith("錯誤：找不到城市 不存在的城市", text);
        Assert.Contains("英文", text);
    }

    [Fact]
    public async Task GetWeather_ForecastApiDown_ReturnsError()
    {
        var factory = new FakeHttpFactory()
            .On("geocoding", _ => FakeHttpFactory.Json(GeocodeTaichung))
            .On("weather", _ => FakeHttpFactory.Status(HttpStatusCode.ServiceUnavailable));

        var text = await new WeatherTools(factory).GetWeatherAsync("台中");

        Assert.StartsWith("錯誤：", text);
        Assert.Contains("503", text);
    }

    [Fact]
    public async Task GetWeather_GeocodingApiDown_ReturnsError()
    {
        var factory = new FakeHttpFactory().On("geocoding", _ => throw new HttpRequestException("refused"));

        Assert.StartsWith("錯誤：", await new WeatherTools(factory).GetWeatherAsync("台中"));
    }

    [Fact]
    public async Task GetWeather_BlankCity_ReturnsError()
    {
        var text = await new WeatherTools(new FakeHttpFactory()).GetWeatherAsync("  ");

        Assert.StartsWith("錯誤：", text);
    }

    [Theory]
    [InlineData(0, "晴")]
    [InlineData(3, "多雲")]
    [InlineData(63, "雨")]
    [InlineData(95, "雷")]
    [InlineData(1234, "未知")]
    public void DescribeWeatherCode_MapsWmoCodes(int code, string expectedPart)
    {
        Assert.Contains(expectedPart, WeatherTools.DescribeWeatherCode(code));
    }
}
