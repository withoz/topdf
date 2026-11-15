using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Topdf;

public partial class MainWindow
{
    async void CombinePdf(object sender, RoutedEventArgs e) => await CombinePdfAsync([]);

    public async Task CombinePdfAsync(IEnumerable<string> initialPaths)
    {
        if (closed || exporting) return;
        var paths = new ObservableCollection<string>();
        void AddPaths(IEnumerable<string> files)
        {
            foreach (var path in files.Where(File.Exists).Select(Path.GetFullPath))
                if (Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase) &&
                    !paths.Contains(path, StringComparer.OrdinalIgnoreCase))
                    paths.Add(path);
        }
        var requested = initialPaths.ToArray();
        if (requested.Any(path => !File.Exists(path) || !Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "결합할 PDF 파일만 선택해 주세요.", "PDF 파일 결합");
            return;
        }
        AddPaths(requested);

        var dialog = new Window {
            Title = "PDF 파일 결합", Owner = this, Width = 680, Height = 380,
            MinWidth = 420, MinHeight = 260, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new DockPanel { Margin = new Thickness(12) };
        var tools = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(tools, Dock.Top);
        panel.Children.Add(tools);
        var list = new ListBox { ItemsSource = paths };
        Button AddButton(string label, RoutedEventHandler action)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(9, 4, 9, 4) };
            button.Click += action;
            tools.Children.Add(button);
            return button;
        }
        void Move(int offset)
        {
            var index = list.SelectedIndex;
            var target = index + offset;
            if (index < 0 || target < 0 || target >= paths.Count) return;
            paths.Move(index, target);
            list.SelectedIndex = target;
        }
        AddButton("PDF 추가…", (_, _) => {
            var picker = new OpenFileDialog { Filter = "PDF 파일|*.pdf", Multiselect = true };
            if (picker.ShowDialog(dialog) == true) AddPaths(picker.FileNames);
        });
        AddButton("위로", (_, _) => Move(-1));
        AddButton("아래로", (_, _) => Move(1));
        AddButton("제외", (_, _) => { if (list.SelectedItem is string path) paths.Remove(path); });
        var combine = AddButton("결합 후 저장…", (_, _) => dialog.DialogResult = true);
        combine.IsDefault = true;
        combine.IsEnabled = paths.Count >= 2;
        paths.CollectionChanged += (_, _) => combine.IsEnabled = paths.Count >= 2;
        panel.Children.Add(list);
        dialog.Content = panel;
        if (dialog.ShowDialog() != true) return;
        var save = new SaveFileDialog {
            Title = "결합 PDF 저장", Filter = "PDF 파일|*.pdf", DefaultExt = ".pdf", FileName = "결합.pdf",
            InitialDirectory = Path.GetDirectoryName(paths[0])
        };
        PdfEditService.RequireNewPdfDestination(save, this);
        if (save.ShowDialog(this) != true) return;

        exporting = true;
        Summary.Text = "PDF 파일을 결합하고 있습니다…";
        try {
            Directory.CreateDirectory(AppPaths.DataRoot);
            await PdfEditService.CombineAsync(paths, AppPaths.DataRoot, save.FileName, lifetime.Token);
            await OpenFilesAsync([save.FileName]);
        } catch (OperationCanceledException) {}
        catch (Exception ex) {
            MessageBox.Show(this, ex.Message, "PDF 파일 결합", MessageBoxButton.OK, MessageBoxImage.Warning);
        } finally { exporting = false; }
    }
}
