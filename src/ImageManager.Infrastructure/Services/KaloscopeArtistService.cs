using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ImageManager.Infrastructure.Services;

/// <summary>
/// Kaloscope 3.0 FP16 ONNX artist recognition service providing 256-dim L2-normalized style embeddings
/// and 44k built-in artist classifier predictions.
/// </summary>
public sealed class KaloscopeArtistService : IKaloscopeArtistService, IDisposable
{
    private const int MinGpuMemLimitMb = 512;
    private const int MaxGpuMemLimitMb = 8192;
    private const int DefaultGpuMemLimitMb = 2048;

    private readonly string _modelsRoot;
    private readonly string _appBaseDir;
    private readonly string _modelPath;
    private readonly OnnxWorkerClient? _workerClient;
    private readonly object _sessionLock = new();

    private volatile IReadOnlyDictionary<int, string> _classNames = new Dictionary<int, string>();
    private InferenceSession? _session;
    private long _gpuMemLimitBytes = DefaultGpuMemLimitMb * 1024L * 1024L;
    private int _gpuMemLimitMb = DefaultGpuMemLimitMb;
    private long _workerLoadedGeneration;
    private bool _disposed;

    /// <summary>
    /// Creates a Kaloscope 3.0 artist service rooted at <paramref name="modelsRoot"/>.
    /// Eagerly loads <c>class_mapping.csv</c> if available so built-in artist name lookups
    /// work in cached rematch mode without initializing the ONNX GPU session.
    /// </summary>
    /// <remarks>
    /// Class mapping lookup order:
    /// 1. <c>{modelsRoot}/kaloscope3/class_mapping.csv</c>
    /// 2. <c>{appBaseDir}/tag-mappings/kaloscope3/class_mapping.csv</c>
    /// When an optional third CSV column (<c>zh_name</c>) is present and non-empty, it is preferred
    /// over the second column (<c>class_name</c>).
    /// </remarks>
    public KaloscopeArtistService(string modelsRoot, string? appBaseDir = null, OnnxWorkerClient? workerClient = null)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot))
            throw new ArgumentException("Models root path must not be empty.", nameof(modelsRoot));

        _modelsRoot = modelsRoot;
        _appBaseDir = string.IsNullOrWhiteSpace(appBaseDir) ? AppContext.BaseDirectory : appBaseDir;
        _modelPath = Path.Combine(_modelsRoot, KaloscopeArtistConstants.ModelKey, KaloscopeArtistConstants.ModelFileName);
        _workerClient = workerClient;

        TryLoadClassMapping();
    }

    /// <inheritdoc />
    public bool IsAvailable => File.Exists(_modelPath);

    /// <inheritdoc />
    public bool IsModelLoaded
    {
        get
        {
            if (_workerClient != null)
                return !_disposed && _workerClient.IsRunningGeneration(Volatile.Read(ref _workerLoadedGeneration));

            lock (_sessionLock)
            {
                return !_disposed && _session != null;
            }
        }
    }

    /// <inheritdoc />
    public int BuiltInClassCount => _classNames.Count;

    /// <inheritdoc />
    public void ConfigureGpuMemLimitMb(int gpuMemLimitMb)
    {
        int clampedMb = Math.Clamp(gpuMemLimitMb, MinGpuMemLimitMb, MaxGpuMemLimitMb);
        long newLimitBytes = clampedMb * 1024L * 1024L;

        bool changed = false;
        lock (_sessionLock)
        {
            if (_disposed)
                return;

            if (_gpuMemLimitBytes == newLimitBytes)
                return;

            _gpuMemLimitBytes = newLimitBytes;
            _gpuMemLimitMb = clampedMb;
            changed = true;
            if (_session != null)
            {
                _session.Dispose();
                _session = null;
                AppLogger.Info($"[kaloscope3] GPU memory limit updated to {clampedMb}MB; session will reload on next inference.");
            }
        }

        if (changed && _workerClient != null)
        {
            Volatile.Write(ref _workerLoadedGeneration, 0);
            _workerClient.TrySendReleaseIfRunning(OnnxWorkerCommands.KaloscopeRelease);
            AppLogger.Info($"[kaloscope3] GPU memory limit updated to {clampedMb}MB (worker session will reload on next inference).");
        }
    }

    /// <inheritdoc />
    public string? GetBuiltInClassName(int classId)
    {
        if (classId < 0)
            return null;

        var map = _classNames;
        return map.TryGetValue(classId, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : null;
    }

    /// <inheritdoc />
    public Task EnsureLoadedAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (IsModelLoaded)
            return Task.CompletedTask;

        if (_workerClient != null)
            return EnsureLoadedViaWorkerAsync(ct);

        return Task.Run(() => EnsureLoadedSync(ct), ct);
    }

    /// <inheritdoc />
    public async Task<KaloscopeInferenceResult?> InferAsync(string imagePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return null;

        var batch = await InferBatchAsync(new[] { imagePath }, ct).ConfigureAwait(false);
        return batch.Count > 0 ? batch[0] : null;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<KaloscopeInferenceResult?>> InferBatchAsync(
        IReadOnlyList<string> imagePaths,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(imagePaths);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (imagePaths.Count == 0)
            return Task.FromResult<IReadOnlyList<KaloscopeInferenceResult?>>(Array.Empty<KaloscopeInferenceResult?>());

        if (_workerClient != null)
            return InferBatchViaWorkerAsync(imagePaths, ct);

        return Task.Run<IReadOnlyList<KaloscopeInferenceResult?>>(() => InferBatchSync(imagePaths, ct), ct);
    }

    /// <inheritdoc />
    public void ReleaseSession()
    {
        if (_workerClient != null)
        {
            Volatile.Write(ref _workerLoadedGeneration, 0);
            _workerClient.TrySendReleaseIfRunning(OnnxWorkerCommands.KaloscopeRelease);
        }

        lock (_sessionLock)
        {
            if (_session != null)
            {
                _session.Dispose();
                _session = null;
                AppLogger.Info("[kaloscope3] ONNX session released.");
            }
        }
    }

    private async Task EnsureLoadedViaWorkerAsync(CancellationToken ct)
    {
        if (_classNames.Count == 0)
            TryLoadClassMapping();

        if (!File.Exists(_modelPath))
            throw new FileNotFoundException($"Kaloscope 3.0 model not found: {_modelPath}", _modelPath);

        var (_, _, gen) = await _workerClient!.SendAsync(new OnnxWorkerRequest
        {
            Cmd = OnnxWorkerCommands.KaloscopeLoad,
            ModelsRoot = _modelsRoot,
            AppBaseDir = _appBaseDir,
            GpuMemLimitMb = Volatile.Read(ref _gpuMemLimitMb)
        }, default, ct).ConfigureAwait(false);

        Volatile.Write(ref _workerLoadedGeneration, gen);
    }

    private async Task<IReadOnlyList<KaloscopeInferenceResult?>> InferBatchViaWorkerAsync(
        IReadOnlyList<string> imagePaths,
        CancellationToken ct)
    {
        if (_classNames.Count == 0)
            TryLoadClassMapping();

        if (!File.Exists(_modelPath))
            throw new FileNotFoundException($"Kaloscope 3.0 model not found: {_modelPath}", _modelPath);

        var (resp, payload, gen) = await _workerClient!.SendAsync(new OnnxWorkerRequest
        {
            Cmd = OnnxWorkerCommands.KaloscopeInferBatch,
            ModelsRoot = _modelsRoot,
            AppBaseDir = _appBaseDir,
            GpuMemLimitMb = Volatile.Read(ref _gpuMemLimitMb),
            ImagePaths = imagePaths.ToList()
        }, default, ct).ConfigureAwait(false);

        Volatile.Write(ref _workerLoadedGeneration, gen);

        var items = resp.KaloscopeItems;
        var results = new KaloscopeInferenceResult?[imagePaths.Count];
        if (items == null || items.Count == 0)
            return results;

        int embDim = resp.EmbeddingDim > 0 ? resp.EmbeddingDim : KaloscopeArtistConstants.EmbeddingDim;
        var flatFloats = OnnxWorkerProtocol.UnpackFloats(payload);

        for (int i = 0; i < items.Count && i < results.Length; i++)
        {
            var item = items[i];
            if (!item.Valid || item.EmbeddingOffsetFloats + embDim > flatFloats.Length)
                continue;

            var style = new float[embDim];
            Array.Copy(flatFloats, item.EmbeddingOffsetFloats, style, 0, embDim);
            var artistName = GetBuiltInClassName(item.Top1ClassId) ?? item.Top1ArtistName;
            results[i] = new KaloscopeInferenceResult(style, item.Top1ClassId, item.Top1Probability, artistName);
        }

        return results;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sessionLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _session?.Dispose();
            _session = null;
        }
    }

    private void EnsureLoadedSync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (_classNames.Count == 0)
            TryLoadClassMapping();

        lock (_sessionLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session != null)
                return;

            ct.ThrowIfCancellationRequested();
            if (!File.Exists(_modelPath))
                throw new FileNotFoundException($"Kaloscope 3.0 model not found: {_modelPath}", _modelPath);

            _session = OnnxSessionFactory.Create(_modelPath, KaloscopeArtistConstants.ModelKey, _gpuMemLimitBytes);
        }
    }

    private KaloscopeInferenceResult?[] InferBatchSync(IReadOnlyList<string> imagePaths, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        int count = imagePaths.Count;
        var results = new KaloscopeInferenceResult?[count];
        const int imageFloats = KaloscopeImagePreprocessor.TensorFloatLength;

        var rawBatch = new float[count * imageFloats];
        var validFlags = new bool[count];

        if (count == 1)
        {
            validFlags[0] = KaloscopeImagePreprocessor.TryPreprocessToBuffer(
                imagePaths[0],
                rawBatch.AsSpan(0, imageFloats));
        }
        else
        {
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount),
                CancellationToken = ct
            };

            Parallel.For(0, count, parallelOptions, i =>
            {
                var dst = rawBatch.AsSpan(i * imageFloats, imageFloats);
                validFlags[i] = KaloscopeImagePreprocessor.TryPreprocessToBuffer(imagePaths[i], dst);
            });
        }

        ct.ThrowIfCancellationRequested();

        var validIndices = new int[count];
        int validCount = 0;
        for (int i = 0; i < count; i++)
        {
            if (!validFlags[i])
                continue;

            if (validCount != i)
                Array.Copy(rawBatch, i * imageFloats, rawBatch, validCount * imageFloats, imageFloats);

            validIndices[validCount++] = i;
        }

        if (validCount == 0)
            return results;

        EnsureLoadedSync(ct);

        var batchMemory = rawBatch.AsMemory(0, validCount * imageFloats);
        var batchTensor = new DenseTensor<float>(
            batchMemory,
            new[] { validCount, 3, KaloscopeImagePreprocessor.InputSize, KaloscopeImagePreprocessor.InputSize });

        try
        {
            var batchOutputs = RunSessionLocked(batchTensor, validCount, ct);
            for (int k = 0; k < validCount; k++)
                results[validIndices[k]] = batchOutputs[k];

            return results;
        }
        catch (Exception ex) when (validCount > 1 && (ex is OnnxRuntimeException || ex is OutOfMemoryException))
        {
            AppLogger.Warn($"[kaloscope3] Batch inference failed (batch={validCount}), falling back to batch=1: {ex.Message}");

            for (int k = 0; k < validCount; k++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var singleMem = rawBatch.AsMemory(k * imageFloats, imageFloats);
                    var singleTensor = new DenseTensor<float>(
                        singleMem,
                        new[] { 1, 3, KaloscopeImagePreprocessor.InputSize, KaloscopeImagePreprocessor.InputSize });
                    var singleOut = RunSessionLocked(singleTensor, 1, ct);
                    results[validIndices[k]] = singleOut[0];
                }
                catch (Exception singleEx) when (singleEx is not OperationCanceledException)
                {
                    AppLogger.Warn($"[kaloscope3] Single-image fallback failed for '{Path.GetFileName(imagePaths[validIndices[k]])}': {singleEx.Message}");
                    results[validIndices[k]] = null;
                }
            }

            return results;
        }
    }

    private KaloscopeInferenceResult?[] RunSessionLocked(
        DenseTensor<float> inputTensor,
        int batchCount,
        CancellationToken ct)
    {
        lock (_sessionLock)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_session == null)
            {
                if (!File.Exists(_modelPath))
                    throw new FileNotFoundException($"Kaloscope 3.0 model not found: {_modelPath}", _modelPath);

                _session = OnnxSessionFactory.Create(_modelPath, KaloscopeArtistConstants.ModelKey, _gpuMemLimitBytes);
            }

            using var outputs = _session.Run(new[]
            {
                NamedOnnxValue.CreateFromTensor("pixel_values", inputTensor)
            });

            var logitsTensor = outputs.First(x => x.Name == "logits").AsTensor<float>();
            var styleTensor = outputs.First(x => x.Name == "style").AsTensor<float>();

            ReadOnlySpan<float> logitsSpan = logitsTensor is DenseTensor<float> denseLogits
                ? denseLogits.Buffer.Span
                : logitsTensor.ToArray().AsSpan();

            ReadOnlySpan<float> styleSpan = styleTensor is DenseTensor<float> denseStyle
                ? denseStyle.Buffer.Span
                : styleTensor.ToArray().AsSpan();

            int embDim = KaloscopeArtistConstants.EmbeddingDim;
            if (styleSpan.Length != batchCount * embDim)
                throw new InvalidDataException(
                    $"Unexpected Kaloscope style tensor length: expected {batchCount * embDim}, got {styleSpan.Length}.");

            if (logitsSpan.Length < batchCount || logitsSpan.Length % batchCount != 0)
                throw new InvalidDataException(
                    $"Unexpected Kaloscope logits tensor length: {logitsSpan.Length} for batch={batchCount}.");

            int numClasses = logitsSpan.Length / batchCount;
            var batchResults = new KaloscopeInferenceResult?[batchCount];

            for (int b = 0; b < batchCount; b++)
            {
                var itemStyleSrc = styleSpan.Slice(b * embDim, embDim);
                var style = new float[embDim];
                bool styleValid = true;
                double normSq = 0.0;

                for (int i = 0; i < embDim; i++)
                {
                    float v = itemStyleSrc[i];
                    if (!float.IsFinite(v))
                    {
                        styleValid = false;
                        break;
                    }
                    style[i] = v;
                    normSq += (double)v * v;
                }

                if (!styleValid || normSq <= 1e-20)
                {
                    AppLogger.Warn($"[kaloscope3] Non-finite or zero style embedding at batch index {b}; skipping item.");
                    batchResults[b] = null;
                    continue;
                }

                EmbeddingMath.Normalize(style);

                var itemLogits = logitsSpan.Slice(b * numClasses, numClasses);
                int top1ClassId = 0;
                float maxLogit = float.NegativeInfinity;
                bool logitsValid = true;

                for (int c = 0; c < numClasses; c++)
                {
                    float v = itemLogits[c];
                    if (!float.IsFinite(v))
                    {
                        logitsValid = false;
                        break;
                    }
                    if (v > maxLogit)
                    {
                        maxLogit = v;
                        top1ClassId = c;
                    }
                }

                if (!logitsValid || !float.IsFinite(maxLogit))
                {
                    AppLogger.Warn($"[kaloscope3] Non-finite logits at batch index {b}; skipping item.");
                    batchResults[b] = null;
                    continue;
                }

                double sumExp = 0.0;
                for (int c = 0; c < numClasses; c++)
                {
                    sumExp += Math.Exp(itemLogits[c] - maxLogit);
                }

                float top1Prob = sumExp > 0.0 && double.IsFinite(sumExp)
                    ? (float)(1.0 / sumExp)
                    : 0f;

                string? top1ArtistName = GetBuiltInClassName(top1ClassId);
                batchResults[b] = new KaloscopeInferenceResult(style, top1ClassId, top1Prob, top1ArtistName);
            }

            return batchResults;
        }
    }

    private void TryLoadClassMapping()
    {
        var candidatePaths = new[]
        {
            Path.Combine(_modelsRoot, KaloscopeArtistConstants.ModelKey, KaloscopeArtistConstants.ClassMappingFileName),
            Path.Combine(_appBaseDir, "tag-mappings", KaloscopeArtistConstants.ModelKey, KaloscopeArtistConstants.ClassMappingFileName)
        };

        foreach (var path in candidatePaths)
        {
            if (!File.Exists(path))
                continue;

            try
            {
                var loaded = ParseClassMappingCsv(path);
                if (loaded.Count > 0)
                {
                    _classNames = loaded;
                    AppLogger.Info($"[kaloscope3] Loaded {loaded.Count} built-in artist classes from {path}");
                    return;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[kaloscope3] Failed to parse class mapping '{path}': {ex.Message}");
            }
        }
    }

    private static Dictionary<int, string> ParseClassMappingCsv(string csvPath)
    {
        var map = new Dictionary<int, string>(45000);
        using var reader = new StreamReader(csvPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        string? line;
        bool isFirstNonEmpty = true;
        while ((line = reader.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var fields = ParseCsvLine(line);
            if (fields.Count < 2)
                continue;

            var idField = fields[0].Trim();
            if (isFirstNonEmpty)
            {
                isFirstNonEmpty = false;
                if (idField.Equals("class_id", StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (!int.TryParse(idField, out int classId) || classId < 0)
                continue;

            var className = fields[1].Trim();
            if (fields.Count >= 3 && !string.IsNullOrWhiteSpace(fields[2]))
                className = fields[2].Trim();

            if (!string.IsNullOrWhiteSpace(className))
                map[classId] = className;
        }

        return map;
    }

    private static List<string> ParseCsvLine(string line)
    {
        var fields = new List<string>(3);
        var current = new StringBuilder(line.Length);
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(ch);
                }
            }
            else
            {
                if (ch == ',')
                {
                    fields.Add(current.ToString());
                    current.Clear();
                }
                else if (ch == '"' && current.Length == 0)
                {
                    inQuotes = true;
                }
                else
                {
                    current.Append(ch);
                }
            }
        }

        fields.Add(current.ToString());
        return fields;
    }
}
