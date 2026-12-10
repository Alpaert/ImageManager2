using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ImageManager.Common.Helpers;
using ImageManager.Core.Search;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 基于独立 Python GPU 子进程（stdio JSON-Lines）的 Qwen3-VL-Embedding-2B 语义向量服务。
/// 输出 MRL 768 维 L2 归一化 float32 向量，支持懒加载、批量图片编码与空闲自动释放显存。
/// </summary>
public sealed class Qwen3VlEmbeddingService : ISemanticEmbeddingService
{
    public const string DefaultModelKey = "qwen3-vl-embedding-2b";
    public const string DefaultModelVersion = "mrl768-v1";
    public const int DefaultEmbeddingDimension = 768;
    public const int DefaultMinPixels = 4096;
    public const int DefaultMaxPixels = 65536;

    // 历史 Chinese-CLIP 模型键，仅用于“完全重建”时清理遗留向量。
    public const string LegacyChineseClipModelKey = "chinese-clip-vit-base-patch16";
    public const string LegacyChineseClipModelVersion = "v2";

    private static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);

    private readonly string _pythonExecutablePath;
    private readonly string _workerScriptPath;
    private readonly TimeSpan _idleTimeout;
    private readonly int _minPixels;
    private readonly int _maxPixels;

    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly object _idleLock = new();

    private Process? _workerProcess;
    private StreamWriter? _workerStdin;
    private StreamReader? _workerStdout;
    private CancellationTokenSource? _idleCts;
    private long _nextRequestId;
    private bool _disposed;

    public Qwen3VlEmbeddingService(
        string cacheDirectory,
        string? workerScriptPath = null,
        string? pythonExecutablePath = null,
        TimeSpan? idleTimeout = null,
        int embeddingDimension = DefaultEmbeddingDimension,
        int minPixels = DefaultMinPixels,
        int maxPixels = DefaultMaxPixels,
        string? modelsRootDirectory = null,
        string? runtimesRootDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory))
            throw new ArgumentException("Cache directory is required.", nameof(cacheDirectory));

        ModelDirectory = ResolveModelDirectory(cacheDirectory, modelsRootDirectory);
        RuntimeDirectory = ResolveRuntimeDirectory(cacheDirectory, runtimesRootDirectory);
        _pythonExecutablePath = string.IsNullOrWhiteSpace(pythonExecutablePath)
            ? Path.Combine(RuntimeDirectory, "Scripts", "python.exe")
            : pythonExecutablePath;
        _workerScriptPath = string.IsNullOrWhiteSpace(workerScriptPath)
            ? Path.Combine(AppContext.BaseDirectory, "workers", "qwen3_vl_worker.py")
            : workerScriptPath;
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
        EmbeddingDimension = embeddingDimension;
        _minPixels = minPixels;
        _maxPixels = maxPixels;
    }

    private static string ResolveModelDirectory(string cacheDirectory, string? modelsRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(modelsRootDirectory))
            return Path.Combine(cacheDirectory, "models", DefaultModelKey);

        var trimmed = Path.TrimEndingDirectorySeparator(modelsRootDirectory.Trim());
        if (string.Equals(Path.GetFileName(trimmed), DefaultModelKey, StringComparison.OrdinalIgnoreCase))
            return trimmed;

        return Path.Combine(trimmed, DefaultModelKey);
    }

    private static string ResolveRuntimeDirectory(string cacheDirectory, string? runtimesRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(runtimesRootDirectory))
            return Path.Combine(cacheDirectory, "runtimes", "qwen3-vl", ".venv");

        var trimmed = Path.TrimEndingDirectorySeparator(runtimesRootDirectory.Trim());
        if (string.Equals(Path.GetFileName(trimmed), ".venv", StringComparison.OrdinalIgnoreCase) ||
            File.Exists(Path.Combine(trimmed, "Scripts", "python.exe")))
        {
            return trimmed;
        }

        return Path.Combine(trimmed, "qwen3-vl", ".venv");
    }

    public string ModelKey => DefaultModelKey;
    public string ModelVersion => DefaultModelVersion;
    public int EmbeddingDimension { get; }
    public string ModelDirectory { get; }
    public string RuntimeDirectory { get; }
    public string PythonExecutablePath => _pythonExecutablePath;
    public string WorkerScriptPath => _workerScriptPath;

    public void ValidateModelFiles()
    {
        EnsureFileExists(_pythonExecutablePath, "Qwen3-VL Python 运行时缺失");
        EnsureFileExists(_workerScriptPath, "Qwen3-VL 推理脚本缺失");
        EnsureFileExists(Path.Combine(ModelDirectory, "model.safetensors"), "Qwen3-VL 模型权重缺失");
        EnsureFileExists(Path.Combine(ModelDirectory, "config.json"), "Qwen3-VL 模型配置缺失");
    }

    public async Task<float[]> GetTextEmbeddingAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        ValidateModelFiles();
        using var response = await SendRequestWithRetryAsync(
            id => JsonSerializer.Serialize(new { id, cmd = "embed_text", text }),
            ct);

        var root = response.RootElement;
        if (!root.TryGetProperty("ok", out var okProp) || !okProp.GetBoolean())
        {
            var err = root.TryGetProperty("error", out var errProp) ? errProp.GetString() : "unknown error";
            throw new InvalidOperationException($"Qwen3-VL 文本向量推理失败: {err}");
        }

        var b64 = root.GetProperty("vec_b64").GetString()
            ?? throw new InvalidDataException("Qwen3-VL 返回空文本向量。");
        return DecodeFloatVector(b64, EmbeddingDimension);
    }

    public async Task<float[]> GetImageEmbeddingAsync(string imagePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return [];

        var batch = await GetImageEmbeddingsBatchAsync([imagePath], ct);
        return batch.Count > 0 && batch[0] is { Length: > 0 } vec ? vec : [];
    }

    public async Task<IReadOnlyList<float[]?>> GetImageEmbeddingsBatchAsync(
        IReadOnlyList<string> imagePaths,
        CancellationToken ct = default)
    {
        if (imagePaths.Count == 0)
            return [];

        ValidateModelFiles();
        using var response = await SendRequestWithRetryAsync(
            id => JsonSerializer.Serialize(new { id, cmd = "embed_images", paths = imagePaths }),
            ct);

        var root = response.RootElement;
        if (!root.TryGetProperty("ok", out var okProp) || !okProp.GetBoolean())
        {
            var err = root.TryGetProperty("error", out var errProp) ? errProp.GetString() : "unknown error";
            throw new InvalidOperationException($"Qwen3-VL 批量图片向量推理失败: {err}");
        }

        var itemsElement = root.GetProperty("items");
        var results = new float[]?[imagePaths.Count];
        var index = 0;
        foreach (var item in itemsElement.EnumerateArray())
        {
            if (index >= results.Length)
                break;

            if (item.TryGetProperty("ok", out var itemOk) && itemOk.GetBoolean() &&
                item.TryGetProperty("vec_b64", out var b64Prop) &&
                b64Prop.GetString() is { Length: > 0 } b64)
            {
                results[index] = DecodeFloatVector(b64, EmbeddingDimension);
            }
            else
            {
                var err = item.TryGetProperty("error", out var errProp) ? errProp.GetString() : "unknown error";
                AppLogger.Warn($"Qwen3-VL image embedding skipped file={imagePaths[index]}: {err}");
                results[index] = null;
            }
            index++;
        }

        return results;
    }

    public void ReleaseModel()
    {
        CancelIdleRelease();
        if (!_requestLock.Wait(TimeSpan.FromSeconds(5)))
        {
            ForceTerminateWorker();
            return;
        }

        try
        {
            ShutdownWorkerCore();
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ReleaseModel();
        _requestLock.Dispose();
    }

    private async Task<JsonDocument> SendRequestWithRetryAsync(Func<long, string> buildPayload, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancelIdleRelease();
        try
        {
            await _requestLock.WaitAsync(ct);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    await EnsureWorkerStartedAsync(ct);
                    var requestId = Interlocked.Increment(ref _nextRequestId);
                    var payload = buildPayload(requestId);
                    try
                    {
                        await _workerStdin!.WriteLineAsync(payload.AsMemory(), ct);
                        await _workerStdin.FlushAsync(ct);

                        var line = await _workerStdout!.ReadLineAsync(ct);
                        if (line is null)
                            throw new EndOfStreamException("Qwen3-VL worker 意外退出。");

                        return JsonDocument.Parse(line);
                    }
                    catch (OperationCanceledException)
                    {
                        // 取消时中止挂起的子进程，避免后续请求读到错位响应。
                        ForceTerminateWorker();
                        throw;
                    }
                    catch (Exception ex) when (attempt == 0 && !ct.IsCancellationRequested && IsRecoverableWorkerFailure(ex))
                    {
                        AppLogger.Warn($"Qwen3-VL worker 通信中断，尝试重启一次: {ex.Message}");
                        ForceTerminateWorker();
                    }
                }

                throw new InvalidOperationException("Qwen3-VL worker 连续失败。");
            }
            finally
            {
                _requestLock.Release();
            }
        }
        finally
        {
            if (!_disposed)
                ResetIdleRelease();
        }
    }

    private async Task EnsureWorkerStartedAsync(CancellationToken ct)
    {
        if (_workerProcess is { HasExited: false } && _workerStdin is not null && _workerStdout is not null)
            return;

        ForceTerminateWorker();

        var psi = new ProcessStartInfo
        {
            FileName = _pythonExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            WorkingDirectory = Path.GetDirectoryName(_workerScriptPath) ?? AppContext.BaseDirectory
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(_workerScriptPath);
        psi.ArgumentList.Add("--model-dir");
        psi.ArgumentList.Add(ModelDirectory);
        psi.ArgumentList.Add("--dim");
        psi.ArgumentList.Add(EmbeddingDimension.ToString());
        psi.ArgumentList.Add("--min-pixels");
        psi.ArgumentList.Add(_minPixels.ToString());
        psi.ArgumentList.Add("--max-pixels");
        psi.ArgumentList.Add(_maxPixels.ToString());
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        var process = new Process { StartInfo = psi, EnableRaisingEvents = false };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                AppLogger.Info($"[Qwen3VL-Worker] {e.Data}");
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"无法启动 Qwen3-VL worker: {_pythonExecutablePath}");
        }

        process.BeginErrorReadLine();
        _workerProcess = process;
        _workerStdin = process.StandardInput;
        _workerStdout = process.StandardOutput;

        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startupCts.CancelAfter(StartupTimeout);
        try
        {
            var readyLine = await _workerStdout.ReadLineAsync(startupCts.Token);
            if (string.IsNullOrWhiteSpace(readyLine))
                throw new InvalidOperationException("Qwen3-VL worker 启动失败（未收到就绪信号）。");

            using var doc = JsonDocument.Parse(readyLine);
            if (!doc.RootElement.TryGetProperty("event", out var ev) ||
                !string.Equals(ev.GetString(), "ready", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Qwen3-VL worker 握手异常: {readyLine}");
            }
        }
        catch
        {
            ForceTerminateWorker();
            throw;
        }
    }

    private void ShutdownWorkerCore()
    {
        var process = _workerProcess;
        var stdin = _workerStdin;
        if (process is null)
            return;

        try
        {
            if (!process.HasExited && stdin is not null)
            {
                stdin.WriteLine("{\"id\":0,\"cmd\":\"shutdown\"}");
                stdin.Flush();
                process.WaitForExit(2000);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Qwen3-VL worker graceful shutdown failed: {ex.Message}");
        }
        finally
        {
            ForceTerminateWorker();
        }
    }

    private void ForceTerminateWorker()
    {
        var process = _workerProcess;
        _workerProcess = null;
        _workerStdin = null;
        _workerStdout = null;

        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Qwen3-VL worker kill failed: {ex.Message}");
        }
        finally
        {
            process.Dispose();
        }
    }

    private void CancelIdleRelease()
    {
        lock (_idleLock)
        {
            _idleCts?.Cancel();
            _idleCts?.Dispose();
            _idleCts = null;
        }
    }

    private void ResetIdleRelease()
    {
        if (_idleTimeout <= TimeSpan.Zero)
            return;

        CancellationTokenSource cts;
        lock (_idleLock)
        {
            _idleCts?.Cancel();
            _idleCts?.Dispose();
            cts = new CancellationTokenSource();
            _idleCts = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_idleTimeout, cts.Token);
                if (!cts.IsCancellationRequested && !_disposed)
                    ReleaseModel();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Qwen3-VL idle release failed: {ex.Message}");
            }
        });
    }

    private static bool IsRecoverableWorkerFailure(Exception ex) =>
        ex is EndOfStreamException or IOException or InvalidOperationException;

    private static float[] DecodeFloatVector(string base64, int expectedDimension)
    {
        var bytes = Convert.FromBase64String(base64);
        if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0)
            throw new InvalidDataException($"Qwen3-VL 返回向量字节长度无效: {bytes.Length}");

        var count = bytes.Length / sizeof(float);
        if (expectedDimension > 0 && count != expectedDimension)
            throw new InvalidDataException($"Qwen3-VL 返回向量维度不匹配: expected={expectedDimension}, actual={count}");

        var vector = new float[count];
        Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
        return vector;
    }

    private static void EnsureFileExists(string path, string message)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"{message}: {path}", path);
    }
}
