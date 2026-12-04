
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

using DynamicGUI;

using static mpvnet.Global;

namespace mpvnet
{
    public partial class ConfWindow : Window
    {
        List<SettingBase> SettingsDefinitions = Conf.LoadConf(Properties.Resources.editor_conf.TrimEnd());
        List<ConfItem> ConfItems = new List<ConfItem>();
        public ObservableCollection<string> FilterStrings { get; } = new ObservableCollection<string>();
        string InitialContent;
        string ThemeConf = GetThemeConf();
        string InitialLanguage = App.LanguagePreference;
        const string ExclusiveFilterToken = "mpvnet:";

        public ConfWindow()
        {
            InitializeComponent();
            DataContext = this;
            Title = I18n._("Config Editor");
            SearchControl.HintText = I18n._("Find a setting");
            ShowMpvNetSpecific.Text = I18n._("Exclusive options");
            PreviewTextBlock.Text = I18n._("Preview mpv.conf");
            SearchControl.SearchTextBox.TextChanged += SearchTextBox_TextChanged;
            LoadConf(Core.ConfPath);
            LoadConf(App.ConfPath);
            LoadSettings();
            InitialContent = GetCompareString();

            string initialSearch = App.Settings.ConfigEditorSearch ?? "";
            string trimmedCategory = initialSearch.TrimEnd(':');

            if (string.IsNullOrWhiteSpace(initialSearch) ||
                (initialSearch.EndsWith(":") && initialSearch != ExclusiveFilterToken && !FilterStrings.Contains(trimmedCategory)))
            {
                if (FilterStrings.Count > 0)
                    initialSearch = FilterStrings[0] + ":";
            }

            SearchControl.Text = initialSearch;
            if (initialSearch.EndsWith(":") && FilterStrings.Contains(initialSearch.TrimEnd(':')))
                FilterListBox.SelectedItem = initialSearch.TrimEnd(':');
        }

        static string GetThemeConf() => App.IsDarkMode + App.DarkTheme + App.LightTheme;

        public Theme Theme => Theme.Current;

