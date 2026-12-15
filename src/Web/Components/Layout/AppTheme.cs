using MudBlazor;

namespace LlmRag.Web.Components.Layout;

public static class AppTheme
{
    // 不載入外部字型（離線與 Docker 環境也能用）；中文使用系統內建的繁中字型
    private static readonly string[] FontStack =
        ["Segoe UI", "Noto Sans TC", "PingFang TC", "Microsoft JhengHei", "system-ui", "sans-serif"];

    public static readonly MudTheme Theme = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#2F5BD7",
            Secondary = "#5B6B8C",
            Background = "#F4F6FA",
            Surface = "#FFFFFF",
            AppbarBackground = "#FFFFFF",
            AppbarText = "#1B2333",
            DrawerBackground = "#FFFFFF",
            TextPrimary = "#1B2333",
            TextSecondary = "#5A6478",
            LinesDefault = "#E1E5EE",
            Success = "#1F8A5B",
            Warning = "#B26A00",
            Error = "#C4372E",
            Info = "#2F5BD7",
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#8AA9FF",
            Secondary = "#9AA7C2",
            Background = "#0E121B",
            Surface = "#161C28",
            AppbarBackground = "#161C28",
            AppbarText = "#E6EAF3",
            DrawerBackground = "#161C28",
            TextPrimary = "#E6EAF3",
            TextSecondary = "#9AA4B8",
            LinesDefault = "#273044",
            Success = "#4CC38A",
            Warning = "#F0B35A",
            Error = "#FF8A80",
            Info = "#8AA9FF",
        },
        LayoutProperties = new LayoutProperties { DefaultBorderRadius = "10px" },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = FontStack, FontSize = "0.9375rem", LineHeight = "1.6" },
            H6 = new H6Typography { FontFamily = FontStack, FontSize = "1.05rem", FontWeight = "600" },
            Button = new ButtonTypography { FontFamily = FontStack, TextTransform = "none", FontWeight = "500" },
            Caption = new CaptionTypography { FontFamily = FontStack },
        },
    };
}
