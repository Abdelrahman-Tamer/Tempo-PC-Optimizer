using System;
using System.Linq;
using System.Windows;

namespace Tempo.Services
{
    /// <summary>
    /// Manages runtime Dark/Light ResourceDictionary switching without restart.
    /// </summary>
    public static class ThemeManager
    {
        public static string CurrentTheme { get; private set; } = "dark";

        public static event Action<string>? ThemeChanged;

        public static void Initialize(string? savedTheme)
        {
            string theme = string.Equals(savedTheme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
            SetTheme(theme, notify: false);
        }

        public static void SetTheme(string theme, bool notify = true)
        {
            CurrentTheme = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
            string fileName = CurrentTheme == "light" ? "Light.xaml" : "Dark.xaml";

            try
            {
                var app = Application.Current;
                if (app != null)
                {
                    string dictUriString = $"pack://application:,,,/Tempo;component/Resources/Themes/{fileName}";
                    var newDict = new ResourceDictionary { Source = new Uri(dictUriString, UriKind.RelativeOrAbsolute) };

                    var existing = app.Resources.MergedDictionaries
                        .FirstOrDefault(d => d.Source != null && d.Source.OriginalString.Contains("Resources/Themes/", StringComparison.OrdinalIgnoreCase));

                    if (existing != null)
                    {
                        int index = app.Resources.MergedDictionaries.IndexOf(existing);
                        app.Resources.MergedDictionaries[index] = newDict;
                    }
                    else
                    {
                        app.Resources.MergedDictionaries.Insert(0, newDict);
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Fallback gracefully when running headless without WPF pack URI host
            }

            if (notify)
            {
                ThemeChanged?.Invoke(CurrentTheme);
            }
        }
    }
}
