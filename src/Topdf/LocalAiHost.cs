using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Topdf;

public static class LocalAiHost
{
    public const string ModelName = "내장 Qwen2.5 0.5B";
    const string ModelFile = "qwen2.5-0.5b-instruct-q4_k_m.gguf";
    const long ModelSize = 491400032;
    static string Folder => Path.Combine(AppContext.BaseDirectory, "engines", "vendor", "llama");
    static string InstalledModel => Path.Combine(AppPaths.DataRoot, "models", ModelFile);
    static string LegacyModel => Path.Combine(Folder, "models", ModelFile);
    static string? ModelPath => File.Exists(InstalledModel) ? InstalledModel : File.Exists(LegacyModel) ? LegacyModel : null;
    public static bool Available => File.Exists(Path.Combine(Folder, "llama-server.exe")) && ModelPath != null;
    static readonly HttpClient DownloadClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    public static async Task InstallModelAsync(IProgress<int> progress, CancellationToken cancellation)
    {
        if (Available) return;
        if (!File.Exists(Path.Combine(Folder, "llama-server.exe"))) throw new IOException("Smart판의 로컬 AI 엔진을 찾을 수 없습니다.");
        using var manifest = typeof(LocalAiHost).Assembly.GetManifestResourceStream("Topdf.SmartEngines")!;
        using var lockFile = JsonDocument.Parse(manifest);
        var entry = lockFile.RootElement.GetProperty("files").EnumerateArray()
            .Single(file => file.GetProperty("path").GetString() == "llama/models/" + ModelFile);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var token = timeout.Token;
        var target = InstalledModel;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".download";
        try {
            using var response = await DownloadClient.GetAsync(entry.GetProperty("url").GetString(), HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long total = 0;
            var percent = -1;
            await using (var output = File.Create(temporary, buffer.Length, FileOptions.Asynchronous)) {
                while (await input.ReadAsync(buffer, token) is var count && count > 0) {
                    total += count;
                    if (total > ModelSize) throw new IOException("다운로드한 모델의 크기가 올바르지 않습니다.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    hash.AppendData(buffer, 0, count);
                    var next = (int)(100 * total / ModelSize);
                    if (next != percent) { progress.Report(next); percent = next; }
                }
            }
            if (total != ModelSize || !Convert.ToHexString(hash.GetHashAndReset()).Equals(entry.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new IOException("다운로드한 모델의 무결성 검증에 실패했습니다.");
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        } catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) {
            throw new TimeoutException("모델 다운로드 시간이 초과되었습니다. 다시 시도해 주세요.");
        } finally {
            File.Delete(temporary);
        }
    }
    static readonly SemaphoreSlim Gate = new(1);
    static Process? process;
    static HttpClient? client;
    public static async Task<HttpClient> GetClientAsync(CancellationToken cancellation)
    {
        await Gate.WaitAsync(cancellation);
        try {
            if (process is { HasExited: false } && client != null) return client;
            var model = ModelPath;
            if (model == null || !Available) throw new FileNotFoundException("모델 설치를 누르거나 Ollama의 로컬 모델을 선택하세요.");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            var key = Guid.NewGuid().ToString("N");
            var info = new ProcessStartInfo(Path.Combine(Folder, "llama-server.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Folder };
            foreach (var arg in new[] { "--model", model, "--host", "127.0.0.1", "--port", port.ToString(), "--api-key", key, "--ctx-size", "8192", "--threads", Math.Min(4, Environment.ProcessorCount).ToString(), "--n-gpu-layers", "0", "--offline", "--no-webui" }) info.ArgumentList.Add(arg);
            process = Process.Start(info) ?? throw new IOException("로컬 AI 엔진 실행 실패");
            Directory.CreateDirectory(AppPaths.DataRoot);
            var logPath = Path.Combine(AppPaths.DataRoot, "local-ai.log");
            File.WriteAllText(logPath, "");
            var logLock = new object();
            void Log(object sender, DataReceivedEventArgs e) {
                if (e.Data == null) return;
                lock (logLock) { try { if (new FileInfo(logPath).Length < 500000) File.AppendAllText(logPath, e.Data.Replace(key, "[redacted]") + Environment.NewLine); } catch (IOException) { } }
            }
            process.OutputDataReceived += Log; process.ErrorDataReceived += Log;
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            client?.Dispose();
            client = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromMinutes(3) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(90));
            while (true) {
                timeout.Token.ThrowIfCancellationRequested();
                if (process.HasExited) throw new IOException("로컬 AI 엔진이 시작되지 않았습니다. CPU 지원과 설치 파일을 확인해 주세요.");
                try { using var health = await client.GetAsync("health", timeout.Token); if (health.IsSuccessStatusCode) return client; }
                catch (HttpRequestException) { }
                await Task.Delay(300, timeout.Token);
            }
        } catch (OperationCanceledException ex) when (!cancellation.IsCancellationRequested) {
            Stop();
            throw new TimeoutException("로컬 AI 엔진이 시작 시간 안에 응답하지 않았습니다. TOPDF와 로컬 AI 엔진 사이의 연결을 확인해 주세요.", ex);
        } catch { Stop(); throw; }
        finally { Gate.Release(); }
    }
    public static void Stop()
    {
        if (process != null) {
            try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
            process.Dispose(); process = null;
        }
        client?.Dispose(); client = null;
    }
}
