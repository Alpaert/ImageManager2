namespace ImageManager.Core.Models;

/// <summary>
/// 统一描述工作区的四类存储路径域：
/// 1) CacheDirectory：当前工作区/沙盒独占读写根（data.db、缩略图、vectors 侧车、日志等）；
/// 2) CustomStoresDirectory：始终锁定在 CacheDirectory\models 下，存放可写自定义画师/角色库，严禁与主库混用；
/// 3) PretrainedModelsDirectory：预训练模型只读根（pixai / wd14 / kaloscope3 / sscd / qwen3-vl-embedding-2b）；
/// 4) RuntimesDirectory：推理运行环境只读根（qwen3-vl\.venv）。
/// </summary>
public sealed record WorkspaceStoragePaths
{
    public WorkspaceStoragePaths(
        string cacheDirectory,
        string? pretrainedModelsDirectory = null,
        string? runtimesDirectory = null)
    {
        CacheDirectory = NormalizeAbsoluteDirectory(cacheDirectory, nameof(cacheDirectory));
        CustomStoresDirectory = Path.Combine(CacheDirectory, "models");
        PretrainedModelsDirectory = string.IsNullOrWhiteSpace(pretrainedModelsDirectory)
            ? CustomStoresDirectory
            : NormalizeAbsoluteDirectory(pretrainedModelsDirectory, nameof(pretrainedModelsDirectory));
        RuntimesDirectory = string.IsNullOrWhiteSpace(runtimesDirectory)
            ? Path.Combine(CacheDirectory, "runtimes")
            : NormalizeAbsoluteDirectory(runtimesDirectory, nameof(runtimesDirectory));
    }

    public string CacheDirectory { get; }

    public string CustomStoresDirectory { get; }

    public string PretrainedModelsDirectory { get; }

    public string RuntimesDirectory { get; }

    public bool IsModelsDirectoryOverridden =>
        !string.Equals(PretrainedModelsDirectory, CustomStoresDirectory, StringComparison.OrdinalIgnoreCase);

    public bool IsRuntimesDirectoryOverridden =>
        !string.Equals(RuntimesDirectory, Path.Combine(CacheDirectory, "runtimes"), StringComparison.OrdinalIgnoreCase);

    public static WorkspaceStoragePaths FromCacheDirectory(
        string cacheDirectory,
        string? modelsDirectoryOverride = null,
        string? runtimesDirectoryOverride = null) =>
        new(cacheDirectory, modelsDirectoryOverride, runtimesDirectoryOverride);

    public static bool TryNormalizeAbsoluteDirectory(
        string? rawPath,
        string label,
        out string normalized,
        out string error)
    {
        normalized = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = $"{label} 不能为空。";
            return false;
        }

        if (rawPath.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            error = $"{label} 包含无效控制字符。";
            return false;
        }

        var expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(expanded))
        {
            error = $"{label} 必须为完整绝对路径：{rawPath}";
            return false;
        }

        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
            return true;
        }
        catch (Exception ex)
        {
            error = $"{label} 路径格式无效（{rawPath}）：{ex.Message}";
            return false;
        }
    }

    private static string NormalizeAbsoluteDirectory(string path, string label)
    {
        if (!TryNormalizeAbsoluteDirectory(path, label, out var normalized, out var error))
            throw new ArgumentException(error, label);
        return normalized;
    }
}

/// <summary>
/// 由启动命令行解析得到的工作区覆盖选项。未传 --cache-dir 时保持常规主库模式。
/// </summary>
public sealed record WorkspaceLaunchOptions(
    string? CacheDirectoryOverride,
    string? ModelsDirectoryOverride,
    string? RuntimesDirectoryOverride,
    string? ExplicitSandboxName)
{
    public static WorkspaceLaunchOptions Default { get; } = new(null, null, null, null);

    public bool IsSandboxMode => !string.IsNullOrWhiteSpace(CacheDirectoryOverride);

    public string SandboxName
    {
        get
        {
            if (!IsSandboxMode)
                return string.Empty;

            if (!string.IsNullOrWhiteSpace(ExplicitSandboxName))
                return ExplicitSandboxName.Trim();

            var leaf = Path.GetFileName(CacheDirectoryOverride!);
            return string.IsNullOrWhiteSpace(leaf) ? "sandbox" : leaf;
        }
    }

    public WorkspaceStoragePaths BuildStoragePaths(string resolvedCacheDirectory) =>
        WorkspaceStoragePaths.FromCacheDirectory(
            resolvedCacheDirectory,
            ModelsDirectoryOverride,
            RuntimesDirectoryOverride);
}

