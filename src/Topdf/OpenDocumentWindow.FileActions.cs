using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Topdf;

public partial class OpenDocumentWindow
{
    void SelectContextRow(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGridRow { IsSelected: false, Item: Entry entry })
            Files.SelectedItem = entry;
    }

    void FileMenuOpened(object sender, RoutedEventArgs e)
    {
        var count = Files.SelectedItems.Count;
        var writableFolder = directory != null && !WindowsNetworkShares.IsServer(directory);
        OpenMenuItem.IsEnabled = CopyMenuItem.IsEnabled = PathMenuItem.IsEnabled = count > 0;
        RenameMenuItem.IsEnabled = writableFolder && count == 1 && pendingDirectory == null && !copying;
        PasteMenuItem.IsEnabled = false;
        RunFileAction(() => PasteMenuItem.IsEnabled = writableFolder && pendingDirectory == null && !copying && Clipboard.ContainsFileDropList());
    }

    void CopySelected(object sender, RoutedEventArgs e)
    {
        var paths = new StringCollection();
        paths.AddRange(Files.SelectedItems.Cast<Entry>().Select(entry => entry.Path).ToArray());
        if (paths.Count > 0) RunFileAction(() => Clipboard.SetFileDropList(paths));
    }

    void CopyPaths(object sender, RoutedEventArgs e)
    {
        var paths = Files.SelectedItems.Cast<Entry>().Select(entry => $"\"{entry.Path}\"").ToArray();
        if (paths.Length > 0) RunFileAction(() => Clipboard.SetText(string.Join(Environment.NewLine, paths)));
    }

    async void PasteFiles(object sender, RoutedEventArgs e)
    {
        if (copying || pendingDirectory != null || directory is not { } folder) return;
        if (WindowsNetworkShares.IsServer(folder)) return;
        string[] sources = [];
        RunFileAction(() => {
            if (Clipboard.ContainsFileDropList()) sources = Clipboard.GetFileDropList().Cast<string>().ToArray();
        });
        if (sources.Length == 0) return;

        copying = true;
        Status.Text = "파일을 복사하는 중…";
        var copied = 0;
        var skipped = 0;
        string? error = null;
        try
        {
            await Task.Run(() => {
                if (sources.Any(Directory.Exists))
                    throw new IOException("이 창에서는 파일을 붙여넣을 수 있습니다. 폴더는 탐색기에서 붙여넣으세요.");

                foreach (var source in sources)
                {
                    var target = Path.Combine(folder, Path.GetFileName(source));
                    if (File.Exists(target) || Directory.Exists(target)) { skipped++; continue; }
                    var temporary = Path.Combine(folder, ".topdf-copy-" + Guid.NewGuid().ToString("N") + ".tmp");
                    try
                    {
                        File.Copy(source, temporary);
                        File.Move(temporary, target);
                        copied++;
                    }
                    catch (IOException) when (File.Exists(target) || Directory.Exists(target)) { skipped++; }
                    finally { PdfEditService.TryRemoveTemporaryFile(temporary); }
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = ex.Message;
        }
        finally { copying = false; }

        if (closed || pendingDirectory != null || directory != folder) return;
        if (copied > 0 && !await LoadDirectoryAsync(folder)) return;
        var result = $"복사 완료 {copied}개 · 이름이 같아 건너뜀 {skipped}개";
        Status.Text = error == null ? result : $"{result} · 복사를 완료할 수 없습니다. {error}";
    }

    async void RenameSelected(object sender, RoutedEventArgs e)
    {
        if (pendingDirectory != null || copying || Files.SelectedItems.Count != 1 || Files.SelectedItem is not Entry entry || directory is not { } folder) return;
        if (WindowsNetworkShares.IsServer(folder)) return;
        var dialog = new Window {
            Owner = this, Title = "이름 바꾸기", Width = 420, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Thickness(12) };
        var name = new TextBox { Text = entry.Name };
        System.Windows.Automation.AutomationProperties.SetName(name, "새 이름");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var ok = new Button { Content = "확인", IsDefault = true, MinWidth = 70, Margin = new Thickness(0, 0, 6, 0) };
        ok.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(new Button { Content = "취소", IsCancel = true, MinWidth = 70 });
        panel.Children.Add(name);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => {
            name.Focus();
            name.Select(0, entry.IsFolder ? entry.Name.Length : Path.GetFileNameWithoutExtension(entry.Name).Length);
        };
        if (dialog.ShowDialog() != true) return;
        var newName = name.Text;
        if (newName == entry.Name) return;
        if (string.IsNullOrWhiteSpace(newName) || newName is "." or ".." ||
            newName.EndsWith('.') || newName.EndsWith(' ') || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            Status.Text = "사용할 수 없는 이름입니다.";
            return;
        }
        try
        {
            var target = Path.Combine(folder, newName);
            await Task.Run(() => {
                if (entry.IsFolder) Directory.Move(entry.Path, target);
                else File.Move(entry.Path, target);
            });
            if (closed || pendingDirectory != null || directory != folder || !await LoadDirectoryAsync(folder)) return;
            var renamed = Files.Items.OfType<Entry>().FirstOrDefault(item => item.Path == target);
            if (renamed != null) { Files.SelectedItem = renamed; Files.ScrollIntoView(renamed); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!closed) Status.Text = "이름을 바꿀 수 없습니다. " + ex.Message;
        }
    }

    async void RefreshFiles(object sender, RoutedEventArgs e)
    {
        if (directory != null && pendingDirectory == null) await LoadDirectoryAsync(directory);
    }

    void RunFileAction(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ExternalException)
        {
            Status.Text = "파일 작업을 완료할 수 없습니다. " + ex.Message;
        }
    }
}