        void LoadSettings()
        {
            foreach (SettingBase setting in SettingsDefinitions)
            {
                setting.StartValue = setting.Value;

                if (!FilterStrings.Contains(setting.Filter))
                    FilterStrings.Add(setting.Filter);

                foreach (ConfItem confItem in ConfItems)
                {
                    if (setting.Name == confItem.Name && confItem.Section == "" && !confItem.IsSectionItem)
                    {
                        setting.Value = confItem.Value.Trim('\'', '"');
                        setting.StartValue = setting.Value;
                        setting.ConfItem = confItem;
                        confItem.SettingBase = setting;
                    }
                }

                switch (setting)
                {
                    case StringSetting s:
                        MainStackPanel.Children.Add(new StringSettingControl(s) { Visibility = Visibility.Collapsed });
                        break;
                    case OptionSetting s:
                        MainStackPanel.Children.Add(new OptionSettingControl(s) { Visibility = Visibility.Collapsed });
                        break;
                }
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            App.Settings.ConfigEditorSearch = SearchControl.Text;

            if (InitialContent == GetCompareString())
                return;

            try
            {
                File.WriteAllText(Core.ConfPath, GetContent("mpv"));
                File.WriteAllText(App.ConfPath, GetContent("mpvnet"));
            }
            catch (Exception ex)
            {
                App.ShowException(ex);
                return;
            }

            foreach (SettingBase item in SettingsDefinitions)
            {
                if (item.Value != item.StartValue)
                {
                    if (item.File == "mpv")
                    {
                        if (string.IsNullOrEmpty(item.Value) && string.IsNullOrEmpty(item.Default))
                            Core.Conf.Remove(item.Name);
                        else
                            Core.Conf[item.Name] = item.Value ?? "";

                        Core.ProcessProperty(item.Name, item.Value ?? "");
                        if (!string.IsNullOrEmpty(item.Value) || item.Type == "string" || item.Type == "folder")
                            Core.SetPropertyString(item.Name, item.Value ?? "");
                    }
                    else if (item.File == "mpvnet")
                    {
                        App.Conf[item.Name] = item.Value ?? "";
                        App.ProcessProperty(item.Name, item.Value ?? "", true);
                    }
                }
            }

            App.InitTheme();
            App.UpdateWpfColors();

            if (ThemeConf != GetThemeConf() || InitialLanguage != App.LanguagePreference)
                Msg.ShowInfo(I18n._("Changed theme or language settings require mpv.net to be restarted."));
        }

        string GetCompareString()
        {
            return string.Join("", SettingsDefinitions.Select(item => item.Name + item.Value).ToArray());
        }

        void LoadConf(string file)
        {
            if (!File.Exists(file))
                return;

            string comment = "";
            string section = "";

            bool isSectionItem = false;

            foreach (string currentLine in File.ReadAllLines(file))
            {
                string line = currentLine.Trim();

                if (line == "")
                {
                    comment += "\r\n";
                }
                else if (line.StartsWith("#"))
                {
                    comment += line.Trim() + "\r\n";
                }
                else if (line.StartsWith("[") && line.Contains("]"))
                {
                    if (!isSectionItem && comment != "" && comment != "\r\n")
                        ConfItems.Add(new ConfItem() {
                            Comment = comment, File = Path.GetFileNameWithoutExtension(file)});

                    section = line.Substring(0, line.IndexOf("]") + 1);
                    comment = "";
                    isSectionItem = true;
                }
                else
                {
                    ConfItem item = new ConfItem();
                    item.File = Path.GetFileNameWithoutExtension(file);
                    item.IsSectionItem = isSectionItem;
                    item.Comment = comment;
                    comment = "";
                    item.Section = section;
                    section = "";

                    int commentIdx = FindInlineCommentIndex(line);
                    if (commentIdx >= 0)
                    {
                        item.LineComment = line.Substring(commentIdx).Trim();
                        line = line.Substring(0, commentIdx).Trim();
                    }

                    int pos = line.IndexOf('=');
                    if (pos >= 0)
                    {
                        string left = line.Substring(0, pos).Trim().TrimStart('-').ToLower();
                        string right = line.Substring(pos + 1).Trim();

                        if (left == "fs")
                            left = "fullscreen";

                        if (left == "loop")
                            left = "loop-file";

                        item.Name = left;
                        item.Value = right;
                    }
                    else
                    {
                        string flag = line.Trim().TrimStart('-');
                        if (flag.StartsWith("no-", StringComparison.OrdinalIgnoreCase))
                        {
                            item.Name = flag.Substring(3).ToLower();
                            item.Value = "no";
                        }
                        else
                        {
                            string left = flag.ToLower();
                            if (left == "fs") left = "fullscreen";
                            if (left == "loop") left = "loop-file";
                            item.Name = left;
                            item.Value = "yes";
                        }
                    }

                    if (!string.IsNullOrEmpty(item.Name))
                        ConfItems.Add(item);
                }
            }
        }

        static int FindInlineCommentIndex(string line)
        {
            bool inSingle = false;
            bool inDouble = false;

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '\'' && !inDouble)
                    inSingle = !inSingle;
                else if (c == '"' && !inSingle)
                    inDouble = !inDouble;
                else if (c == '#' && !inSingle && !inDouble)
                {
                    if (i > 0 && char.IsWhiteSpace(line[i - 1]))
                        return i;
                }
            }

            return -1;
        }

