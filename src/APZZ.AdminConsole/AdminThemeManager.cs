using System.Windows;

namespace APZZ.AdminConsole;

public static class AdminThemeManager
{
    private static readonly Uri DarkPaletteUri = new("pack://application:,,,/APZZAdminConsole;component/DarkPalette.xaml", UriKind.Absolute);
    private static readonly Uri LightPaletteUri = new("pack://application:,,,/APZZAdminConsole;component/LightPalette.xaml", UriKind.Absolute);

    public static string CurrentTheme { get; private set; } = "Dark";

    public static void ApplyTheme(string? themeName)
    {
        var useLight = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);
        CurrentTheme = useLight ? "Light" : "Dark";

        if (Application.Current is null) return;

        var merged = Application.Current.Resources.MergedDictionaries;
        if (merged.Count == 0) return;

        var targetUri = useLight ? LightPaletteUri : DarkPaletteUri;
        var paletteDict = new ResourceDictionary { Source = targetUri };

        if (merged[0].Source?.OriginalString.EndsWith("Palette.xaml", StringComparison.OrdinalIgnoreCase) == true)
        {
            merged[0] = paletteDict;
        }
        else
        {
            merged.Insert(0, paletteDict);
        }
    }
}
