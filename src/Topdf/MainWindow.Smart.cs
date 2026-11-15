using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace Topdf;

public partial class MainWindow
{
    readonly CancellationTokenSource lifetime = new();
    readonly Dictionary<(FileJob Job, string Pdf), Task> analyzing = new();
    readonly SemaphoreSlim smartWork = new(1);
    CancellationTokenSource? modelDownload;
    FileJob? smartSummaryJob;
    FolderAutomation? folderAutomation;
    string? watchedFolder, exportFolder;
    FileJob? SelectedJob => Files.SelectedItem as FileJob;

    void SmartPopupOpened(object sender, EventArgs e)
    {
        FindTextToggle.IsChecked = false;
        SmartMoreTools.IsExpanded = false;
        ShowSmartHome(sender, new RoutedEventArgs());
    }
    void ShowSmartHome(object sender, RoutedEventArgs e)
    {
        SmartPages.SelectedItem = SmartHomePage;
        SmartBack.Visibility = Visibility.Collapsed;
    }
    void OpenSmartPage(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || FindName(name) is not TabItem page) return;
        SmartPages.SelectedItem = page;
        SmartBack.Visibility = Visibility.Visible;
        if (page == SmartOcrPage) {
            OcrDocument.Text = SelectedJob is { Pdf: not null } job ? job.Name : "먼저 PDF를 열어 주세요.";
            OcrNotice.Text = "";
        }
        if (page == SmartSummaryPage) {
            var job = SelectedJob;
            SummaryDocument.Text = job is { Pdf: not null } ? job.Name : "먼저 PDF를 열어 주세요.";
            if (smartSummaryJob != job) {
                smartSummaryJob = job;
                Question.Clear();
                AnswerResults.ItemsSource = null;
                AnswerText.Text = "";
            }
            if (modelDownload == null && LocalModels.Items.Count == 0) RefreshModels(sender, e);
            InstallModelButton.Visibility = LocalAiHost.Available ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public Task InspectAsync(FileJob job)
    {
        if (job.Pdf == null || job.Analysis != null || job.AnalysisError != null) return Task.CompletedTask;
        var key = (job, job.Pdf);
        if (analyzing.TryGetValue(key, out var running)) return running;
        var task = InspectCoreAsync(job);
        analyzing[key] = task;
        _ = task.ContinueWith(_ => Dispatcher.InvokeAsync(() => analyzing.Remove(key)), TaskScheduler.Default);
        return task;
    }
    async Task InspectCoreAsync(FileJob job)
    {
        var pdf = job.Pdf;
        job.Quality = "점검 중";
        try {
            var analysis = await DocumentIntelligence.AnalyzeAsync(job.Source, pdf!, lifetime.Token);
            if (job.Pdf != pdf || closed) return;
            job.Analysis = analysis;
            job.Quality = analysis.Issues.Length > 0 ? $"확인 {analysis.Issues.Length}" : "의심 없음";
        } catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closed && job.Pdf == pdf) { job.Quality = "점검 보류"; job.AnalysisError = ex.Message; } }
        if (!closed && ReferenceEquals(SelectedJob, job)) RefreshInspection();
    }
    void RefreshInspection()
    {
        if (QualityList == null) return;
        QualityList.ItemsSource = SelectedJob?.Analysis?.Issues.Select(i => new Evidence(SelectedJob, i.Page, i.Message)).ToArray();
        QualityNotice.Text = SelectedJob?.Analysis is { } a ? $"{a.Pages.Length}쪽 · {a.Issues.Length}건 확인\n{a.Notice}" : SelectedJob?.AnalysisError ?? "문서 점검을 누르면 확인할 항목을 표시합니다.";
        CompareTarget.ItemsSource = jobs.Where(j => j.Pdf != null && !ReferenceEquals(j, SelectedJob)).ToArray();
    }
    async void RefreshQuality(object sender, RoutedEventArgs e)
    {
        if (SelectedJob is not { Pdf: not null } job) return;
        job.Analysis = null; job.AnalysisError = null;
        await InspectAsync(job); RefreshInspection();
    }
    async Task EnsureIndexesAsync()
    {
        await Task.WhenAll(jobs.Where(j => j.Pdf != null).Select(InspectAsync).ToArray());
    }
    void FindTextOpened(object sender, EventArgs e)
    {
        SmartToggle.IsChecked = false;
        Dispatcher.InvokeAsync(() => {
            if (!FindTextPopup.IsOpen) return;
            SearchQuery.Focus();
            SearchQuery.SelectAll();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }
    void FindTextKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; FindTextToggle.IsChecked = false; }
        else if (e.Key == Key.Enter && SearchQuery.IsKeyboardFocusWithin) { e.Handled = true; SearchDocuments(sender, e); }
        else HandleShortcuts(sender, e);
    }
    async void SearchDocuments(object sender, RoutedEventArgs e)
    {
        try {
            await EnsureIndexesAsync();
            SearchResults.ItemsSource = DocumentIntelligence.Search(jobs, SearchQuery.Text);
            SearchNotice.Text = $"{SearchResults.Items.Count}건 (최대 300건) · OCR 전 스캔 페이지는 검색에서 제외됩니다.";
        } catch (Exception ex) { SearchNotice.Text = ex.Message; }
    }
    async void OpenEvidence(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: Evidence hit }) return;
        Files.SelectedItem = hit.Job;
        FindTextToggle.IsChecked = false;
        SmartToggle.IsChecked = false; SetMenuOpen(false);
        await ShowPreviewAsync(hit.Job);
        if(hit.Page>0 && ReferenceEquals(editorJob,hit.Job) && pdfEditor is { } editor) {
            try {await editor.Ready;await editor.NavigateToPageAsync(hit.Page);}
            catch(OperationCanceledException) {}
            catch(Exception ex) {Summary.Text=ex.Message;}
        }
    }
    async void CompareDocuments(object sender, RoutedEventArgs e)
    {
        if (SelectedJob is not { Pdf: not null } before || CompareTarget.SelectedItem is not FileJob after) { CompareNotice.Text = "현재 문서와 비교할 문서를 선택하세요."; return; }
        await InspectAsync(before); await InspectAsync(after);
        var results = DocumentIntelligence.Compare(before, after);
        CompareResults.ItemsSource = results;
        CompareNotice.Text = before.Analysis == null || after.Analysis == null ? "문서 분석을 완료하지 못했습니다." : $"같은 페이지 위치의 문장 비교 · {results.Length}건\n스캔·도형·배치 변화는 화면에서 확인하세요.";
    }
    async void ExtractEvidence(object sender, RoutedEventArgs e)
    {
        if (SelectedJob is not { Pdf: not null } job) { AnswerText.Text = "먼저 PDF를 열어 주세요."; return; }
        await InspectAsync(job);
        if (SelectedJob != job || closed) return;
        AnswerResults.ItemsSource = DocumentIntelligence.Excerpts([job], Question.Text);
        AnswerText.Text = "문서에서 추출한 근거 문장입니다. 두 번 클릭하면 해당 페이지로 이동합니다.";
    }
    async void RefreshModels(object sender, RoutedEventArgs e)
    {
        try {
            await LoadModelsAsync();
            AnswerText.Text = LocalModels.Items.Count > 0 ? "선택한 모델로 요약하거나 질문할 수 있습니다." : "요약 모델 설치를 누르거나 Ollama에 로컬 모델을 준비해 주세요.";
        } catch (OperationCanceledException) when (closed) { }
        catch (Exception ex) { AnswerText.Text = "모델 목록을 불러오지 못했습니다. " + ex.Message; }
    }
    async Task LoadModelsAsync()
    {
        var selected = LocalModels.SelectedItem;
        LocalModels.ItemsSource = await LocalDocumentAi.ModelsAsync(lifetime.Token);
        if (LocalModels.Items.Contains(selected)) LocalModels.SelectedItem = selected;
        else if (LocalModels.Items.Count > 0) LocalModels.SelectedIndex = 0;
    }
    async void InstallLocalModel(object sender, RoutedEventArgs e)
    {
        if (modelDownload is { } active) { active.Cancel(); return; }
        if (LocalAiHost.Available) {
            RefreshModels(sender, e);
            return;
        }
        if (MessageBox.Show(this, "문서 요약용 Qwen2.5 0.5B 모델을 다운로드할까요? 인터넷 연결과 약 469 MiB의 저장 공간이 필요합니다.",
            "문서 요약 모델 설치", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        using var download = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        modelDownload = download;
        InstallModelButton.Content = "설치 취소";
        AnswerText.Text = "내장 모델 다운로드 중…";
        try {
            await LocalAiHost.InstallModelAsync(new Progress<int>(percent => {
                if (modelDownload == download && !download.IsCancellationRequested)
                    AnswerText.Text = percent < 100 ? $"내장 모델 다운로드 중… {percent}%" : "내장 모델 검증 중…";
            }), download.Token);
            await LoadModelsAsync();
            LocalModels.SelectedItem = LocalAiHost.ModelName;
            AnswerText.Text = "내장 모델을 설치했습니다. AI 답변을 누르면 문서를 요약할 수 있습니다.";
        } catch (OperationCanceledException) {
            if (!closed) AnswerText.Text = "모델 설치를 취소했습니다.";
        } catch (Exception ex) {
            if (!closed) AnswerText.Text = "모델 설치 실패. " + ex.Message;
        } finally {
            modelDownload = null;
            InstallModelButton.Content = "요약 모델 설치";
            InstallModelButton.Visibility = LocalAiHost.Available ? Visibility.Collapsed : Visibility.Visible;
        }
    }
    async void AskLocalAi(object sender, RoutedEventArgs e)
    {
        if (SelectedJob is not { Pdf: not null } job) { AnswerText.Text = "먼저 PDF를 열어 주세요."; return; }
        if (LocalModels.SelectedItem is not string model) { AnswerText.Text = "요약 모델을 설치하거나 사용할 로컬 모델을 선택해 주세요."; return; }
        if (!await smartWork.WaitAsync(0)) return;
        var question = Question.Text.Trim();
        try {
            AnswerText.Text = "로컬 AI가 문서 근거를 확인하고 있습니다…";
            await InspectAsync(job);
            var evidence = DocumentIntelligence.Excerpts([job], question);
            var answer = await LocalDocumentAi.AskAsync(model, question.Length == 0 ? "문서의 주요 내용을 요약해 주세요." : question, evidence, lifetime.Token);
            if (closed || SelectedJob != job) return;
            AnswerText.Text = answer.Answer + "\n\nAI 해석은 아래 원문 근거와 함께 확인하세요.";
            AnswerResults.ItemsSource = answer.Evidence;
        } catch (Exception ex) {
            if (!closed && SelectedJob == job) {
                AnswerText.Text = ex.Message;
                AnswerResults.ItemsSource = DocumentIntelligence.Excerpts([job], question);
            }
        }
        finally { smartWork.Release(); }
    }
    async void RunOcr(object sender, RoutedEventArgs e)
    {
        if (SelectedJob is not { Pdf: not null } job) { OcrNotice.Text = "먼저 PDF를 열어 주세요."; return; }
        if (!await smartWork.WaitAsync(0)) return;
        var oldPdf = job.Pdf;
        try {
            OcrNotice.Text = "한국어·영어 글자를 읽고 있습니다…";
            var result = await DocumentIntelligence.OcrAsync(oldPdf, lifetime.Token);
            if (!jobs.Contains(job) || job.Pdf != oldPdf) return;
            job.Pdf = result; job.Analysis = null; job.AnalysisError = null;
            await InspectAsync(job);
            if (ReferenceEquals(SelectedJob, job)) await ShowPreviewAsync(job);
            RefreshInspection();
            OcrNotice.Text = "글자 읽기 완료. 상단 저장 버튼으로 검색 가능한 PDF를 저장할 수 있습니다.";
            Summary.Text = OcrNotice.Text;
        } catch (Exception ex) { OcrNotice.Text = "글자 읽기 실패: " + ex.Message; }
        finally { smartWork.Release(); }
    }
    void PickWatchFolder(object sender, RoutedEventArgs e)
    {
        if (folderAutomation != null) { WatchNotice.Text = "감시를 중지한 뒤 폴더를 변경하세요."; return; }
        var dialog = new OpenFolderDialog { Title = "자동 변환할 새 문서가 들어올 폴더" };
        if (dialog.ShowDialog(this) == true) { watchedFolder = dialog.FolderName; WatchInput.Text = watchedFolder; }
    }
    void PickExportFolder(object sender, RoutedEventArgs e)
    {
        if (folderAutomation != null) { WatchNotice.Text = "감시를 중지한 뒤 폴더를 변경하세요."; return; }
        var dialog = new OpenFolderDialog { Title = "변환된 PDF 저장 폴더 (입력 폴더와 분리)" };
        if (dialog.ShowDialog(this) == true) { exportFolder = dialog.FolderName; WatchOutput.Text = exportFolder; }
    }
    void StartWatching(object sender, RoutedEventArgs e)
    {
        if (watchedFolder == null || exportFolder == null) { WatchNotice.Text = "입력 폴더와 저장 폴더를 선택하세요."; return; }
        if (folderAutomation != null) return;
        try {
            var destination = exportFolder;
            folderAutomation = new(watchedFolder, exportFolder,
                path => Dispatcher.InvokeAsync(() => AutomatedFileAsync(path, destination)).Task.Unwrap(),
                text => Dispatcher.InvokeAsync(() => WatchNotice.Text = text));
            WatchNotice.Text = "감시 중 · 새로 추가·변경되는 문서를 변환합니다. 앱을 닫으면 감시가 종료됩니다.";
        } catch (Exception ex) { WatchNotice.Text = ex.Message; }
    }
    void StopWatching(object sender, RoutedEventArgs e) { folderAutomation?.Dispose(); folderAutomation = null; WatchNotice.Text = "감시 중지 · 이미 진행 중인 작업은 완료합니다."; }
    async Task<bool> AutomatedFileAsync(string path, string destination)
    {
        if (closed || folderAutomation == null || exportFolder == null) return false;
        static async Task<string> Fingerprint(string file) { await using var stream = File.OpenRead(file); return Convert.ToHexString(await SHA256.HashDataAsync(stream)); }
        var sourceHash = await Fingerprint(path);
        var menuWasOpen = MenuToggle.IsChecked == true;
        Add([path]); SetMenuOpen(menuWasOpen);
        var job = jobs.First(j => j.Source.Equals(path, StringComparison.OrdinalIgnoreCase));
        job.Analysis = null; job.AnalysisError = null;
        if (job.Status == "완료" && !path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) { job.Pdf = null; job.Status = "대기"; }
        await QueueConversionsAsync([job]);
        if (sourceHash != await Fingerprint(path)) { WatchNotice.Text = "입력 파일이 변경되어 다시 처리할 때까지 저장을 보류합니다."; return false; }
        if (job.Pdf == null) { WatchNotice.Text = $"{job.Name}: {job.Detail}"; return false; }
        var result = await Task.Run(() => PdfExportService.Export([new(job.Source, job.Pdf)], destination));
        WatchNotice.Text = result.Errors.Count > 0 ? string.Join("\n", result.Errors) : $"자동 저장 완료: {job.Name}";
        return result.Saved.Count == 1;
    }
}
