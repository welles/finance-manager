using MudBlazor;

namespace FinanceManager.Web.Components.Layout;

internal static class AppTheme
{
    public static readonly MudTheme Theme = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#00796b",
            Secondary = "#5c6bc0",
            AppbarBackground = "#ffffff",
            AppbarText = "#1f2933",
            Background = "#f5f7f8",
            Success = "#2e7d32",
            Error = "#c62828",
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#4db6ac",
            Secondary = "#9fa8da",
            AppbarBackground = "#1e1e24",
            Background = "#121216",
            Surface = "#1e1e24",
            DrawerBackground = "#1e1e24",
            Success = "#66bb6a",
            Error = "#ef5350",
        },
        LayoutProperties = new LayoutProperties { DefaultBorderRadius = "10px" },
    };
}
