using System.Windows.Controls;
using System.Windows.Input;
using XRay.App.ViewModels;

namespace XRay.App.Views;

public partial class FileManagerView : UserControl
{
    private string _typeSearch = string.Empty;
    private DateTime _lastTypeSearch;

    public FileManagerView() => InitializeComponent();

    private FileManagerViewModel? ViewModel => DataContext as FileManagerViewModel;

    private void OnItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsGrid.SelectedItem is FileManagerEntry item) ViewModel?.OpenCommand.Execute(item);
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ItemsGrid.SelectedItem is FileManagerEntry item)
        {
            ViewModel?.OpenCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.A: ItemsGrid.SelectAll(); break;
                case Key.C: ViewModel?.CopySelectedCommand.Execute(null); break;
                case Key.X: ViewModel?.CutSelectedCommand.Execute(null); break;
                case Key.V: ViewModel?.PasteCommand.Execute(null); break;
                case Key.Z: ViewModel?.UndoCommand.Execute(null); break;
                default: return;
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F2)
        {
            ViewModel?.RenameSelectedCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.None && e.Key >= Key.A && e.Key <= Key.Z && ViewModel is { Items.Count: > 0 } vm)
        {
            char letter = (char)('a' + (e.Key - Key.A));
            DateTime now = DateTime.UtcNow;
            bool repeat = now - _lastTypeSearch < TimeSpan.FromSeconds(1) && _typeSearch.Length == 1 && _typeSearch[0] == letter;
            _typeSearch = repeat ? letter.ToString() : now - _lastTypeSearch < TimeSpan.FromSeconds(1) ? _typeSearch + letter : letter.ToString();
            _lastTypeSearch = now;
            FileManagerEntry? match = FindNextMatch(vm, _typeSearch);
            if (match is null && _typeSearch.Length > 1)
            {
                _typeSearch = letter.ToString();
                match = FindNextMatch(vm, _typeSearch);
            }
            if (match is not null)
            {
                ItemsGrid.SelectedItem = match;
                ItemsGrid.ScrollIntoView(match);
            }
            e.Handled = true;
        }
    }

    private FileManagerEntry? FindNextMatch(FileManagerViewModel viewModel, string prefix)
    {
        int count = viewModel.Items.Count;
        int start = ItemsGrid.SelectedIndex;
        for (int offset = 1; offset <= count; offset++)
        {
            int index = (start + offset + count) % count;
            FileManagerEntry item = viewModel.Items[index];
            if (item.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return item;
        }
        return null;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ViewModel?.SetSelectedItems(ItemsGrid.SelectedItems.Cast<FileManagerEntry>());

    private void OnGridRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not System.Windows.DependencyObject source ||
            ItemsControl.ContainerFromElement(ItemsGrid, source) is not DataGridRow row || row.IsSelected) return;
        ItemsGrid.SelectedItems.Clear();
        row.IsSelected = true;
    }

    private void OnCrumbDoubleClick(object sender, MouseButtonEventArgs e)
    {
        PathBox.Focus();
        PathBox.SelectAll();
        e.Handled = true;
    }
}
