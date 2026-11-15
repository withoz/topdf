using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace Topdf;

public partial class OpenDocumentWindow : Window
{
    sealed record FileFilter(string Label, string Pattern);
    sealed record Location(string Label, string Path, bool IsDrive = false, BitmapSource? Icon = null)
    {
        public string Section => IsDrive ? "드라이브" : "즐겨찾기";
    }
    sealed record Entry(string Path, string Name, bool IsFolder, DateTime? Modified, long? Size, BitmapSource? Icon)
    {
        public string Type => IsFolder ? "파일 폴더" : System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
        public string SizeLabel => Size is long bytes ? $"{Math.Ceiling(bytes / 1024d):N0} KB" : "";
    }

    readonly ConcurrentDictionary<(bool IsFolder, string Extension), BitmapSource?> fileIcons = new();
    string? directory;
    readonly Stack<string> backHistory = new();
    readonly Stack<string> forwardHistory = new();
    CancellationTokenSource? pendingPreview;
    CancellationTokenSource? pendingDirectory;
    readonly PdfViewportWorker previewWorker = new(preview: true);
    bool closed;
    bool copying;
    public string[] FileNames { get; private set; } = [];
    public string? CurrentDirectory => directory;

    public OpenDocumentWindow(string filter, string initialDirectory)
    {
        InitializeComponent();
        MouseNavigation.Attach(this, NavigateWithMouse);
        var tokens = filter.Split('|');
        Filter.ItemsSource = tokens.Chunk(2).Select(pair => new FileFilter(pair[0], pair[1])).ToArray();
        Filter.SelectedIndex = 0;
        UpdateNavigation();
        Loaded += async (_, _) => {
            previewWorker.WarmUp();
            await Task.WhenAll(LoadDirectoryAsync(initialDirectory), LoadLocationsAsync());
        };
        Closed += (_, _) => {
            closed = true;
            pendingDirectory?.Cancel();
            pendingPreview?.Cancel();
            previewWorker.Dispose();
        };
    }

