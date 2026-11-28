using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using ImageManager.Common.Helpers;

namespace ImageManager.Infrastructure.Services.Inference;

/// <summary>
/// Manages an on-demand out-of-process ONNX CUDA worker (ImageManager.App --onnx-worker)
/// over a private Windows named pipe. When idle or explicitly released, the worker process
/// terminates so the OS reclaims 100% of native CUDA/cuDNN/ONNX Runtime RAM and VRAM.
/// </summary>
public sealed class OnnxWorkerClient : IDisposable
{
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultKeepAliveIdleTimeout = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan IdleCheckInterval = TimeSpan.FromSeconds(10);

    private readonly string _modelsRoot;
    private readonly string? _workerExecutableOverride;
    private readonly IReadOnlyList<string>? _workerBaseArgsOverride;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _keepAliveIdleTimeout;

    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly object _idleLock = new();

    private Process? _workerProcess;
    private NamedPipeServerStream? _pipe;
    private CancellationTokenSource? _idleMonitorCts;
    private long _nextRequestId;
    private long _generationCounter;
    private long _activeGeneration;
    private long _lastActivityTimestamp = Stopwatch.GetTimestamp();
    private int _inFlightRequests;
    private int _keepAliveSessions;
    private bool _disposed;

    public OnnxWorkerClient(
        string modelsRoot,
        string? workerExecutablePath = null,
        IReadOnlyList<string>? workerBaseArgs = null,
        TimeSpan? idleTimeout = null,
        TimeSpan? keepAliveIdleTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot))
            throw new ArgumentException("Models root path is required.", nameof(modelsRoot));

        _modelsRoot = modelsRoot;
        _workerExecutableOverride = workerExecutablePath;
        _workerBaseArgsOverride = workerBaseArgs;
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
        _keepAliveIdleTimeout = keepAliveIdleTimeout ?? DefaultKeepAliveIdleTimeout;
    }

    public long ActiveGeneration => Volatile.Read(ref _activeGeneration);

    public bool IsWorkerRunning
    {
        get
        {
            var proc = _workerProcess;
            return Volatile.Read(ref _activeGeneration) > 0 && proc is { HasExited: false };
        }
    }

    public bool IsRunningGeneration(long generation)
    {
        if (generation <= 0)
            return false;
        var proc = _workerProcess;
        return Volatile.Read(ref _activeGeneration) == generation && proc is { HasExited: false };
    }

    public IDisposable BeginKeepAliveSession()
    {
        Interlocked.Increment(ref _keepAliveSessions);
        Volatile.Write(ref _lastActivityTimestamp, Stopwatch.GetTimestamp());
        return new KeepAliveLease(this);
    }

    internal async Task<(OnnxWorkerResponse Response, byte[] Payload, long Generation)> SendAsync(
        OnnxWorkerRequest request,
        ReadOnlyMemory<byte> payload = default,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        Interlocked.Increment(ref _inFlightRequests);
        Volatile.Write(ref _lastActivityTimestamp, Stopwatch.GetTimestamp());
        try
        {
            await _requestLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                for (int attempt = 0; attempt < 2; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    await EnsureWorkerStartedAsync(ct).ConfigureAwait(false);

                    long gen = Volatile.Read(ref _activeGeneration);
                    request.Id = Interlocked.Increment(ref _nextRequestId);
                    var pipe = _pipe ?? throw new IOException("ONNX worker pipe is not connected.");

                    try
                    {
                        await OnnxWorkerProtocol.WriteFrameAsync(pipe, request, payload, ct)
                            .ConfigureAwait(false);

                        var frame = await OnnxWorkerProtocol.ReadFrameAsync<OnnxWorkerResponse>(pipe, ct)
                            .ConfigureAwait(false);
                        if (frame is null)
                            throw new EndOfStreamException("ONNX worker exited before sending a response.");

                        var (response, responsePayload) = frame.Value;
                        if (response.Id != request.Id)
                            throw new IOException($"ONNX worker response id mismatch: expected {request.Id}, got {response.Id}.");

                        Volatile.Write(ref _lastActivityTimestamp, Stopwatch.GetTimestamp());
                        if (!response.Ok)
                            throw OnnxWorkerProtocol.RecreateRemoteException(response);

                        return (response, responsePayload, gen);
                    }
                    catch (OperationCanceledException)
                    {
                        // Kill worker on mid-request cancellation so the next caller never reads a stale frame.
                        ForceTerminateWorker();
                        throw;
                    }
                    catch (Exception ex) when (attempt == 0 && !ct.IsCancellationRequested && IsRecoverableTransportError(ex))
                    {
                        AppLogger.Warn($"[OnnxWorker] IPC interrupted ({ex.Message}); restarting worker once.");
                        ForceTerminateWorker();
                    }
                }

                throw new InvalidOperationException("ONNX worker failed repeatedly.");
            }
            finally
            {
                Volatile.Write(ref _lastActivityTimestamp, Stopwatch.GetTimestamp());
                _requestLock.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightRequests);
        }
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        var (response, _, _) = await SendAsync(new OnnxWorkerRequest { Cmd = OnnxWorkerCommands.Ping }, default, ct)
            .ConfigureAwait(false);
        return response.Ok;
    }

    internal void TrySendReleaseIfRunning(string command)
    {
        if (_disposed || !IsWorkerRunning)
            return;

        if (!_requestLock.Wait(TimeSpan.FromSeconds(2)))
            return;

        try
        {
            if (_disposed || _pipe is null || _workerProcess is null || _workerProcess.HasExited)
                return;

            var req = new OnnxWorkerRequest
            {
                Id = Interlocked.Increment(ref _nextRequestId),
                Cmd = command
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            OnnxWorkerProtocol.WriteFrameAsync(_pipe, req, default, cts.Token).GetAwaiter().GetResult();
            _ = OnnxWorkerProtocol.ReadFrameAsync<OnnxWorkerResponse>(_pipe, cts.Token).GetAwaiter().GetResult();
            Volatile.Write(ref _lastActivityTimestamp, Stopwatch.GetTimestamp());
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[OnnxWorker] Release command '{command}' failed: {ex.Message}");
            ForceTerminateWorker();
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public void ShutdownWorker(string reason = "explicit release")
    {
        StopIdleMonitor();
        if (!_requestLock.Wait(TimeSpan.FromSeconds(3)))
        {
            AppLogger.Warn($"[OnnxWorker] Timed out waiting for lock during shutdown ({reason}); forcing termination.");
            ForceTerminateWorker();
            return;
        }

        try
        {
            ShutdownWorkerCore(reason);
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
        ShutdownWorker("dispose");
        _requestLock.Dispose();
    }

    private TimeSpan EffectiveIdleTimeout => Volatile.Read(ref _keepAliveSessions) > 0
        ? _keepAliveIdleTimeout
        : _idleTimeout;

    private async Task EnsureWorkerStartedAsync(CancellationToken ct)
    {
        if (_workerProcess is { HasExited: false } && _pipe is { IsConnected: true } && Volatile.Read(ref _activeGeneration) > 0)
            return;

        ForceTerminateWorker();

        var (exePath, baseArgs) = ResolveWorkerCommand();
        var pipeName = $"imgmgr-onnx-{Environment.ProcessId}-{Guid.NewGuid():N}";
        var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
        };

        foreach (var arg in baseArgs)
            psi.ArgumentList.Add(arg);

        psi.ArgumentList.Add(OnnxInferenceWorkerHost.WorkerFlag);
        psi.ArgumentList.Add("--pipe");
        psi.ArgumentList.Add(pipeName);
        psi.ArgumentList.Add("--parent-pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        psi.ArgumentList.Add("--models-root");
        psi.ArgumentList.Add(_modelsRoot);

        var startupOutput = new List<string>(8);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                AppLogger.Info($"[OnnxWorker] {e.Data}");
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lock (startupOutput)
                {
                    if (startupOutput.Count < 8)
                        startupOutput.Add(e.Data);
                }
                AppLogger.Info($"[OnnxWorker] {e.Data}");
            }
        };

        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startupCts.CancelAfter(StartupTimeout);
        process.Exited += (_, _) =>
        {
            try { startupCts.Cancel(); }
            catch (ObjectDisposedException) { }
        };

        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Failed to start ONNX worker process: {exePath}");

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await pipe.WaitForConnectionAsync(startupCts.Token).ConfigureAwait(false);

            // Handshake ping verifies host initialization completed cleanly.
            var pingReq = new OnnxWorkerRequest
            {
                Id = Interlocked.Increment(ref _nextRequestId),
                Cmd = OnnxWorkerCommands.Ping
            };
            await OnnxWorkerProtocol.WriteFrameAsync(pipe, pingReq, default, startupCts.Token)
                .ConfigureAwait(false);
            var pingResp = await OnnxWorkerProtocol.ReadFrameAsync<OnnxWorkerResponse>(pipe, startupCts.Token)
                .ConfigureAwait(false);
            if (pingResp is null || !pingResp.Value.Header.Ok)
                throw new InvalidOperationException("ONNX worker failed initial ping handshake.");

            _workerProcess = process;
            _pipe = pipe;
            long gen = Interlocked.Increment(ref _generationCounter);
            Volatile.Write(ref _activeGeneration, gen);
            Volatile.Write(ref _lastActivityTimestamp, Stopwatch.GetTimestamp());
            EnsureIdleMonitorStarted();

            AppLogger.Info($"[OnnxWorker] Started isolated CUDA worker pid={process.Id} gen={gen}");
        }
        catch (Exception ex)
        {
            try { pipe.Dispose(); } catch { }
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
            finally
            {
                process.Dispose();
            }

            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);

            string stderrHint;
            lock (startupOutput)
                stderrHint = startupOutput.Count > 0 ? $" | stderr: {string.Join(" ; ", startupOutput)}" : string.Empty;

            throw new InvalidOperationException($"ONNX worker startup failed: {ex.Message}{stderrHint}", ex);
        }
    }

    private (string ExecutablePath, IReadOnlyList<string> BaseArgs) ResolveWorkerCommand()
    {
        if (!string.IsNullOrWhiteSpace(_workerExecutableOverride))
            return (_workerExecutableOverride, _workerBaseArgsOverride ?? Array.Empty<string>());

        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
            throw new InvalidOperationException("Cannot resolve current executable path for ONNX worker.");

        var fileName = Path.GetFileName(processPath);
        if (fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            var entryDll = Assembly.GetEntryAssembly()?.Location;
            if (!string.IsNullOrWhiteSpace(entryDll) && File.Exists(entryDll))
                return (processPath, new[] { entryDll });
        }

        return (processPath, Array.Empty<string>());
    }

    private void ShutdownWorkerCore(string reason)
    {
        var process = _workerProcess;
        var pipe = _pipe;
        if (process is null && pipe is null)
            return;

        int? pid = null;
        try { pid = process?.Id; } catch { }

        try
        {
            if (process is { HasExited: false } && pipe is { IsConnected: true })
            {
                var req = new OnnxWorkerRequest
                {
                    Id = Interlocked.Increment(ref _nextRequestId),
                    Cmd = OnnxWorkerCommands.Shutdown
                };
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                OnnxWorkerProtocol.WriteFrameAsync(pipe, req, default, cts.Token).GetAwaiter().GetResult();
                try
                {
                    _ = OnnxWorkerProtocol.ReadFrameAsync<OnnxWorkerResponse>(pipe, cts.Token).GetAwaiter().GetResult();
                }
                catch { }
                process.WaitForExit(2000);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[OnnxWorker] Graceful shutdown failed ({reason}): {ex.Message}");
        }
        finally
        {
            ForceTerminateWorker();
            AppLogger.Info($"[OnnxWorker] Isolated worker stopped (pid={pid}, reason={reason})");
            AppLogger.Memory("OnnxWorker.AfterShutdown");
        }
    }

    private void ForceTerminateWorker()
    {
        Volatile.Write(ref _activeGeneration, 0);
        StopIdleMonitor();

        var pipe = Interlocked.Exchange(ref _pipe, null);
        var process = Interlocked.Exchange(ref _workerProcess, null);

        if (pipe is not null)
        {
            try { pipe.Dispose(); } catch { }
        }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[OnnxWorker] Process kill failed: {ex.Message}");
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private void EnsureIdleMonitorStarted()
    {
        if (_idleTimeout <= TimeSpan.Zero)
            return;

        lock (_idleLock)
        {
            if (_disposed)
                return;
            if (_idleMonitorCts != null && !_idleMonitorCts.IsCancellationRequested)
                return;

            _idleMonitorCts?.Dispose();
            _idleMonitorCts = new CancellationTokenSource();
            var ct = _idleMonitorCts.Token;
            _ = Task.Run(() => IdleMonitorLoopAsync(ct), ct);
        }
    }

    private void StopIdleMonitor()
    {
        lock (_idleLock)
        {
            if (_idleMonitorCts != null)
            {
                try
                {
                    _idleMonitorCts.Cancel();
                    _idleMonitorCts.Dispose();
                }
                catch { }
                _idleMonitorCts = null;
            }
        }
    }

    private async Task IdleMonitorLoopAsync(CancellationToken ct)
    {
        var interval = _idleTimeout < IdleCheckInterval
            ? TimeSpan.FromMilliseconds(Math.Max(100, _idleTimeout.TotalMilliseconds / 2))
            : IdleCheckInterval;
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (_disposed || !IsWorkerRunning)
                    break;

                if (Volatile.Read(ref _inFlightRequests) > 0)
                    continue;

                var elapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastActivityTimestamp));
                var limit = EffectiveIdleTimeout;
                if (elapsed < limit)
                    continue;

                if (!_requestLock.Wait(0))
                    continue;

                try
                {
                    if (_disposed || !IsWorkerRunning || Volatile.Read(ref _inFlightRequests) > 0)
                        continue;

                    if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastActivityTimestamp)) >= EffectiveIdleTimeout)
                    {
                        ShutdownWorkerCore($"idle {EffectiveIdleTimeout.TotalSeconds:0}s");
                        break;
                    }
                }
                finally
                {
                    _requestLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[OnnxWorker] Idle monitor loop failed: {ex.Message}");
        }
    }

    private static bool IsRecoverableTransportError(Exception ex)
        => ex is EndOfStreamException or IOException;

    private sealed class KeepAliveLease(OnnxWorkerClient owner) : IDisposable
    {
        private OnnxWorkerClient? _owner = owner;

        public void Dispose()
        {
            var released = Interlocked.Exchange(ref _owner, null);
            if (released is not null)
            {
                Interlocked.Decrement(ref released._keepAliveSessions);
                Volatile.Write(ref released._lastActivityTimestamp, Stopwatch.GetTimestamp());
            }
        }
    }
}
