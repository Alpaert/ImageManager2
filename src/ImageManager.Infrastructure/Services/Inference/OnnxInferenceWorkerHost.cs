using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;

namespace ImageManager.Infrastructure.Services.Inference;

/// <summary>
/// Out-of-process ONNX CUDA worker entry point hosted inside ImageManager.App (--onnx-worker).
/// Keeps onnxruntime.dll and CUDA/cuDNN native memory isolated from the Avalonia UI process.
/// </summary>
public static class OnnxInferenceWorkerHost
{
    public const string WorkerFlag = "--onnx-worker";
    private const int ConnectTimeoutMs = 15_000;

    public static bool TryRun(string[] args)
    {
        if (args == null || !args.Contains(WorkerFlag, StringComparer.Ordinal))
            return false;

        RunWorkerProcess(args);
        return true;
    }

    private static void RunWorkerProcess(string[] args)
    {
        // Keep stdout clean and force UTF-8 on stderr so forwarded Chinese logs never mojibake.
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        try { Console.OutputEncoding = utf8NoBom; } catch { }
        var utf8ErrorWriter = new StreamWriter(Console.OpenStandardError(), utf8NoBom) { AutoFlush = true };
        Console.SetError(utf8ErrorWriter);
        Console.SetOut(utf8ErrorWriter);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        AppLogger.SetExternalSink(line => Console.Error.WriteLine(line));

        var pipeName = GetArgValue(args, "--pipe");
        var modelsRoot = GetArgValue(args, "--models-root") ?? string.Empty;
        int.TryParse(GetArgValue(args, "--parent-pid"), out int parentPid);

        if (string.IsNullOrWhiteSpace(pipeName))
        {
            Console.Error.WriteLine("[OnnxWorker] Missing required --pipe argument.");
            Environment.ExitCode = 2;
            return;
        }

        TryLoadNativeOnnxRuntime();

        using var hostCts = new CancellationTokenSource();
        Task? watchdogTask = parentPid > 0
            ? Task.Run(() => WatchParentProcessAsync(parentPid, hostCts))
            : null;

        try
        {
            using var pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            pipe.ConnectAsync(ConnectTimeoutMs, hostCts.Token).GetAwaiter().GetResult();
            RunSessionAsync(pipe, modelsRoot, hostCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            AppLogger.Info("[OnnxWorker] Worker session cancelled.");
        }
        catch (Exception ex)
        {
            AppLogger.Error($"[OnnxWorker] Fatal worker error: {ex}");
            Environment.ExitCode = 1;
        }
        finally
        {
            hostCts.Cancel();
            AppLogger.SetExternalSink(null);
            if (watchdogTask != null)
            {
                try { watchdogTask.Wait(200); } catch { }
            }
        }
    }

    internal static async Task RunSessionAsync(Stream stream, string defaultModelsRoot, CancellationToken ct)
    {
        // Outer OnnxWorkerClient owns the 60s / 180s idle lifecycle and tears down the whole worker process.
        // Disable per-model internal 60s timers so Region Search keep-alive never suffers mid-session unload.
        using var wd = new OnnxTagService(workerClient: null, enableInternalIdleUnload: false);
        using var pixai = new PixaiTagService(workerClient: null, enableInternalIdleUnload: false);
        KaloscopeArtistService? kaloscope = null;
        string? kaloscopeRoot = null;
        SscdEmbeddingService? sscd = null;
        string? sscdRoot = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await OnnxWorkerProtocol.ReadFrameAsync<OnnxWorkerRequest>(stream, ct)
                    .ConfigureAwait(false);
                if (frame is null)
                    break;

                var (req, payload) = frame.Value;
                if (string.Equals(req.Cmd, OnnxWorkerCommands.Shutdown, StringComparison.Ordinal))
                {
                    await OnnxWorkerProtocol.WriteFrameAsync(
                        stream,
                        new OnnxWorkerResponse { Id = req.Id, Ok = true },
                        default,
                        ct).ConfigureAwait(false);
                    break;
                }

                OnnxWorkerResponse response;
                byte[] responsePayload = Array.Empty<byte>();
                try
                {
                    (response, responsePayload) = await DispatchAsync(
                        req,
                        payload,
                        wd,
                        pixai,
                        () => EnsureKaloscope(ref kaloscope, ref kaloscopeRoot, req.ModelsRoot, req.AppBaseDir, defaultModelsRoot),
                        () => EnsureSscd(ref sscd, ref sscdRoot, req.ModelsRoot, defaultModelsRoot),
                        ct).ConfigureAwait(false);
                    response.Id = req.Id;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    response = new OnnxWorkerResponse
                    {
                        Id = req.Id,
                        Ok = false,
                        ErrorType = ex.GetType().Name,
                        Error = ex.Message
                    };
                    responsePayload = Array.Empty<byte>();
                }

                await OnnxWorkerProtocol.WriteFrameAsync(stream, response, responsePayload, ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            kaloscope?.Dispose();
            sscd?.Dispose();
        }
    }

    private static async Task<(OnnxWorkerResponse Response, byte[] Payload)> DispatchAsync(
        OnnxWorkerRequest req,
        byte[] payload,
        OnnxTagService wd,
        PixaiTagService pixai,
        Func<KaloscopeArtistService> getKaloscope,
        Func<SscdEmbeddingService> getSscd,
        CancellationToken ct)
    {
        switch (req.Cmd)
        {
            case OnnxWorkerCommands.Ping:
                return (new OnnxWorkerResponse { Ok = true }, Array.Empty<byte>());

            // ==================== WD14 ====================
            case OnnxWorkerCommands.WdLoad:
                RequireNonEmpty(req.ModelDir, nameof(req.ModelDir));
                await wd.LoadModelAsync(req.ModelDir!, ct).ConfigureAwait(false);
                return (new OnnxWorkerResponse { Ok = true }, Array.Empty<byte>());

            case OnnxWorkerCommands.WdPredictPath:
                await EnsureWdLoadedAsync(wd, req.ModelDir, ct).ConfigureAwait(false);
                RequireNonEmpty(req.ImagePath, nameof(req.ImagePath));
                var wdPathTags = await wd.PredictAsync(req.ImagePath!, ct).ConfigureAwait(false);
                return (new OnnxWorkerResponse { Ok = true, Tags = ToTagDtos(wdPathTags) }, Array.Empty<byte>());

            case OnnxWorkerCommands.WdPredictRgba:
                await EnsureWdLoadedAsync(wd, req.ModelDir, ct).ConfigureAwait(false);
                using (var bmp = OnnxWorkerProtocol.UnpackBitmapRgba(payload, req.Width, req.Height))
                {
                    var wdBmpTags = await wd.PredictAsync(bmp, ct).ConfigureAwait(false);
                    return (new OnnxWorkerResponse { Ok = true, Tags = ToTagDtos(wdBmpTags) }, Array.Empty<byte>());
                }

            case OnnxWorkerCommands.WdRatingPath:
                await EnsureWdLoadedAsync(wd, req.ModelDir, ct).ConfigureAwait(false);
                RequireNonEmpty(req.ImagePath, nameof(req.ImagePath));
                var pathRating = await wd.PredictRatingOnlyAsync(req.ImagePath!, ct).ConfigureAwait(false);
                return (new OnnxWorkerResponse { Ok = true, Rating = (int)pathRating }, Array.Empty<byte>());

            case OnnxWorkerCommands.WdRatingRgba:
                await EnsureWdLoadedAsync(wd, req.ModelDir, ct).ConfigureAwait(false);
                using (var bmp = OnnxWorkerProtocol.UnpackBitmapRgba(payload, req.Width, req.Height))
                {
                    var bmpRating = await wd.PredictRatingOnlyAsync(bmp, ct).ConfigureAwait(false);
                    return (new OnnxWorkerResponse { Ok = true, Rating = (int)bmpRating }, Array.Empty<byte>());
                }

            case OnnxWorkerCommands.WdRelease:
                wd.ReleaseSession();
                return (new OnnxWorkerResponse { Ok = true }, Array.Empty<byte>());

            // ==================== PixAI ====================
            case OnnxWorkerCommands.PixaiLoad:
                ApplyPixaiMode(pixai, req.UseAllCategories);
                RequireNonEmpty(req.ModelDir, nameof(req.ModelDir));
                await pixai.LoadModelAsync(req.ModelDir!, ct).ConfigureAwait(false);
                return (new OnnxWorkerResponse { Ok = true }, Array.Empty<byte>());

            case OnnxWorkerCommands.PixaiPredictPath:
                ApplyPixaiMode(pixai, req.UseAllCategories);
                await EnsurePixaiLoadedAsync(pixai, req.ModelDir, ct).ConfigureAwait(false);
                RequireNonEmpty(req.ImagePath, nameof(req.ImagePath));
                var pixaiPathTags = await pixai.PredictAsync(req.ImagePath!, ct).ConfigureAwait(false);
                return (new OnnxWorkerResponse { Ok = true, Tags = ToTagDtos(pixaiPathTags) }, Array.Empty<byte>());

            case OnnxWorkerCommands.PixaiPredictRgba:
                ApplyPixaiMode(pixai, req.UseAllCategories);
                await EnsurePixaiLoadedAsync(pixai, req.ModelDir, ct).ConfigureAwait(false);
                using (var bmp = OnnxWorkerProtocol.UnpackBitmapRgba(payload, req.Width, req.Height))
                {
                    var pixaiBmpTags = await pixai.PredictAsync(bmp, ct).ConfigureAwait(false);
                    return (new OnnxWorkerResponse { Ok = true, Tags = ToTagDtos(pixaiBmpTags) }, Array.Empty<byte>());
                }

            case OnnxWorkerCommands.PixaiEmbeddingPath:
                await EnsurePixaiLoadedAsync(pixai, req.ModelDir, ct).ConfigureAwait(false);
                RequireNonEmpty(req.ImagePath, nameof(req.ImagePath));
                var emb = await pixai.GetEmbeddingAsync(req.ImagePath!).ConfigureAwait(false);
                return (
                    new OnnxWorkerResponse
                    {
                        Ok = true,
                        HasEmbedding = emb != null,
                        EmbeddingDim = emb?.Length ?? 0
                    },
                    emb != null ? OnnxWorkerProtocol.PackFloats(emb) : Array.Empty<byte>());

            case OnnxWorkerCommands.PixaiEmbeddingsBatch:
                await EnsurePixaiLoadedAsync(pixai, req.ModelDir, ct).ConfigureAwait(false);
                var batchPaths = req.ImagePaths ?? new List<string>();
                var batchEmbs = await pixai.GetEmbeddingsBatchAsync(batchPaths).ConfigureAwait(false);
                int dim = batchEmbs.Count > 0 ? batchEmbs[0].Length : 0;
                var flat = new float[batchEmbs.Count * dim];
                for (int i = 0; i < batchEmbs.Count; i++)
                    Array.Copy(batchEmbs[i], 0, flat, i * dim, dim);
                return (
                    new OnnxWorkerResponse
                    {
                        Ok = true,
                        BatchCount = batchEmbs.Count,
                        EmbeddingDim = dim
                    },
                    OnnxWorkerProtocol.PackFloats(flat));

            case OnnxWorkerCommands.PixaiPredictWithEmbeddingRgba:
                ApplyPixaiMode(pixai, req.UseAllCategories);
                await EnsurePixaiLoadedAsync(pixai, req.ModelDir, ct).ConfigureAwait(false);
                using (var bmp = OnnxWorkerProtocol.UnpackBitmapRgba(payload, req.Width, req.Height))
                {
                    var (tags, embedding) = await pixai.PredictWithEmbeddingAsync(bmp, ct).ConfigureAwait(false);
                    return (
                        new OnnxWorkerResponse
                        {
                            Ok = true,
                            Tags = ToTagDtos(tags),
                            HasEmbedding = embedding != null,
                            EmbeddingDim = embedding?.Length ?? 0
                        },
                        embedding != null ? OnnxWorkerProtocol.PackFloats(embedding) : Array.Empty<byte>());
                }

            case OnnxWorkerCommands.PixaiEncodeRegionRgba:
                RequireNonEmpty(req.ModelDir, nameof(req.ModelDir));
                using (var bmp = OnnxWorkerProtocol.UnpackBitmapRgba(payload, req.Width, req.Height))
                {
                    var regionVec = await pixai.EncodeSearchRegionAsync(bmp, req.ModelDir!, ct).ConfigureAwait(false);
                    return (
                        new OnnxWorkerResponse
                        {
                            Ok = true,
                            HasEmbedding = true,
                            EmbeddingDim = regionVec.Length
                        },
                        OnnxWorkerProtocol.PackFloats(regionVec));
                }

            case OnnxWorkerCommands.PixaiRelease:
                pixai.ReleaseSession();
                return (new OnnxWorkerResponse { Ok = true }, Array.Empty<byte>());

            // ==================== Kaloscope 3.0 ====================
            case OnnxWorkerCommands.KaloscopeConfigureMem:
                getKaloscope().ConfigureGpuMemLimitMb(req.GpuMemLimitMb);
                return (new OnnxWorkerResponse { Ok = true }, Array.Empty<byte>());

            case OnnxWorkerCommands.KaloscopeLoad:
                var kLoad = getKaloscope();
                if (req.GpuMemLimitMb > 0)
                    kLoad.ConfigureGpuMemLimitMb(req.GpuMemLimitMb);
                await kLoad.EnsureLoadedAsync(ct).ConfigureAwait(false);
                return (new OnnxWorkerResponse { Ok = true }, Array.Empty<byte>());

            case OnnxWorkerCommands.KaloscopeInferBatch:
                var kInfer = getKaloscope();
                if (req.GpuMemLimitMb > 0)
                    kInfer.ConfigureGpuMemLimitMb(req.GpuMemLimitMb);
                var kPaths = req.ImagePaths ?? new List<string>();
                var kResults = await kInfer.InferBatchAsync(kPaths, ct).ConfigureAwait(false);
                return PackKaloscopeBatchResponse(kResults);

            case OnnxWorkerCommands.KaloscopeRelease:
                getKaloscope().ReleaseSession();
                return (new OnnxWorkerResponse { Ok = true }, Array.Empty<byte>());

            // ==================== SSCD ====================
            case OnnxWorkerCommands.SscdValidate:
                await getSscd().ValidateModelAsync(ct).ConfigureAwait(false);
                return (new OnnxWorkerResponse { Ok = true }, Array.Empty<byte>());

            case OnnxWorkerCommands.SscdEncodeRgba:
                using (var bmp = OnnxWorkerProtocol.UnpackBitmapRgba(payload, req.Width, req.Height))
                {
                    var sscdVec = await getSscd().EncodeAsync(bmp, ct).ConfigureAwait(false);
                    return (
                        new OnnxWorkerResponse
                        {
                            Ok = true,
                            HasEmbedding = true,
                            EmbeddingDim = sscdVec.Length
                        },
                        OnnxWorkerProtocol.PackFloats(sscdVec));
                }

            case OnnxWorkerCommands.SscdRelease:
                getSscd().ReleaseSession();
                return (new OnnxWorkerResponse { Ok = true }, Array.Empty<byte>());

            default:
                throw new ArgumentException($"Unknown ONNX worker command: {req.Cmd}");
        }
    }

    private static (OnnxWorkerResponse Response, byte[] Payload) PackKaloscopeBatchResponse(
        IReadOnlyList<KaloscopeInferenceResult?> results)
    {
        int embDim = KaloscopeArtistConstants.EmbeddingDim;
        int validCount = results.Count(r => r != null);
        var flatEmbeddings = new float[validCount * embDim];
        var items = new List<OnnxWorkerKaloscopeItemDto>(results.Count);
        int offset = 0;

        foreach (var item in results)
        {
            if (item == null)
            {
                items.Add(new OnnxWorkerKaloscopeItemDto { Valid = false });
                continue;
            }

            Array.Copy(item.StyleEmbedding256, 0, flatEmbeddings, offset, embDim);
            items.Add(new OnnxWorkerKaloscopeItemDto
            {
                Valid = true,
                Top1ClassId = item.Top1ClassId,
                Top1Probability = item.Top1Prob,
                Top1ArtistName = item.Top1ArtistName,
                EmbeddingOffsetFloats = offset
            });
            offset += embDim;
        }

        return (
            new OnnxWorkerResponse
            {
                Ok = true,
                EmbeddingDim = embDim,
                KaloscopeItems = items
            },
            OnnxWorkerProtocol.PackFloats(flatEmbeddings));
    }

    private static async Task EnsureWdLoadedAsync(OnnxTagService wd, string? modelDir, CancellationToken ct)
    {
        if (!wd.IsModelLoaded && !string.IsNullOrWhiteSpace(modelDir))
            await wd.LoadModelAsync(modelDir, ct).ConfigureAwait(false);
    }

    private static async Task EnsurePixaiLoadedAsync(PixaiTagService pixai, string? modelDir, CancellationToken ct)
    {
        if (!pixai.IsModelLoaded && !string.IsNullOrWhiteSpace(modelDir))
            await pixai.LoadModelAsync(modelDir, ct).ConfigureAwait(false);
    }

    private static void ApplyPixaiMode(PixaiTagService pixai, bool useAllCategories)
    {
        if (useAllCategories)
            pixai.SetAllCategoriesMode();
        else
            pixai.SetEnsembleMode();
    }

    private static KaloscopeArtistService EnsureKaloscope(
        ref KaloscopeArtistService? instance,
        ref string? currentRoot,
        string? requestRoot,
        string? appBaseDir,
        string defaultRoot)
    {
        var root = !string.IsNullOrWhiteSpace(requestRoot) ? requestRoot : defaultRoot;
        if (instance == null || !string.Equals(currentRoot, root, StringComparison.OrdinalIgnoreCase))
        {
            instance?.Dispose();
            instance = new KaloscopeArtistService(root, appBaseDir);
            currentRoot = root;
        }
        return instance;
    }

    private static SscdEmbeddingService EnsureSscd(
        ref SscdEmbeddingService? instance,
        ref string? currentRoot,
        string? requestRoot,
        string defaultRoot)
    {
        var root = !string.IsNullOrWhiteSpace(requestRoot) ? requestRoot : defaultRoot;
        if (instance == null || !string.Equals(currentRoot, root, StringComparison.OrdinalIgnoreCase))
        {
            instance?.Dispose();
            instance = new SscdEmbeddingService(root);
            currentRoot = root;
        }
        return instance;
    }

    private static List<OnnxWorkerTagDto> ToTagDtos(IReadOnlyList<ImageManager.Core.Services.TagPrediction> tags)
    {
        var list = new List<OnnxWorkerTagDto>(tags.Count);
        foreach (var t in tags)
            list.Add(new OnnxWorkerTagDto { Name = t.TagName, Confidence = t.Confidence });
        return list;
    }

    private static void RequireNonEmpty(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"Missing required parameter '{name}'.", name);
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
                return args[i + 1];
        }
        return null;
    }

    private static async Task WatchParentProcessAsync(int parentPid, CancellationTokenSource hostCts)
    {
        try
        {
            using var parent = Process.GetProcessById(parentPid);
            while (!hostCts.IsCancellationRequested)
            {
                if (parent.HasExited)
                {
                    AppLogger.Info($"[OnnxWorker] Parent pid={parentPid} exited; terminating worker.");
                    hostCts.Cancel();
                    await Task.Delay(500).ConfigureAwait(false);
                    Environment.Exit(0);
                    return;
                }
                await Task.Delay(1500, hostCts.Token).ConfigureAwait(false);
            }
        }
        catch (ArgumentException)
        {
            // Parent process already exited before watchdog attached.
            hostCts.Cancel();
            Environment.Exit(0);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[OnnxWorker] Parent watchdog stopped: {ex.Message}");
        }
    }

    private static void TryLoadNativeOnnxRuntime()
    {
        var exeDir = AppContext.BaseDirectory;
        var runtimesPath = Path.Combine(exeDir, "runtimes", "win-x64", "native", "onnxruntime.dll");
        var rootPath = Path.Combine(exeDir, "onnxruntime.dll");
        var targetPath = File.Exists(rootPath) ? rootPath
                       : File.Exists(runtimesPath) ? runtimesPath
                       : null;
        if (targetPath == null)
        {
            AppLogger.Error($"onnxruntime.dll NOT FOUND in exeDir={exeDir}");
            return;
        }

        try
        {
            var fi = new FileInfo(targetPath);
            NativeLibrary.Load(targetPath);
            AppLogger.Info($"[OnnxWorker] NativeLibrary.Load OK: {targetPath} size={fi.Length}");
        }
        catch (Exception ex)
        {
            AppLogger.Error($"[OnnxWorker] NativeLibrary.Load FAIL: path={targetPath} err={ex.Message}");
        }
    }
}
