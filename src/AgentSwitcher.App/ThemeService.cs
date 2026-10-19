using System.Windows;

namespace AgentSwitcher.App;

public sealed class ThemeService
{
    public void Apply(string theme)
    {
        if (Application.Current is null) return;
        try
        {
            if (!Application.Current.Dispatcher.CheckAccess())
            {
                if (!Application.Current.Dispatcher.HasShutdownStarted)
                {
                    Application.Current.Dispatcher.BeginInvoke(() => Apply(theme));
                }
                return;
            }
            var dictionaries = Application.Current.Resources.MergedDictionaries;
            var current = dictionaries.FirstOrDefault(x => x.Source?.OriginalString.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase) == true || x.Source?.OriginalString.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase) == true);
            if (current is not null) dictionaries.Remove(current);
            dictionaries.Insert(0, new ResourceDictionary { Source = new Uri($"/AgentSwitcher;component/Themes/{(theme == "Light" ? "Light" : "Dark")}.xaml", UriKind.Relative) });
            foreach (Window window in Application.Current.Windows)
            {
                WindowTheme.Apply(window);
                if (window is MainWindow mainWindow) mainWindow.RefreshThemeVisuals();
            }
        }
        catch
        {
            // Non-critical in test / headless execution
        }
    }
}
