using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using Xunit;

namespace CacheLocation.UnitTests;

public sealed class SandboxIsolationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "ImageManager-sandbox-tests-" + Guid.NewGuid().ToString("N"));

    private string At(string relative) => Path.Combine(_root, relative);

    [Fact]
    public void Parser_WithoutArgs_ReturnsDefaultNonSandboxOptions()
    {
        Assert.True(WorkspaceLaunchOptionsParser.TryParse([], out var options, out var error));
        Assert.Null(error);
        Assert.False(options.IsSandboxMode);
        Assert.Equal(string.Empty, options.SandboxName);
        Assert.Null(options.CacheDirectoryOverride);
        Assert.Null(options.ModelsDirectoryOverride);
        Assert.Null(options.RuntimesDirectoryOverride);
    }

    [Fact]
    public void Parser_ParsesSpaceAndEqualsSandboxFlags()
    {
        var cache = At("sandboxes/thesis-demo");
        var models = At("main/models");
        var runtimes = At("main/runtimes");

        var args = new[]
        {
            "--cache-dir", cache + Path.DirectorySeparatorChar,
            $"--models-dir={models}",
            "--runtime-dir", runtimes,
            "--sandbox-name=答辩演示"
        };

        Assert.True(WorkspaceLaunchOptionsParser.TryParse(args, out var options, out var error));
        Assert.Null(error);
        Assert.True(options.IsSandboxMode);
        Assert.Equal("答辩演示", options.SandboxName);
        Assert.Equal(Path.GetFullPath(cache), options.CacheDirectoryOverride);
        Assert.Equal(Path.GetFullPath(models), options.ModelsDirectoryOverride);
        Assert.Equal(Path.GetFullPath(runtimes), options.RuntimesDirectoryOverride);
    }

    [Fact]
    public void Parser_DerivesSandboxNameFromCacheDirectoryLeaf()
    {
        var cache = At("sandboxes/exp-bench");
        Assert.True(WorkspaceLaunchOptionsParser.TryParse(["--cache-dir", cache], out var options, out var error));
        Assert.Null(error);
        Assert.True(options.IsSandboxMode);
        Assert.Equal("exp-bench", options.SandboxName);
    }

    [Theory]
    [InlineData("--cache-dir")]
    [InlineData("--cache-dir", "relative/path")]
    [InlineData("--cache-dir=")]
    [InlineData("--cache-dir", "--models-dir", @"G:\models")]
    [InlineData("--models-dir", "relative-models")]
    [InlineData("--runtime-dir")]
    [InlineData("--sandbox-name", "demo-only")]
    public void Parser_RejectsInvalidOrIncompleteArguments(params string[] args)
    {
        Assert.False(WorkspaceLaunchOptionsParser.TryParse(args, out var options, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.False(options.IsSandboxMode);
    }

    [Fact]
    public void WorkspaceStoragePaths_KeepsCustomStoresInsideSandboxEvenWhenModelsOverridden()
    {
        var sandboxDir = At("sandbox/demo");
        var sharedModelsDir = At("main/models");
        var sharedRuntimesDir = At("main/runtimes");

        var paths = WorkspaceStoragePaths.FromCacheDirectory(sandboxDir, sharedModelsDir, sharedRuntimesDir);

        Assert.Equal(Path.GetFullPath(sandboxDir), paths.CacheDirectory);
        Assert.Equal(Path.GetFullPath(sharedModelsDir), paths.PretrainedModelsDirectory);
        Assert.Equal(Path.GetFullPath(sharedRuntimesDir), paths.RuntimesDirectory);
        Assert.Equal(Path.Combine(Path.GetFullPath(sandboxDir), "models"), paths.CustomStoresDirectory);
        Assert.True(paths.IsModelsDirectoryOverridden);
        Assert.True(paths.IsRuntimesDirectoryOverridden);
    }

    [Fact]
    public void Qwen3VlEmbeddingService_UsesSharedModelsAndRuntimesOverrides()
    {
        var sandboxDir = At("sandbox/demo");
        var sharedModelsDir = At("main/models");
        var sharedRuntimesDir = At("main/runtimes");

        using var service = new Qwen3VlEmbeddingService(
            sandboxDir,
            modelsRootDirectory: sharedModelsDir,
            runtimesRootDirectory: sharedRuntimesDir);

        Assert.Equal(Path.Combine(sharedModelsDir, Qwen3VlEmbeddingService.DefaultModelKey), service.ModelDirectory);
        Assert.Equal(Path.Combine(sharedRuntimesDir, "qwen3-vl", ".venv"), service.RuntimeDirectory);
        Assert.Equal(Path.Combine(sharedRuntimesDir, "qwen3-vl", ".venv", "Scripts", "python.exe"), service.PythonExecutablePath);

        var directVenvDir = At("custom-venv/.venv");
        using var directVenvService = new Qwen3VlEmbeddingService(
            sandboxDir,
            modelsRootDirectory: Path.Combine(sharedModelsDir, Qwen3VlEmbeddingService.DefaultModelKey),
            runtimesRootDirectory: directVenvDir);

        Assert.Equal(Path.Combine(sharedModelsDir, Qwen3VlEmbeddingService.DefaultModelKey), directVenvService.ModelDirectory);
        Assert.Equal(directVenvDir, directVenvService.RuntimeDirectory);
    }

    [Fact]
    public void EnsembleTagService_DoesNotLoadPrivateMainLibraryCustomStoresInSandbox()
    {
        var mainModelsDir = At("main/models");
        var sandboxDir = At("sandbox/demo");
        Directory.CreateDirectory(mainModelsDir);
        Directory.CreateDirectory(sandboxDir);

        // Seed main library models directory with private legacy artist/character files
        var seededArtist = new ArtistEmbeddingStore(KaloscopeArtistConstants.EmbeddingDim);
        var artistVec = new float[KaloscopeArtistConstants.EmbeddingDim];
        artistVec[0] = 1f;
        seededArtist.Add("private_main_artist", artistVec, imageCount: 5);
        seededArtist.Save(Path.Combine(mainModelsDir, "artist_embeddings.bin"));

        var seededChar = new CharacterEmbeddingStore(1024);
        var charVec = new float[1024];
        charVec[0] = 1f;
        seededChar.Add("private_main_character", charVec, imageCount: 3);
        seededChar.Save(Path.Combine(mainModelsDir, "character_embeddings.bin"));
        File.WriteAllText(Path.Combine(mainModelsDir, "artist_names.txt"), "private_main_artist\t私有画师");

        var sandboxPaths = WorkspaceStoragePaths.FromCacheDirectory(sandboxDir, mainModelsDir);
        var sandboxArtistStore = new ArtistEmbeddingStore(KaloscopeArtistConstants.EmbeddingDim);
        var sandboxCharStore = new CharacterEmbeddingStore(1024);
        var chineseLib = new ChineseTagLibrary();

        using var wdService = new OnnxTagService();
        using var wdRating = new WdRatingService(wdService);
        using var pixai = new PixaiTagService();
        using var ensemble = new EnsembleTagService(
            wdRating,
            pixai,
            new TagResultMerger(chineseLib),
            chineseLib,
            sandboxArtistStore,
            sandboxCharStore,
            sandboxPaths);

        var resolvedStoresRoot = ensemble.ResolveCustomStoresRoot(mainModelsDir);
        Assert.Equal(sandboxPaths.CustomStoresDirectory, resolvedStoresRoot);

        ensemble.LoadCustomRecognitionStores(resolvedStoresRoot);

        Assert.Equal(0, sandboxArtistStore.Count);
        Assert.Equal(0, sandboxCharStore.Count);
        Assert.DoesNotContain("private_main_artist", sandboxArtistStore.Artists.Keys);
        Assert.DoesNotContain("private_main_character", sandboxCharStore.Characters.Keys);
        Assert.Null(chineseLib.Lookup("private_main_artist"));
    }

    [Fact]
    public async Task MemorySettingViewModel_LocksCachePathInSandboxMode()
    {
        var originalPath = At("sandbox/demo");
        var observedChanges = new List<bool>();
        var vm = new MemorySettingViewModel(
            originalPath,
            "",
            1, 75, 0.3, 0.35, true, 0.35, 1, 0.15,
            null,
            changed =>
            {
                observedChanges.Add(changed);
                return Task.FromResult(true);
            },
            isCachePathReadOnly: true,
            cachePathModeHint: "沙盒模式已锁定缓存路径");

        Assert.True(vm.IsCachePathReadOnly);
        Assert.False(vm.CanEditCachePath);
        Assert.Equal("沙盒模式已锁定缓存路径", vm.CachePathHintText);

        // Even if mutated programmatically, saving must never report a cache path change.
        vm.CachePath = At("other-dir");
        Assert.True(await vm.SaveSettingsAsync());
        Assert.Equal([false], observedChanges);
        Assert.Equal(originalPath, vm.CachePath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Ignore transient cleanup locks in test temp dir
        }
    }
}
