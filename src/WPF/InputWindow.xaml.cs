
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

using static mpvnet.Global;

namespace mpvnet
{
    public partial class InputWindow : Window
    {
        ICollectionView CollectionView;
        string InitialInputConfContent;

        public InputWindow()
        {
            InitializeComponent();
            DataContext = this;
            Title = I18n._("Input Editor");
            SearchControl.HintText = I18n._("Type ? to get help.");
            MenuColumn.Header = I18n._("Menu");
            InputColumn.Header = I18n._("Input");
            CommandColumn.Header = I18n._("Command");
            InitialInputConfContent = GetInputConfContent();
            SearchControl.SearchTextBox.TextChanged += SearchTextBox_TextChanged;
            DataGrid.SelectionMode = DataGridSelectionMode.Single;
            CollectionViewSource collectionViewSource = new CollectionViewSource() { Source = CommandItem.Items };
            CollectionView = collectionViewSource.View;
            CollectionView.Filter = new Predicate<object>(item => Filter((CommandItem)item));
            DataGrid.ItemsSource = CollectionView;
        }

        public Theme Theme => Theme.Current;

        void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            CollectionView.Refresh();

            if (SearchControl.SearchTextBox.Text == "?")
            {
                SearchControl.SearchTextBox.Text = "";

                Msg.ShowInfo("Filtering" + BR2 +
                    "Reduce the filter scope with:" + BR2 +
                    "i input" + BR2 +
                    "m menu" + BR2 +
                    "c command" + BR2 +
                    "If only one character is entered input search is performed.");
            }
        }

        bool Filter(CommandItem item)
        {
            if (item.Command == "")
                return false;

            string searchText = SearchControl.SearchTextBox.Text.ToLower();

            if (searchText == "" || searchText == "?")
                return true;

            if (searchText.Length == 1 && searchText[0] < 128)
                return item.Input.ToLower().Replace("ctrl+", "").Replace("shift+", "").Replace("alt+", "") == searchText;
            else if (searchText.StartsWith("i ") || searchText.StartsWith("i:"))
            {
                searchText = searchText.Substring(2).Trim();

                if (searchText.Length < 3)
                    return item.Input.ToLower().Replace("ctrl+", "").Replace("shift+", "").Replace("alt+", "").Contains(searchText);
                else
                    return item.Input.ToLower().Contains(searchText);
            }
            else if (searchText.StartsWith("m ") || searchText.StartsWith("m:"))
                return item.Path.ToLower().Contains(searchText.Substring(2).Trim());
            else if (searchText.StartsWith("c ") || searchText.StartsWith("c:"))
                return item.Command.ToLower().Contains(searchText.Substring(2).Trim());
            else if (item.Command.ToLower().Contains(searchText) ||
                     item.Path.ToLower().Contains(searchText) ||
                     item.Input.ToLower().Contains(searchText))
            {
                return true;
            }
            return false;
        }

        void ButtonClick(object sender, RoutedEventArgs e)
        {
            CommandItem item = ((Button)e.Source).DataContext as CommandItem;

            if (item is null)
                return;

            LearnWindow w = new LearnWindow();
            w.Owner = this;
            w.InputItem = item;
            w.ShowDialog();
        }

        void Window_Loaded(object sender, RoutedEventArgs e) => Keyboard.Focus(SearchControl.SearchTextBox);

        string GetInputConfContent()
        {
            var sb = new System.Text.StringBuilder();
            string headerLines = Properties.Resources.input_conf.Replace("\r\n", "\n").Replace('\r', '\n');

            foreach (string line in headerLines.Split('\n'))
            {
                string test = line.Trim();

                if (test == "")
                    continue;
                if (test.StartsWith("#"))
                    sb.AppendLine(test);
                else
                    break;
            }

            string header = sb.ToString().Trim();
            var output = new System.Text.StringBuilder();
            if (!string.IsNullOrEmpty(header))
            {
                output.Append(BR).Append(header).Append(BR2);
            }

            foreach (CommandItem item in CommandItem.Items)
            {
                string input = string.IsNullOrEmpty(item.Input) ? "_" : item.Input;
                string line = input.PadRight(10);

                if (string.IsNullOrWhiteSpace(item.Command))
                    line += " ignore";
                else
                    line += " " + item.Command.Trim();

                if (!string.IsNullOrWhiteSpace(item.Path))
                    line = line.PadRight(40) + " #menu: " + item.Path.Trim();

                output.Append(line).Append(BR);
            }

            return output.ToString();
        }

        void Window_Closed(object sender, EventArgs e)
        {
            string current = GetInputConfContent();
            if (InitialInputConfContent == current)
                return;

            try
            {
                File.WriteAllText(Core.InputConfPath, current);
                Msg.ShowInfo(I18n._("Changes will be available on next startup."));
            }
            catch (Exception ex)
            {
                App.ShowException(ex);
            }
        }

        void DataGrid_PreviewCanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            DataGrid grid = (DataGrid)sender;

            if (e.Command == DataGrid.DeleteCommand)
            {
                CommandItem selected = grid.SelectedItem as CommandItem;
                if (selected == null ||
                    Msg.ShowQuestion($"Confirm to delete: {selected.Input} ({selected.Path})") != MessageBoxResult.OK)
                    e.Handled = true;
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            if (e.Key == Key.Escape)
                Close();
        }
    }
}
