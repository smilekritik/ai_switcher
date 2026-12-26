using System.Windows;
using Microsoft.Win32;

namespace AgentSwitcher.App;

public sealed class ThemeService : IDisposable
{
    private bool _followWindows;

    public static string Resolve(string preference, Func<object?> readWindowsTheme)
    {
        if (preference is "Dark" or "Light") return preference;
        try { return readWindowsTheme() is 1 ? "Light" : "Dark"; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            return "Dark";
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is { HasShutdownStarted: false })
            dispatcher.BeginInvoke(() => { if (_followWindows) Apply("System"); });
    }

    public void Dispose()
    {
        if (_followWindows) SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _followWindows = false;
    }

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
            if (theme == "System" && !_followWindows)
            {
                SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
                _followWindows = true;
            }
            else if (theme != "System" && _followWindows) Dispose();

            var resolved = Resolve(theme, () => Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", null));
            var dictionaries = Application.Current.Resources.MergedDictionaries;
            var current = dictionaries.FirstOrDefault(x => x.Source?.OriginalString.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase) == true || x.Source?.OriginalString.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase) == true);
            if (current?.Source.OriginalString.EndsWith(resolved + ".xaml", StringComparison.OrdinalIgnoreCase) == true) return;
            var next = new ResourceDictionary { Source = new Uri($"/AgentSwitcher;component/Themes/{resolved}.xaml", UriKind.Relative) };
            if (current is null) dictionaries.Insert(0, next);
            else dictionaries[dictionaries.IndexOf(current)] = next;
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
