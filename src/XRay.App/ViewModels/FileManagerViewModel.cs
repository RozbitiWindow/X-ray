using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XRay.App.Services;
using XRay.Core.Duplicates;
using XRay.Core.Scanning;

namespace XRay.App.ViewModels;

public sealed record FileManagerEntry(string Name, string FullPath, bool IsDirectory, bool IsLink, long Size, DateTime Modified)
{
    public string SizeText => IsDirectory ? "—" : Format.Size(Size);
    public string TypeText => IsDirectory ? (IsLink ? "Folder shortcut" : "Folder") : Path.GetExtension(Name).TrimStart('.').ToUpperInvariant() is { Length: > 0 } ext ? $"{ext} file" : "File";
    public string ModifiedText => Format.Date(Modified);
    public string Glyph => IsDirectory ? "" : "";
}

public sealed record FilePathSegment(string Name, string FullPath, bool IsRoot = false);

public sealed partial class FileManagerViewModel : PageViewModel
{
    private readonly DialogService _dialogs;
    private readonly IDirectoryScanner _scanner;
    private readonly AppLifetime _lifetime;
    private readonly IFileRecycler _recycler;
    private readonly IDirectoryReader _reader = FileSystemDirectoryReader.Instance;
    private readonly List<FileManagerEntry> _allItems = [];
    private readonly Stack<string> _back = new();
    private readonly Stack<UndoRecord> _undo = new();
    private int _loadId;
    private bool _resettingFilters;

    [ObservableProperty] private string _currentPath;
    [ObservableProperty] private string _filterName = string.Empty;
    [ObservableProperty] private string _filterExtensions = string.Empty;
    [ObservableProperty] private string _minimumSizeMb = string.Empty;
    [ObservableProperty] private string _maximumSizeMb = string.Empty;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _isLoading;

    public ObservableCollection<FilePathSegment> Breadcrumbs { get; } = [];
    public ObservableCollection<FileManagerEntry> SelectedEntries { get; } = [];

    public FileManagerViewModel(SettingsService settings, DialogService dialogs, IDirectoryScanner scanner, AppLifetime lifetime, IFileRecycler recycler)
    {
        _dialogs = dialogs;
        _scanner = scanner;
        _lifetime = lifetime;
        _recycler = recycler;
        _currentPath = settings.DefaultScanPath;
    }

    public override string Title => "File Manager";
    public override string Glyph => "";
    public ObservableCollection<FileManagerEntry> Items { get; } = [];
    public override void OnActivated() { if (Items.Count == 0) _ = NavigateToAsync(CurrentPath, false); }

    [RelayCommand]
    private async Task Navigate() => await NavigateToAsync(CurrentPath, true);

