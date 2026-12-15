using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using LlmRag.McpServer.Remote;
using ModelContextProtocol.Server;

namespace LlmRag.McpServer.Tools;

public record GeocodeResponse(List<GeocodeItem>? Results);

public record GeocodeItem(string Name, double Latitude, double Longitude, string? Country, string? Admin1);

public record ForecastResponse(
    CurrentWeather Current,
    [property: JsonPropertyName("current_units")] CurrentUnits? CurrentUnits);

public record CurrentWeather(
    string? Time,
    [property: JsonPropertyName("temperature_2m")] double Temperature,
    [property: JsonPropertyName("weather_code")] int WeatherCode,
    [property: JsonPropertyName("wind_speed_10m")] double WindSpeed);

public record CurrentUnits(
    [property: JsonPropertyName("temperature_2m")] string? Temperature,
    [property: JsonPropertyName("wind_speed_10m")] string? WindSpeed);

/// <summary>
/// 示範「呼叫第三方遠端 API」：Open-Meteo（免金鑰）。先用地名查經緯度，再查目前天氣。
/// 兩個 API 的網址都來自設定（GEOCODING_API_URL、WEATHER_API_URL），可以換成自己的服務。
/// </summary>
[McpServerToolType]
public class WeatherTools(IHttpClientFactory httpClientFactory)
{
    [McpServerTool(Name = "get_weather"), Description("查詢某個城市目前的天氣（氣溫、天氣狀況、風速）。城市請使用英文名稱。")]
    public async Task<string> GetWeatherAsync([Description("城市的英文名稱，例如 Taichung、Taipei、Tokyo")] string city, CancellationToken ct = default)
    {
        city = (city ?? "").Trim();
        if (city.Length == 0) return "錯誤：請提供城市名稱";

        var geocoding = new RemoteApiClient(httpClientFactory.CreateClient("geocoding"));
        var geo = await geocoding.GetJsonAsync<GeocodeResponse>(
            $"/v1/search?name={Uri.EscapeDataString(city)}&count=1&language=zh&format=json", ct);
        if (geo.Error is not null) return $"錯誤：查詢城市失敗（{geo.Error}）";
        var place = geo.Value!.Results?.FirstOrDefault();
        if (place is null) return $"錯誤：找不到城市 {city}。天氣服務只認得英文城市名稱，請改用英文名稱重試（例如 Taichung、Taipei、Tokyo）";

        var weather = new RemoteApiClient(httpClientFactory.CreateClient("weather"));
        var lat = place.Latitude.ToString(CultureInfo.InvariantCulture);
        var lon = place.Longitude.ToString(CultureInfo.InvariantCulture);
        var forecast = await weather.GetJsonAsync<ForecastResponse>(
            $"/v1/forecast?latitude={lat}&longitude={lon}&current=temperature_2m,weather_code,wind_speed_10m&timezone=auto", ct);
        if (forecast.Error is not null) return $"錯誤：查詢天氣失敗（{forecast.Error}）";

        var now = forecast.Value!.Current;
        var units = forecast.Value.CurrentUnits;
        var label = place.Country is null ? place.Name : $"{place.Name}（{place.Country}）";
        return $"{label}目前：{DescribeWeatherCode(now.WeatherCode)}，" +
               $"氣溫 {now.Temperature.ToString("0.#", CultureInfo.InvariantCulture)}{units?.Temperature ?? "°C"}，" +
               $"風速 {now.WindSpeed.ToString("0.#", CultureInfo.InvariantCulture)} {units?.WindSpeed ?? "km/h"}" +
               (now.Time is null ? "" : $"（觀測時間 {now.Time}）");
    }

    /// <summary>WMO 天氣代碼 → 中文說明。</summary>
    public static string DescribeWeatherCode(int code) => code switch
    {
        0 => "晴朗",
        1 => "大致晴朗",
        2 => "局部多雲",
        3 => "多雲",
        45 or 48 => "霧",
        >= 51 and <= 57 => "毛毛雨",
        >= 61 and <= 67 => "下雨",
        >= 71 and <= 77 => "下雪",
        >= 80 and <= 82 => "陣雨",
        85 or 86 => "陣雪",
        95 => "雷雨",
        96 or 99 => "雷雨伴隨冰雹",
        _ => $"未知天氣（代碼 {code}）",
    };
}