/// <summary>
/// 纯命令行参数解析器：支持 --cache-dir、--models-dir、--runtime-dir（及 --runtimes-dir）、--sandbox-name。
/// </summary>
public static class WorkspaceLaunchOptionsParser
{
    public const string CacheDirFlag = "--cache-dir";
    public const string ModelsDirFlag = "--models-dir";
    public const string RuntimeDirFlag = "--runtime-dir";
    public const string RuntimesDirAliasFlag = "--runtimes-dir";
    public const string SandboxNameFlag = "--sandbox-name";

    public static bool TryParse(
        string[]? args,
        out WorkspaceLaunchOptions options,
        out string? error)
    {
        options = WorkspaceLaunchOptions.Default;
        error = null;

        if (args is null || args.Length == 0)
            return true;

        string? cacheDir = null;
        string? modelsDir = null;
        string? runtimeDir = null;
        string? sandboxName = null;

        for (int i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (string.IsNullOrEmpty(token))
                continue;

            if (TryMatchOption(token, args, ref i, CacheDirFlag, out var cacheRaw, out error))
            {
                if (error is not null) return false;
                if (!WorkspaceStoragePaths.TryNormalizeAbsoluteDirectory(cacheRaw, CacheDirFlag, out var normalized, out var pathErr))
                {
                    error = pathErr;
                    return false;
                }
                cacheDir = normalized;
                continue;
            }

            if (TryMatchOption(token, args, ref i, ModelsDirFlag, out var modelsRaw, out error))
            {
                if (error is not null) return false;
                if (!WorkspaceStoragePaths.TryNormalizeAbsoluteDirectory(modelsRaw, ModelsDirFlag, out var normalized, out var pathErr))
                {
                    error = pathErr;
                    return false;
                }
                modelsDir = normalized;
                continue;
            }

            if (TryMatchOption(token, args, ref i, RuntimeDirFlag, out var runtimeRaw, out error) ||
                TryMatchOption(token, args, ref i, RuntimesDirAliasFlag, out runtimeRaw, out error))
            {
                if (error is not null) return false;
                if (!WorkspaceStoragePaths.TryNormalizeAbsoluteDirectory(runtimeRaw, RuntimeDirFlag, out var normalized, out var pathErr))
                {
                    error = pathErr;
                    return false;
                }
                runtimeDir = normalized;
                continue;
            }

            if (TryMatchOption(token, args, ref i, SandboxNameFlag, out var nameRaw, out error))
            {
                if (error is not null) return false;
                if (string.IsNullOrWhiteSpace(nameRaw) || nameRaw.IndexOfAny(['\r', '\n', '\0']) >= 0)
                {
                    error = $"{SandboxNameFlag} 不能为空且不能包含控制字符。";
                    return false;
                }
                sandboxName = nameRaw.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(sandboxName) && string.IsNullOrWhiteSpace(cacheDir))
        {
            error = $"指定 {SandboxNameFlag} 时必须同时提供 {CacheDirFlag}，以防止误启动主库。";
            return false;
        }

        options = new WorkspaceLaunchOptions(cacheDir, modelsDir, runtimeDir, sandboxName);
        return true;
    }

    private static bool TryMatchOption(
        string token,
        string[] args,
        ref int index,
        string flag,
        out string? value,
        out string? error)
    {
        value = null;
        error = null;

        if (token.Equals(flag, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Length)
            {
                error = $"启动参数 {flag} 缺少路径或取值。";
                return true;
            }

            var next = args[index + 1];
            if (string.IsNullOrWhiteSpace(next) || next.StartsWith("--", StringComparison.Ordinal))
            {
                error = $"启动参数 {flag} 缺少路径或取值。";
                return true;
            }

            index++;
            value = next;
            return true;
        }

        var prefix = flag + "=";
        if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = token[prefix.Length..];
            if (string.IsNullOrWhiteSpace(value))
                error = $"启动参数 {flag} 缺少路径或取值。";
            return true;
        }

        return false;
    }
}
