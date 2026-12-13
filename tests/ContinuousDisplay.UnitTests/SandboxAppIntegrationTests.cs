using ImageManager.App;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using ImageManager.Infrastructure.Video;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ContinuousDisplay.UnitTests;

[Collection("AppStaticState")]
public sealed class SandboxAppIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "ImageManager_SandboxAppTest_" + Guid.NewGuid().ToString("N"));

    private string At(string relative) => Path.Combine(_root, relative);

    [Fact]
    public async Task ConfigureServices_InSandboxMode_SharesPretrainedModelsAndIsolatesCustomStoresAndFallback()
    {
        var mainCacheDir = At("main-cache");
        var mainModelsDir = Path.Combine(mainCacheDir, "models");
        var mainRuntimesDir = Path.Combine(mainCacheDir, "runtimes");
        var sandboxDir = At("sandbox/thesis-demo");

        Directory.CreateDirectory(mainModelsDir);
        Directory.CreateDirectory(mainRuntimesDir);

        // Seed private artist/character stores inside main library's models directory
        var mainArtist = new ArtistEmbeddingStore(KaloscopeArtistConstants.EmbeddingDim);
        var aVec = new float[KaloscopeArtistConstants.EmbeddingDim];
        aVec[0] = 1f;
        mainArtist.Add("main_private_artist", aVec, imageCount: 4);
        mainArtist.Save(Path.Combine(mainModelsDir, "artist_embeddings.bin"));

        var mainChar = new CharacterEmbeddingStore(1024);
        var cVec = new float[1024];
        cVec[0] = 1f;
        mainChar.Add("main_private_character", cVec, imageCount: 2);
        mainChar.Save(Path.Combine(mainModelsDir, "character_embeddings.bin"));

        var storagePaths = WorkspaceStoragePaths.FromCacheDirectory(
            sandboxDir,
            modelsDirectoryOverride: mainModelsDir,
            runtimesDirectoryOverride: mainRuntimesDir);

        using var provider = App.ConfigureServices(storagePaths, isSandboxMode: true);

        // Verify shared read-only pretrained models & runtime paths
        var semantic = provider.GetRequiredService<ISemanticEmbeddingService>();
        Assert.Equal(Path.Combine(mainModelsDir, Qwen3VlEmbeddingService.DefaultModelKey), semantic.ModelDirectory);
        Assert.Equal(Path.Combine(mainRuntimesDir, "qwen3-vl", ".venv"), semantic.RuntimeDirectory);

        var orchestrator = provider.GetRequiredService<AutoTagOrchestrator>();
        Assert.Equal(Path.GetFullPath(mainModelsDir), orchestrator.ModelPath);

        // Verify main library custom recognition stores were NOT leaked into sandbox
        var artistStore = provider.GetRequiredService<IArtistEmbeddingStore>();
        var charStore = provider.GetRequiredService<ICharacterEmbeddingStore>();
        Assert.Equal(0, artistStore.Count);
        Assert.Equal(0, charStore.Count);

        // Verify sandbox created its own fresh empty database in sandboxDir (never migrated from main library)
        Assert.True(File.Exists(Path.Combine(sandboxDir, "data.db")));
        Assert.False(File.Exists(Path.Combine(mainCacheDir, "data.db")));
        var folderRepo = provider.GetRequiredService<IFolderRepository>();
        Assert.Empty(await folderRepo.GetAllAsync());

        // Verify read-only cache fallback is strictly blocked in sandbox mode
        App.ConfigureReadOnlyCacheFallback(provider, isSandboxMode: true, sandboxDir, mainCacheDir);
        Assert.Null(provider.GetRequiredService<ThumbnailCacheService>().ReadOnlyFallbackCacheDirectory);
        Assert.Null(provider.GetRequiredService<VideoOriginalFrameCacheService>().ReadOnlyFallbackCacheDirectory);
    }

    [Fact]
    public void SandboxLaunchOptions_BlocksGlobalCacheDirectoryChangeAndReturnsSandboxPath()
    {
        var sandboxDir = At("sandbox/guard-check");
        var previousOptions = App.LaunchOptions;
        try
        {
            Assert.True(App.TryInitializeLaunchOptions(["--cache-dir", sandboxDir, "--sandbox-name", "guard-check"], out var error));
            Assert.Null(error);
            Assert.True(App.IsSandboxMode);
            Assert.Equal("guard-check", App.SandboxName);

            using var provider = App.ConfigureServices(
                App.LaunchOptions.BuildStoragePaths(sandboxDir),
                isSandboxMode: true);

            Assert.Equal(Path.GetFullPath(sandboxDir), App.GetConfiguredCacheDirectory());
            Assert.Throws<InvalidOperationException>(() => App.RequestCacheDirectoryChange(At("forbidden-global-change")));
        }
        finally
        {
            var restoreArgs = previousOptions.IsSandboxMode
                ? new[] { "--cache-dir", previousOptions.CacheDirectoryOverride! }
                : Array.Empty<string>();
            App.TryInitializeLaunchOptions(restoreArgs, out _);
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Ignore transient cleanup locks
        }
    }
}
