
using System.Collections.Generic;
using System.Windows.Media;

namespace mpvnet
{
    public class Theme
    {
        public string Name { get; set; }
        public Dictionary<string, string> Dictionary { get; } = new Dictionary<string, string>();

        public static List<Theme> DefaultThemes { get; set; }
        public static List<Theme> CustomThemes { get; set; }

        public static Theme Current { get; set; }

        public Brush Background { get; set; }
        public Brush Foreground { get; set; }
        public Brush Foreground2 { get; set; }
        public Brush Heading { get; set; }
        public Brush MenuBackground { get; set; }
        public Brush MenuHighlight { get; set; }

        public Brush GetBrush(string key) => new SolidColorBrush(GetColor(key));

        public Color GetColor(string key)
        {
            if (Dictionary.TryGetValue(key, out string raw))
            {
                try
                {
                    object parsed = ColorConverter.ConvertFromString(raw);
                    if (parsed is Color c)
                        return c;
                }
                catch { }
            }

            if (DefaultThemes != null && DefaultThemes.Count > 0 &&
                DefaultThemes[0].Dictionary.TryGetValue(key, out string fallback))
                return (Color)ColorConverter.ConvertFromString(fallback);

            return Colors.Black;
        }

        static bool IsValidTheme(Theme theme, Theme reference)
        {
            foreach (string key in reference.Dictionary.Keys)
            {
                if (!theme.Dictionary.TryGetValue(key, out string raw))
                {
                    Terminal.WriteError($"Theme '{theme.Name}' misses '{key}'");
                    return false;
                }

                try
                {
                    ColorConverter.ConvertFromString(raw);
                }
                catch
                {
                    Terminal.WriteError($"Theme '{theme.Name}' has invalid color '{raw}' for '{key}'");
                    return false;
                }
            }

            return true;
        }

        public static void Init(string customContent, string defaultContent, string activeTheme)
        {
            Current = null;

            DefaultThemes = Load(defaultContent);
            CustomThemes = Load(customContent);

            foreach (Theme theme in CustomThemes)
            {
                if (theme.Name == activeTheme)
                {
                    if (IsValidTheme(theme, DefaultThemes[0]))
                        Current = theme;

                    break;
                }
            }

            if (Current == null)
                foreach (Theme theme in DefaultThemes)
                    if (theme.Name == activeTheme)
                        Current = theme;

            if (Current == null)
                Current = DefaultThemes[0];

            Current.Background = Current.GetBrush("background");
            Current.Foreground = Current.GetBrush("foreground");
            Current.Foreground2 = Current.GetBrush("foreground2");
            Current.Heading = Current.GetBrush("heading");
            Current.MenuBackground = Current.GetBrush("menu-background");
            Current.MenuHighlight = Current.GetBrush("menu-highlight");
        }

        static List<Theme> Load(string content)
        {
            List<Theme> list = new List<Theme>();
            Theme theme = null;

            foreach (string currentLine in (content ?? "").Split(new [] { '\r', '\n' }))
            {
                string line = currentLine.Trim();

                if (line.StartsWith("#"))
                    continue;

                if (line.StartsWith("[") && line.EndsWith("]"))
                    list.Add(theme = new Theme() { Name = line.Substring(1, line.Length - 2).Trim() });
                else if (line.Contains("=") && theme != null)
                {
                    int eq = line.IndexOf('=');
                    string left = line.Substring(0, eq).Trim();
                    theme.Dictionary[left] = line.Substring(eq + 1).Trim();
                }
            }

            return list;
        }
    }
}