    async Task LoadLocationsAsync()
    {
        var locations = await Task.Run(() => {
            var quickAccess = WindowsQuickAccess.ReadFolders();
            Location[] fallback = [
            new Location("바탕 화면", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            new Location("다운로드", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")),
            new Location("문서", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            new Location("사진", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures))
            ];
            var shortcuts = quickAccess.Length == 0 ? fallback : quickAccess.Select(folder => new Location(folder.Label, folder.Path));
            return shortcuts.Where(location => !string.IsNullOrWhiteSpace(location.Path))
                .DistinctBy(location => Path.TrimEndingDirectorySeparator(location.Path), StringComparer.OrdinalIgnoreCase)
                .Concat(DriveInfo.GetDrives().Select(drive => new Location(drive.Name, drive.Name, IsDrive: true)))
                .ToArray();
        });
        if (closed) return;
        var items = new ObservableCollection<Location>(locations);
        var view = new ListCollectionView(items);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Location.Section)));
        Locations.ItemsSource = view;
        await Task.WhenAll(locations.Select(async (location, index) => {
            var icon = await Task.Run(() => location.IsDrive
                ? WindowsShellIcons.ForDrive(location.Path)
                : WindowsShellIcons.ForPath(location.Path));
            if (!closed && icon != null) items[index] = location with { Icon = icon };
        }));
    }

    async Task<bool> LoadDirectoryAsync(string path, bool recordHistory = true)
    {
        if (closed) return false;
        pendingDirectory?.Cancel();
        using var request = new CancellationTokenSource();
        pendingDirectory = request;
        UpdateNavigation();
        Status.Text = "폴더를 불러오는 중…";
        try
        {
            path = path.Trim().Trim('"').Replace('/', '\\');
            var server = path.TrimEnd('\\');
            var isServer = WindowsNetworkShares.IsServer(server);
            path = isServer ? server : Path.GetFullPath(path);
            var pattern = ((FileFilter)Filter.SelectedItem).Pattern.Split(';');
            var entries = await Task.Run(() => (isServer
                ? WindowsNetworkShares.Enumerate(path, request.Token).Select(name =>
                    new Entry(Path.Combine(path, name), name, true, null, null, GetFileIcon(true, "")))
                : new DirectoryInfo(path).EnumerateFileSystemInfos()
                .Select(item => { request.Token.ThrowIfCancellationRequested(); return item; })
                .Where(item => item is DirectoryInfo || pattern.Contains("*.*") || pattern.Any(extension =>
                    item.Extension.Equals(extension[1..], StringComparison.OrdinalIgnoreCase)))
                .Select(item => new Entry(item.FullName, item.Name, item is DirectoryInfo, item.LastWriteTime,
                    item is FileInfo file ? file.Length : null, GetFileIcon(item is DirectoryInfo, item.Extension))))
                .OrderByDescending(item => item.IsFolder)
                .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray(), request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (!string.Equals(directory, path, StringComparison.OrdinalIgnoreCase))
            {
                if (recordHistory && directory != null)
                {
                    backHistory.Push(directory);
                    forwardHistory.Clear();
                }
                Search.Clear();
            }
            directory = path;
            Address.Text = path;
            Files.ItemsSource = new ListCollectionView(entries) {
                Filter = item => ((Entry)item).Name.Contains(Search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)
            };
            Status.Text = "";
            if (Files.SelectedItems.Count == 0) PreviewMessage.Text = "미리 볼 PDF 또는 이미지를 선택하세요.";
            return true;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!request.IsCancellationRequested) Status.Text = "폴더를 열 수 없습니다. " + ex.Message;
            return false;
        }
        finally
        {
            if (ReferenceEquals(pendingDirectory, request))
            {
                pendingDirectory = null;
                UpdateNavigation();
            }
        }
    }

    BitmapSource? GetFileIcon(bool folder, string extension)
    {
        extension = folder ? "" : extension.ToLowerInvariant();
        return fileIcons.GetOrAdd((folder, extension), key => WindowsShellIcons.ForFileType(key.Extension, key.IsFolder));
    }

    void UpdateNavigation()
    {
        var ready = pendingDirectory == null;
        BackButton.IsEnabled = ready && backHistory.Count > 0;
        ForwardButton.IsEnabled = ready && forwardHistory.Count > 0;
        Filter.IsEnabled = ready;
        UpButton.IsEnabled = directory != null && ParentFolder(directory) != null;
    }

    async void GoBack(object sender, RoutedEventArgs e) => await NavigateHistoryAsync(backHistory, forwardHistory);

    async void GoForward(object sender, RoutedEventArgs e) => await NavigateHistoryAsync(forwardHistory, backHistory);

    async void NavigateWithMouse(int offset)
    {
        if (offset < 0) await NavigateHistoryAsync(backHistory, forwardHistory);
        else await NavigateHistoryAsync(forwardHistory, backHistory);
    }

    async Task NavigateHistoryAsync(Stack<string> history, Stack<string> opposite)
    {
        if (pendingDirectory != null || directory is not { } current || !history.TryPeek(out var target) ||
            !await LoadDirectoryAsync(target, false)) return;
        history.Pop();
        opposite.Push(current);
        UpdateNavigation();
    }

    async void GoUp(object sender, RoutedEventArgs e)
    {
        if (directory != null && ParentFolder(directory) is { } parent) await LoadDirectoryAsync(parent);
    }

    static string? ParentFolder(string path)
    {
        if (WindowsNetworkShares.IsServer(path)) return null;
        var parent = Directory.GetParent(path)?.FullName;
        if (parent != null) return parent;
        if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var separator = path.IndexOf('\\', 2);
        if (separator < 0) return null;
        var server = path[..separator];
        return WindowsNetworkShares.IsServer(server) ? server : null;
    }

    async void LocationSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Locations.SelectedItem is not Location location) return;
        Locations.SelectedIndex = -1;
        await LoadDirectoryAsync(location.Path);
    }

    void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (Files?.ItemsSource is ListCollectionView view) view.Refresh();
    }

    async void GoToAddress(object sender, RoutedEventArgs e) => await LoadDirectoryAsync(Address.Text);

    async void AddressKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await LoadDirectoryAsync(Address.Text); }
    }

    async void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (directory != null) await LoadDirectoryAsync(directory);
    }

    void FilesKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OpenSelected(sender, e);
        else if (sender != Files) return;
        else if (e.Key == Key.F2) RenameSelected(sender, e);
        else if (e.Key == Key.F5) RefreshFiles(sender, e);
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.C) CopySelected(sender, e);
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.V) PasteFiles(sender, e);
        else return;
        e.Handled = true;
    }

    async void OpenSelected(object sender, RoutedEventArgs e)
    {
        if (closed) return;
        var selected = Files.SelectedItems.Cast<Entry>().ToArray();
        var entered = FileName.Text.Trim();
        if (entered.Length > 0 && entered != SelectionNames(selected) && directory != null)
        {
            try
            {
                var input = entered.Trim('"').Replace('/', '\\');
                var server = input.TrimEnd('\\');
                if (WindowsNetworkShares.IsServer(server)) { await LoadDirectoryAsync(server); return; }
                var path = WindowsNetworkShares.IsServer(directory)
                    ? Path.GetFullPath(Path.Combine(directory, input))
                    : Path.GetFullPath(input, directory);
                var kind = await Task.Run(() => Directory.Exists(path) ? 1 : File.Exists(path) ? 2 : 0);
                if (closed || !string.Equals(entered, FileName.Text.Trim(), StringComparison.Ordinal)) return;
                if (kind == 1) { await LoadDirectoryAsync(path); return; }
                if (kind == 2) { FileNames = [path]; DialogResult = true; return; }
            }
            catch (ArgumentException) {}
            Status.Text = "입력한 파일 또는 폴더를 찾을 수 없습니다.";
            return;
        }
        if (selected is [{ IsFolder: true } folder]) { await LoadDirectoryAsync(folder.Path); return; }
        FileNames = selected.Where(entry => !entry.IsFolder).Select(entry => entry.Path).ToArray();
        if (FileNames.Length > 0) DialogResult = true;
    }

    static string SelectionNames(Entry[] entries) =>
        entries.Length == 1 ? entries[0].Name : string.Join(" ", entries.Select(entry => $"\"{entry.Name}\""));

    async void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        FileName.Text = SelectionNames(Files.SelectedItems.Cast<Entry>().ToArray());
        pendingPreview?.Cancel();
        pendingPreview = null;
        Preview.Source = null;
        PreviewMessage.Text = "미리 볼 PDF 또는 이미지를 선택하세요.";
        if (Files.SelectedItems.Count != 1 || Files.SelectedItem is not Entry { IsFolder: false } entry) return;
        var isPdf = Path.GetExtension(entry.Path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        if (!isPdf && !IndependentConversion.IsImage(entry.Path)) return;

        using var request = new CancellationTokenSource();
        pendingPreview = request;
        var previewFolder = Path.Combine(AppPaths.Cache, "open-preview-" + Guid.NewGuid().ToString("N"));
        string? rendered = null;
        PreviewMessage.Text = "미리보기를 불러오는 중…";
        try
        {
            await Task.Delay(45, request.Token);
            if (isPdf)
            {
                Directory.CreateDirectory(previewFolder);
                rendered = await PdfEditService.RenderFilePreviewAsync(entry.Path, previewFolder, previewWorker, request.Token);
            }
            var path = rendered ?? entry.Path;
            var image = await Task.Run(() => LoadPreviewImage(path, resize: !isPdf), request.Token);
            request.Token.ThrowIfCancellationRequested();
            Preview.Source = image;
            PreviewMessage.Text = "";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) {}
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested) PreviewMessage.Text = "파일을 미리 볼 수 없습니다. " + ex.Message;
        }
        finally
        {
            try
            {
                if (rendered != null) File.Delete(rendered);
                if (Directory.Exists(previewFolder)) Directory.Delete(previewFolder);
            }
            catch (IOException) {}
            catch (UnauthorizedAccessException) {}
            if (ReferenceEquals(pendingPreview, request)) pendingPreview = null;
        }
    }

    static BitmapImage LoadPreviewImage(string path, bool resize)
    {
        const int maxSize = 1200;
        using var stream = File.OpenRead(path);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (resize)
        {
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            if (frame.PixelWidth >= frame.PixelHeight && frame.PixelWidth > maxSize)
                image.DecodePixelWidth = maxSize;
            else if (frame.PixelHeight > maxSize)
                image.DecodePixelHeight = maxSize;
            stream.Position = 0;
        }
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