    [RelayCommand]
    private async Task NavigateBreadcrumb(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path)) await NavigateToAsync(path, true);
    }

    [RelayCommand]
    private async Task Refresh() => await NavigateToAsync(CurrentPath, false);

    [RelayCommand]
    private async Task GoUp()
    {
        DirectoryInfo? parent = Directory.GetParent(CurrentPath);
        if (parent is not null) await NavigateToAsync(parent.FullName, true);
    }

    [RelayCommand]
    private async Task GoBack()
    {
        if (_back.TryPop(out string? path)) await NavigateToAsync(path, false);
    }

    [RelayCommand]
    private void Browse()
    {
        string? path = _dialogs.PickFolder(CurrentPath, "Choose a folder to browse");
        if (path is not null) { CurrentPath = path; _ = NavigateToAsync(path, true); }
    }

    private void ApplyFilters()
    {
        IEnumerable<FileManagerEntry> filtered = _allItems;
        if (!string.IsNullOrWhiteSpace(FilterName)) filtered = filtered.Where(x => x.Name.Contains(FilterName.Trim(), StringComparison.OrdinalIgnoreCase));
        string[] extensions = FilterExtensions.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.StartsWith('.') ? x : "." + x).ToArray();
        if (extensions.Length > 0) filtered = filtered.Where(x => x.IsDirectory || extensions.Contains(Path.GetExtension(x.Name), StringComparer.OrdinalIgnoreCase));
        if (double.TryParse(MinimumSizeMb, NumberStyles.Number, CultureInfo.CurrentCulture, out double min) && min >= 0) filtered = filtered.Where(x => x.IsDirectory || x.Size >= min * 1024 * 1024);
        if (double.TryParse(MaximumSizeMb, NumberStyles.Number, CultureInfo.CurrentCulture, out double max) && max >= 0) filtered = filtered.Where(x => x.IsDirectory || x.Size <= max * 1024 * 1024);
        Items.Clear();
        foreach (FileManagerEntry item in filtered.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)) Items.Add(item);
        StatusMessage = $"{Items.Count:N0} items";
    }

    partial void OnFilterNameChanged(string value) => ApplyFiltersUnlessResetting();
    partial void OnFilterExtensionsChanged(string value) => ApplyFiltersUnlessResetting();
    partial void OnMinimumSizeMbChanged(string value) => ApplyFiltersUnlessResetting();
    partial void OnMaximumSizeMbChanged(string value) => ApplyFiltersUnlessResetting();

    private void ApplyFiltersUnlessResetting()
    {
        if (!_resettingFilters) ApplyFilters();
    }

    [RelayCommand]
    private void ResetFilters()
    {
        _resettingFilters = true;
        FilterName = FilterExtensions = MinimumSizeMb = MaximumSizeMb = string.Empty;
        _resettingFilters = false;
        ApplyFilters();
    }

    public void SetSelectedItems(IEnumerable<FileManagerEntry> items)
    {
        SelectedEntries.Clear();
        foreach (FileManagerEntry item in items) SelectedEntries.Add(item);
        OpenSelectedCommand.NotifyCanExecuteChanged();
        RenameSelectedCommand.NotifyCanExecuteChanged();
        PropertiesSelectedCommand.NotifyCanExecuteChanged();
        CopySelectedCommand.NotifyCanExecuteChanged();
        CutSelectedCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void DeleteSelected()
    {
        FileManagerEntry[] selected = SelectedEntries.ToArray();
        if (selected.Length == 0) return;

        var detail = new StringBuilder();
        foreach (FileManagerEntry item in selected.Take(300)) detail.AppendLine(item.FullPath);
        if (selected.Length > 300) detail.AppendLine($"… and {selected.Length - 300} more");

        if (!_dialogs.Confirm(
                $"Delete {selected.Length} selected item(s)?",
                $"Move {selected.Length} item(s) to the Recycle Bin? You can restore them from the Recycle Bin until it is emptied.",
                "Delete", detail.ToString(), destructive: true)) return;

        var recycled = new List<string>();
        var failed = new List<string>();
        foreach (FileManagerEntry item in selected)
        {
            try
            {
                if (!PathExists(item.FullPath)) throw new FileNotFoundException("The item no longer exists.", item.FullPath);
                _recycler.Recycle(item.FullPath);
                if (PathExists(item.FullPath)) throw new IOException("Windows did not move the item to the Recycle Bin.");
                recycled.Add(item.FullPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                failed.Add($"{item.FullPath}\n    {ex.Message}");
            }
        }

        if (recycled.Count > 0)
        {
            _undo.Clear();
            UndoCommand.NotifyCanExecuteChanged();
            StatusMessage = $"Moved {recycled.Count} item(s) to the Recycle Bin.";
            _ = NavigateToAsync(CurrentPath, false);
        }
        if (failed.Count > 0)
            _dialogs.ShowInfo($"{failed.Count} item(s) were not deleted", "These items were left in place.", string.Join(Environment.NewLine + Environment.NewLine, failed.Take(100)));
    }

    [RelayCommand]
    private async Task Open(FileManagerEntry? item)
    {
        if (item is null) return;
        if (item.IsDirectory)
        {
            if (!item.IsLink) await NavigateToAsync(item.FullPath, true);
            else _dialogs.ShowInfo("Folder shortcut", "This folder is a link, so X-RAY will not follow it.", item.FullPath);
            return;
        }
        try { Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { _dialogs.ShowError("Could not open file", item.FullPath, ex.Message); }
    }

    private bool HasSelection() => SelectedEntries.Count > 0;
    private bool HasOneSelection() => SelectedEntries.Count == 1;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task OpenSelected() => await Open(SelectedEntries.FirstOrDefault());

    [RelayCommand(CanExecute = nameof(HasOneSelection))]
    private void RenameSelected()
    {
        FileManagerEntry? item = SelectedEntries.FirstOrDefault();
        if (item is null) return;
        string? name = _dialogs.PromptText("Rename", "Enter a new name:", item.Name);
        if (string.IsNullOrWhiteSpace(name) || string.Equals(name, item.Name, StringComparison.Ordinal)) return;
        if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
        {
            _dialogs.ShowError("Invalid name", "Enter a valid file or folder name.");
            return;
        }

        string destination = Path.Combine(CurrentPath, name);
        if (PathExists(destination)) { _dialogs.ShowError("Name already exists", "A file or folder with that name already exists.", destination); return; }
        try
        {
            MovePath(item.FullPath, destination);
            PushUndo(new UndoRecord($"Rename {item.Name}", [(destination, item.FullPath)], []));
            _ = NavigateToAsync(CurrentPath, false);
        }
        catch (Exception ex) when (IsFileError(ex)) { _dialogs.ShowError("Could not rename item", item.FullPath, ex.Message); }
    }

    [RelayCommand(CanExecute = nameof(HasOneSelection))]
    private async Task PropertiesSelected()
    {
        FileManagerEntry? item = SelectedEntries.FirstOrDefault();
        if (item is null) return;
        try
        {
            FileSystemInfo info = item.IsDirectory ? new DirectoryInfo(item.FullPath) : new FileInfo(item.FullPath);
            info.Refresh();
            string size;
            string contents = string.Empty;
            bool incomplete = false;
            if (item.IsDirectory)
            {
                StatusMessage = $"Calculating properties for {item.Name}…";
                ScanResult result = await _scanner.ScanAsync(item.FullPath, null, null, _lifetime.Stopping);
                size = Format.Size(result.Root.Size);
                contents = $"{Environment.NewLine}Contains: {Format.Count(result.Root.FileCount)} files, {Format.Count(result.Root.DirectoryCount)} folders";
                incomplete = result.IsIncomplete;
            }
            else size = Format.Size(((FileInfo)info).Length);
            string details = $"Path: {info.FullName}{Environment.NewLine}Type: {(item.IsDirectory ? "Folder" : info.Extension.ToUpperInvariant() + " file")}{Environment.NewLine}Size: {size}{(incomplete ? " (partial; some items could not be read)" : string.Empty)}{contents}{Environment.NewLine}Created: {Format.Date(info.CreationTimeUtc)}{Environment.NewLine}Modified: {Format.Date(info.LastWriteTimeUtc)}{Environment.NewLine}Accessed: {Format.Date(info.LastAccessTimeUtc)}{Environment.NewLine}Attributes: {info.Attributes}";
            _dialogs.ShowInfo($"Properties — {item.Name}", item.FullPath, details);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsFileError(ex)) { _dialogs.ShowError("Could not read properties", item.FullPath, ex.Message); }
        finally { StatusMessage = $"{Items.Count:N0} items"; }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void CopySelected() => SetClipboard(move: false);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void CutSelected() => SetClipboard(move: true);

    private void SetClipboard(bool move)
    {
        try
        {
            var files = new StringCollection();
            files.AddRange(SelectedEntries.Select(x => x.FullPath).ToArray());
            var data = new DataObject();
            data.SetFileDropList(files);
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(move ? 2 : 1)));
            Clipboard.SetDataObject(data, true);
            StatusMessage = move ? $"{files.Count} item(s) cut." : $"{files.Count} item(s) copied.";
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            _dialogs.ShowError("Clipboard unavailable", "X-RAY could not access the clipboard.", ex.Message);
        }
    }

    [RelayCommand]
    private async Task Paste()
    {
        IDataObject? data = null;
        try { data = Clipboard.GetDataObject(); }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        { _dialogs.ShowError("Clipboard unavailable", "X-RAY could not access the clipboard.", ex.Message); return; }
        if (data is null || !data.GetDataPresent(DataFormats.FileDrop)) return;
        string[] sources = data.GetData(DataFormats.FileDrop) switch
        {
            string[] array => array,
            StringCollection collection => collection.Cast<string>().ToArray(),
            _ => [],
        };
        if (sources.Length == 0) return;

        bool move = IsMoveDrop(data);
        var operations = new List<(string Source, string Destination)>();
        foreach (string source in sources.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!PathExists(source)) { _dialogs.ShowError("Item not found", "A clipboard item no longer exists.", source); return; }
            string destination = Path.Combine(CurrentPath, Path.GetFileName(Path.TrimEndingDirectorySeparator(source)));
            string fullSource = Path.GetFullPath(source);
            string fullDestination = Path.GetFullPath(destination);
            if (string.Equals(fullSource, fullDestination, StringComparison.OrdinalIgnoreCase) ||
                (Directory.Exists(source) && fullDestination.StartsWith(fullSource.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            { _dialogs.ShowError("Invalid destination", "An item cannot be pasted into itself or its own subfolder.", source); return; }
            if (PathExists(destination)) { _dialogs.ShowError("Destination already exists", "X-RAY will not overwrite an existing item.", destination); return; }
            operations.Add((source, destination));
        }

        try
        {
            await Task.Run(() => ExecutePaste(operations, move));
            if (move) PushUndo(new UndoRecord("Move items", operations.Select(x => (x.Destination, x.Source)).ToArray(), []));
            else PushUndo(new UndoRecord("Copy items", [], operations.Select(x => x.Destination).ToArray()));
            await NavigateToAsync(CurrentPath, false);
        }
        catch (Exception ex) when (IsFileError(ex)) { _dialogs.ShowError("Paste failed", "X-RAY could not complete the file operation.", ex.Message); }
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task Undo()
    {
        if (!_undo.TryPeek(out UndoRecord? action)) return;
        try
        {
            if (action.Moves.Length > 0)
            {
                foreach ((string current, string original) in action.Moves)
                    if (!PathExists(current) || PathExists(original)) throw new IOException($"Cannot undo because a path changed or now exists: {original}");
                await Task.Run(() => MoveMany(action.Moves));
            }
            else
            {
                foreach (string path in action.Created)
                    if (PathExists(path)) await Task.Run(() => DeletePath(path));
            }
            _undo.Pop();
            StatusMessage = $"Undid {action.Description}.";
            await NavigateToAsync(CurrentPath, false);
        }
        catch (Exception ex) when (IsFileError(ex)) { _dialogs.ShowError("Undo failed", "X-RAY could not undo the last operation.", ex.Message); }
        finally { UndoCommand.NotifyCanExecuteChanged(); }
    }

    private bool CanUndo() => _undo.Count > 0;

    private void PushUndo(UndoRecord action)
    {
        _undo.Push(action);
        UndoCommand.NotifyCanExecuteChanged();
    }

    private static bool IsMoveDrop(IDataObject data)
    {
        object? value = data.GetData("Preferred DropEffect");
        byte[]? bytes = value switch { byte[] array => array, MemoryStream stream => stream.ToArray(), _ => null };
        return bytes is { Length: >= 4 } && (BitConverter.ToInt32(bytes, 0) & 2) != 0;
    }

    private static void ExecutePaste(IReadOnlyList<(string Source, string Destination)> operations, bool move)
    {
        var completed = new List<(string Source, string Destination)>();
        try
        {
            foreach ((string source, string destination) in operations)
            {
                if (move) MovePath(source, destination);
                else CopyPath(source, destination);
                completed.Add((source, destination));
            }
        }
        catch
        {
            foreach ((string source, string destination) in completed.AsEnumerable().Reverse())
                try { if (move) MovePath(destination, source); else DeletePath(destination); }
                catch (Exception ex) when (IsFileError(ex)) { }
            throw;
        }
    }

    private static void MoveMany(IReadOnlyList<(string Source, string Destination)> operations)
    {
        var completed = new List<(string Source, string Destination)>();
        try
        {
            foreach ((string source, string destination) in operations) { MovePath(source, destination); completed.Add((source, destination)); }
        }
        catch
        {
            foreach ((string source, string destination) in completed.AsEnumerable().Reverse())
                try { MovePath(destination, source); }
                catch (Exception ex) when (IsFileError(ex)) { }
            throw;
        }
    }

    private static void MovePath(string source, string destination)
    {
        if (string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(source)) Directory.Move(source, destination); else File.Move(source, destination);
            return;
        }
        CopyPath(source, destination);
        try { DeletePath(source); }
        catch { DeletePath(destination); throw; }
    }

    private static void CopyPath(string source, string destination)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Copying links is not supported: {source}");
        if (!Directory.Exists(source)) { File.Copy(source, destination, overwrite: false); return; }
        string staging = Path.Combine(Path.GetDirectoryName(destination)!, $".xray-copy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            foreach (string child in Directory.EnumerateFileSystemEntries(source))
                CopyPath(child, Path.Combine(staging, Path.GetFileName(child)));
            Directory.Move(staging, destination);
        }
        catch
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception ex) when (IsFileError(ex)) { }
            throw;
        }
    }

    private static void DeletePath(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    private sealed record UndoRecord(string Description, (string Source, string Destination)[] Moves, string[] Created);

    private async Task NavigateToAsync(string path, bool remember)
    {
        path = path.Trim().Trim('"');
        int loadId = ++_loadId;
        if (!Directory.Exists(path)) { IsLoading = false; StatusMessage = $"Folder not found or unavailable: {path}"; return; }
        IsLoading = true;
        StatusMessage = "Loading folder…";
        try
        {
            FileManagerEntry[] entries = await Task.Run(() => _reader.Read(path).Select(entry =>
            {
                string fullPath = Path.Combine(path, entry.Name);
                bool link = entry.IsDirectory && _reader.IsLink(fullPath);
                return new FileManagerEntry(entry.Name, fullPath, entry.IsDirectory, link, entry.Length, entry.LastWriteTimeUtc);
            }).ToArray());
            if (loadId != _loadId) return;
            if (remember && !string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase)) _back.Push(CurrentPath);
            CurrentPath = path;
            UpdateBreadcrumbs(path);
            _allItems.Clear();
            _allItems.AddRange(entries);
            ApplyFilters();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (loadId == _loadId) StatusMessage = $"Could not read folder: {ex.Message}";
        }
        finally { if (loadId == _loadId) IsLoading = false; }
    }

    private void UpdateBreadcrumbs(string path)
    {
        Breadcrumbs.Clear();
        string root = Path.GetPathRoot(path) ?? path;
        Breadcrumbs.Add(new FilePathSegment(root.TrimEnd(Path.DirectorySeparatorChar) is { Length: > 0 } label ? label : root, root, true));
        string current = root;
        foreach (string part in path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            Breadcrumbs.Add(new FilePathSegment(part, current));
        }
    }
}