        string GetContent(string filename)
        {
            StringBuilder sb = new StringBuilder();
            List<string> namesWritten = new List<string>();

            foreach (ConfItem item in ConfItems)
            {
                if (filename != item.File || item.Section != "" || item.IsSectionItem)
                    continue;

                if (item.Comment != "")
                    sb.Append(item.Comment);

                if (item.SettingBase == null)
                {
                    if (item.Name != "")
                    {
                        sb.Append(item.Name + " = " + item.Value);

                        if (item.LineComment != "")
                            sb.Append(" " + item.LineComment);

                        sb.AppendLine();
                        namesWritten.Add(item.Name);
                    }
                }
                else if ((item.SettingBase.Value ?? "") != item.SettingBase.Default)
                {
                    string value;

                    if (item.SettingBase.Type == "string" ||
                        item.SettingBase.Type == "folder" ||
                        item.SettingBase.Type == "color")

                        value = "'" + item.SettingBase.Value + "'";
                    else
                        value = item.SettingBase.Value;

                    sb.Append(item.Name + " = " + value);

                    if (item.LineComment != "")
                        sb.Append(" " + item.LineComment);

                    sb.AppendLine();
                    namesWritten.Add(item.Name);
                }
            }

            if (!sb.ToString().Contains("# Editor"))
                sb.AppendLine("# Editor");

            foreach (SettingBase setting in SettingsDefinitions)
            {
                if (filename != setting.File || namesWritten.Contains(setting.Name))
                    continue;

                if ((setting.Value ?? "") != setting.Default)
                {
                    string value;

                    if (setting.Type == "string" ||
                        setting.Type == "folder" ||
                        setting.Type == "color")

                        value = "'" + setting.Value + "'";
                    else
                        value = setting.Value;

                    sb.AppendLine(setting.Name + " = " + value);
                }
            }

            foreach (ConfItem item in ConfItems)
            {
                if (filename != item.File || (item.Section == "" && !item.IsSectionItem))
                    continue;

                if (item.Section != "")
                {
                    if (!sb.ToString().EndsWith("\r\n\r\n"))
                        sb.AppendLine();

                    sb.AppendLine(item.Section);
                }

                if (item.Comment != "")
                    sb.Append(item.Comment);

                sb.Append(item.Name + " = " + item.Value);

                if (item.LineComment != "")
                    sb.Append(" " + item.LineComment);

                sb.AppendLine();
                namesWritten.Add(item.Name);
            }

            return "\r\n" + sb.ToString().Trim() + "\r\n";
        }

        void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            string activeFilter = "";
            string searchText = SearchControl.Text;

            if (searchText == ExclusiveFilterToken)
            {
                foreach (UIElement i in MainStackPanel.Children)
                    if ((i as ISettingControl).SettingBase.File == "mpvnet")
                        i.Visibility = Visibility.Visible;
                    else
                        i.Visibility = Visibility.Collapsed;

                FilterListBox.SelectedItem = null;
                MainScrollViewer.ScrollToTop();
                return;
            }

            foreach (string i in FilterStrings)
                if (searchText == i + ":")
                    activeFilter = i;

            if (activeFilter == "")
            {
                foreach (UIElement i in MainStackPanel.Children)
                    if (searchText.Length > 0 && (i as ISettingControl).Contains(searchText))
                        i.Visibility = Visibility.Visible;
                    else
                        i.Visibility = Visibility.Collapsed;

                FilterListBox.SelectedItem = null;
            }
            else
                foreach (UIElement i in MainStackPanel.Children)
                    if ((i as ISettingControl).SettingBase.Filter == activeFilter)
                        i.Visibility = Visibility.Visible;
                    else
                        i.Visibility = Visibility.Collapsed;

            MainScrollViewer.ScrollToTop();
        }
        
        void ConfWindow1_Loaded(object sender, RoutedEventArgs e)
        {
            SearchControl.SearchTextBox.SelectAll();
            Keyboard.Focus(SearchControl.SearchTextBox);

            foreach (var i in MainStackPanel.Children.OfType<StringSettingControl>())
                i.Update();
        }

        void FilterListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.AddedItems.Count > 0)
                SearchControl.Text = e.AddedItems[0] + ":";
        }

        void PreviewTextBlock_MouseUp(object sender, MouseButtonEventArgs e) => Msg.ShowInfo(GetContent("mpv"));

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            if (e.Key == Key.Escape)
                Close();
        }

        void ShowMpvNetSpecific_MouseUp(object sender, MouseButtonEventArgs e) => SearchControl.Text = ExclusiveFilterToken;
    }
}
