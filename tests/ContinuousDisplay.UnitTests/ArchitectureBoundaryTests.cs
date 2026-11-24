using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using ImageManager.App;
using ImageManager.App.Services;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class ArchitectureBoundaryTests
{
    [Fact]
    public void CoreAssembly_HasNoForbiddenDependencies()
    {
        var coreAssembly = typeof(ImageMeta).Assembly;
        var referencedAssemblies = coreAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToList();

        Assert.DoesNotContain(referencedAssemblies, name => name.StartsWith("ImageManager.App", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedAssemblies, name => name.StartsWith("ImageManager.Infrastructure", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedAssemblies, name => name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedAssemblies, name => name.StartsWith("Microsoft.Data.Sqlite", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void InfrastructureAssembly_HasNoForbiddenDependencies()
    {
        var infraAssembly = typeof(SimilarImageService).Assembly;
        var referencedAssemblies = infraAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToList();

        Assert.DoesNotContain(referencedAssemblies, name => name.StartsWith("ImageManager.App", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedAssemblies, name => name.StartsWith("Avalonia.Controls", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ViewCodeBehind_HasNoServiceLocatorOrDirectSql()
    {
        var baseDir = AppContext.BaseDirectory;
        // Search upwards to find MainWindow.axaml.cs
        var current = new DirectoryInfo(baseDir);
        string? viewFile = null;
        while (current != null)
        {
            var candidate = Path.Combine(current.FullName, "src", "ImageManager.App", "Views", "MainWindow.axaml.cs");
            if (File.Exists(candidate))
            {
                viewFile = candidate;
                break;
            }
            current = current.Parent;
        }

        Assert.NotNull(viewFile);
        var content = File.ReadAllText(viewFile!);

        Assert.DoesNotContain("GetRequiredService", content);
        Assert.DoesNotContain("GetService", content);
        Assert.DoesNotContain("Microsoft.Data.Sqlite", content);
        Assert.DoesNotContain("SqliteConnection", content);
    }

    [Fact]
    public void CompositeRepository_SubInterfaces_AreSegregatedAndImplemented()
    {
        var compositeType = typeof(IImageMetaRepository);
        var implType = typeof(ImageMetaRepository);

        Assert.True(typeof(IImageMetaReadRepository).IsAssignableFrom(compositeType), "IImageMetaRepository must inherit IImageMetaReadRepository");
        Assert.True(typeof(IImageMetaWriteRepository).IsAssignableFrom(compositeType), "IImageMetaRepository must inherit IImageMetaWriteRepository");
        Assert.True(typeof(IImageTagRepository).IsAssignableFrom(compositeType), "IImageMetaRepository must inherit IImageTagRepository");
        Assert.True(typeof(IImageHashRepository).IsAssignableFrom(compositeType), "IImageMetaRepository must inherit IImageHashRepository");

        Assert.True(typeof(IImageMetaReadRepository).IsAssignableFrom(implType), "ImageMetaRepository must implement IImageMetaReadRepository");
        Assert.True(typeof(IImageMetaWriteRepository).IsAssignableFrom(implType), "ImageMetaRepository must implement IImageMetaWriteRepository");
        Assert.True(typeof(IImageTagRepository).IsAssignableFrom(implType), "ImageMetaRepository must implement IImageTagRepository");
        Assert.True(typeof(IImageHashRepository).IsAssignableFrom(implType), "ImageMetaRepository must implement IImageHashRepository");
    }

    [Fact]
    public void DecomposedClasses_ExistAndAreProperlyStructured()
    {
        // 5.2 SimilarImageService decomposition
        var infraAssembly = typeof(SimilarImageService).Assembly;
        var scorerType = infraAssembly.GetType("ImageManager.Infrastructure.Services.SimilarImageScorer");
        var snapshotManagerType = infraAssembly.GetType("ImageManager.Infrastructure.Services.SimilaritySnapshotManager");
        Assert.NotNull(scorerType);
        Assert.NotNull(snapshotManagerType);

        // 5.3 PageManager decomposition
        var pageCacheType = typeof(PageCache);
        var schedulerType = typeof(ThumbnailScheduler);
        Assert.NotNull(pageCacheType);
        Assert.NotNull(schedulerType);
    }

    [Fact]
    public void DiContainer_ResolvesRepositorySubInterfacesToSameInstance()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ImageManager_ArchTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = App.ConfigureServices(tempDir);

            var metaRepo = provider.GetRequiredService<IImageMetaRepository>();
            var readRepo = provider.GetRequiredService<IImageMetaReadRepository>();
            var writeRepo = provider.GetRequiredService<IImageMetaWriteRepository>();
            var tagRepo = provider.GetRequiredService<IImageTagRepository>();
            var hashRepo = provider.GetRequiredService<IImageHashRepository>();

            Assert.NotNull(metaRepo);
            Assert.NotNull(readRepo);
            Assert.NotNull(writeRepo);
            Assert.NotNull(tagRepo);
            Assert.NotNull(hashRepo);

            Assert.Same(metaRepo, readRepo);
            Assert.Same(metaRepo, writeRepo);
            Assert.Same(metaRepo, tagRepo);
            Assert.Same(metaRepo, hashRepo);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Ignore transient test temp directory cleanup
            }
        }
    }

    [Fact]
    public void ViewModels_HaveNoServiceLocatorCalls()
    {
        var baseDir = AppContext.BaseDirectory;
        var current = new DirectoryInfo(baseDir);
        string? vmDir = null;
        while (current != null)
        {
            var candidate = Path.Combine(current.FullName, "src", "ImageManager.App", "ViewModels");
            if (Directory.Exists(candidate))
            {
                vmDir = candidate;
                break;
            }
            current = current.Parent;
        }

        Assert.NotNull(vmDir);
        var csFiles = Directory.GetFiles(vmDir!, "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(csFiles);

        foreach (var file in csFiles)
        {
            var content = File.ReadAllText(file);
            Assert.False(content.Contains("App.Services.") || content.Contains("App.Services?"),
                $"ViewModel {Path.GetFileName(file)} must not use App.Services locator!");
            Assert.False(content.Contains("GetService<"), $"ViewModel {Path.GetFileName(file)} must not call GetService<T>!");
            Assert.False(content.Contains("GetRequiredService<"), $"ViewModel {Path.GetFileName(file)} must not call GetRequiredService<T>!");
        }
    }

    [Fact]
    public void MainWindowViewModel_HasNoInfrastructureTypeReferences()
    {
        var baseDir = AppContext.BaseDirectory;
        var current = new DirectoryInfo(baseDir);
        string? vmDir = null;
        while (current != null)
        {
            var candidate = Path.Combine(current.FullName, "src", "ImageManager.App", "ViewModels");
            if (Directory.Exists(candidate))
            {
                vmDir = candidate;
                break;
            }
            current = current.Parent;
        }

        Assert.NotNull(vmDir);
        var mwFiles = Directory.GetFiles(vmDir!, "MainWindowViewModel*.cs", SearchOption.TopDirectoryOnly);
        Assert.NotEmpty(mwFiles);

        foreach (var file in mwFiles)
        {
            var content = File.ReadAllText(file);
            Assert.False(content.Contains("using ImageManager.Infrastructure"),
                $"{Path.GetFileName(file)} must not have using ImageManager.Infrastructure!");
            Assert.False(content.Contains("ImageManager.Infrastructure."),
                $"{Path.GetFileName(file)} must not reference ImageManager.Infrastructure types directly!");
        }
    }

    [Fact]
    public void DiContainer_ResolvesAllNewCoreInterfacesAndMainWindowViewModel()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ImageManager_ArchDiTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = App.ConfigureServices(tempDir);

            // Verify Core interfaces segregated from Infrastructure are resolvable
            Assert.NotNull(provider.GetRequiredService<IArtistEmbeddingStore>());
            Assert.NotNull(provider.GetRequiredService<ICharacterEmbeddingStore>());
            Assert.NotNull(provider.GetRequiredService<IChineseTagLibrary>());
            Assert.NotNull(provider.GetRequiredService<ITagSearchEngine>());
            Assert.NotNull(provider.GetRequiredService<IAutoTagOrchestrator>());
            Assert.NotNull(provider.GetRequiredService<IVideoService>());
            Assert.NotNull(provider.GetRequiredService<IVideoOriginalFrameCacheService>());
            Assert.NotNull(provider.GetRequiredService<IChineseClipService>());
            Assert.NotNull(provider.GetRequiredService<IHashService>());

            // Verify MainWindowViewModel resolves cleanly with all its dependencies
            var mainVm = provider.GetRequiredService<ImageManager.App.ViewModels.MainWindowViewModel>();
            Assert.NotNull(mainVm);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    [Fact]
    public void CommonAssembly_HasNoExternalDependencies()
    {
        var commonAssembly = typeof(ImageManager.Common.Helpers.AppLogger).Assembly;
        var referencedAssemblies = commonAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToList();

        var forbidden = referencedAssemblies
            .Where(name =>
                !name.StartsWith("System", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("mscorlib", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.True(forbidden.Count == 0,
            $"ImageManager.Common must stay zero-dependency, but referenced: {string.Join(", ", forbidden)}");
    }

    [Fact]
    public void AppLayer_DoesNotAddNewInfrastructureReferences()
    {
        var appDir = Path.Combine(FindSrcDirectory(), "ImageManager.App");
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "App.axaml.cs",
            "Services/DetailPaneDataLoader.cs",
            "Services/FolderCoverSession.cs",
            "Services/ImagePreloader.cs",
            "Services/PageManager.cs",
            "Services/ThumbnailScheduler.cs",
            "ViewModels/PreviewViewModel.cs",
            "Views/MainWindow.axaml.cs",
            "Views/Settings/PreviewWindow.axaml.cs"
        };

        var violations = new List<string>();
        foreach (var file in EnumerateSourceCsFiles(appDir))
        {
            var relPath = Path.GetRelativePath(appDir, file).Replace('\\', '/');
            if (allowed.Contains(relPath))
                continue;

            var content = File.ReadAllText(file);
            if (content.Contains("ImageManager.Infrastructure", StringComparison.Ordinal))
                violations.Add(relPath);
        }

        Assert.True(violations.Count == 0,
            "ImageManager.App must depend on ImageManager.Core interfaces instead of ImageManager.Infrastructure directly. New violations: " +
            string.Join(", ", violations));
    }

    [Fact]
    public void AppLayer_DoesNotAddNewServiceLocatorCalls()
    {
        var appDir = Path.Combine(FindSrcDirectory(), "ImageManager.App");
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "App.axaml.cs",
            "Controls/SmartWaterfallPanel.cs",
            "Views/Settings/PreviewWindow.axaml.cs"
        };

        var violations = new List<string>();
        foreach (var file in EnumerateSourceCsFiles(appDir))
        {
            var relPath = Path.GetRelativePath(appDir, file).Replace('\\', '/');
            if (allowed.Contains(relPath))
                continue;

            var content = File.ReadAllText(file);
            if (content.Contains("App.Services.", StringComparison.Ordinal) ||
                content.Contains("App.Services?", StringComparison.Ordinal) ||
                content.Contains("Services.GetService", StringComparison.Ordinal) ||
                content.Contains("Services.GetRequiredService", StringComparison.Ordinal))
            {
                violations.Add(relPath);
            }
        }

        Assert.True(violations.Count == 0,
            "ImageManager.App must not add new App.Services / Service Locator calls. New violations: " +
            string.Join(", ", violations));
    }

    [Fact]
    public void MainWindowViewModel_DoesNotExpandPartialFilesOrConstructorParameters()
    {
        var vmDir = Path.Combine(FindSrcDirectory(), "ImageManager.App", "ViewModels");
        var partialFiles = Directory.GetFiles(vmDir, "MainWindowViewModel*.cs", SearchOption.TopDirectoryOnly);
        Assert.True(partialFiles.Length <= 21,
            $"MainWindowViewModel partial file count must not exceed 21 (found {partialFiles.Length}). Split new logic into standalone child ViewModels or services.");

        var ctors = typeof(ImageManager.App.ViewModels.MainWindowViewModel).GetConstructors();
        Assert.NotEmpty(ctors);
        foreach (var ctor in ctors)
        {
            var paramCount = ctor.GetParameters().Length;
            Assert.True(paramCount <= 37,
                $"MainWindowViewModel constructor parameter count must not exceed 37 (found {paramCount}).");
        }
    }

    [Fact]
    public void SourceFiles_RespectLineCountBudgetsAndLegacyRatchets()
    {
        const int MaxLinesForNormalFiles = 800;
        var legacyMaxLines = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["ImageManager.App/Views/MainWindow.axaml.cs"] = 4542,
            ["ImageManager.Infrastructure/Data/Repositories/ImageMetaRepository.cs"] = 4373,
            ["ImageManager.App/Services/PageManager.cs"] = 1486,
            ["ImageManager.App/ViewModels/CustomLibraryManagerViewModel.cs"] = 1373,
            ["ImageManager.Infrastructure/Services/LibraryBuilderService.cs"] = 1358,
            ["ImageManager.App/ViewModels/MainWindowViewModel.Search.cs"] = 1283,
            ["ImageManager.Infrastructure/Data/Repositories/RecognitionLibraryRepository.cs"] = 1153,
            ["ImageManager.Infrastructure/Data/Repositories/ImageEmbeddingRepository.cs"] = 1131,
            ["ImageManager.Infrastructure/Services/AutoTagPipelineService.cs"] = 1131,
            ["ImageManager.App/ViewModels/MainWindowViewModel.Folders.cs"] = 1089,
            ["ImageManager.App/ViewModels/MainWindowViewModel.cs"] = 1046,
            ["ImageManager.App/ViewModels/MainWindowViewModel.MediaOps.cs"] = 984,
            ["ImageManager.App/ViewModels/MainWindowViewModel.Navigation.cs"] = 982,
            ["ImageManager.App/Controls/VirtualizingWaterfallPanel.cs"] = 936,
            ["ImageManager.App/ViewModels/MainWindowViewModel.Maintenance.cs"] = 927,
            ["ImageManager.App/ViewModels/MainWindowViewModel.Display.cs"] = 865,
            ["ImageManager.App/Controls/RegionSearchPane.axaml.cs"] = 832
        };

        var srcDir = FindSrcDirectory();
        var violations = new List<string>();
        foreach (var file in EnumerateSourceCsFiles(srcDir))
        {
            var relPath = Path.GetRelativePath(srcDir, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file).Length;
            var cap = legacyMaxLines.TryGetValue(relPath, out var legacyCap)
                ? legacyCap
                : MaxLinesForNormalFiles;

            if (lines > cap)
                violations.Add($"{relPath} ({lines} > {cap})");
        }

        Assert.True(violations.Count == 0,
            "Source files exceeded line-count budget/ratchet: " + string.Join("; ", violations));
    }

    [Fact]
    public void CatalogDomainRules_LiveInCoreAssembly()
    {
        var coreAssembly = typeof(ImageMeta).Assembly;
        Assert.Same(coreAssembly, typeof(BrowseLocation).Assembly);
        Assert.Same(coreAssembly, typeof(MediaScopeSnapshot).Assembly);
        Assert.Same(coreAssembly, typeof(ImageSortOrder).Assembly);
        Assert.Same(coreAssembly, typeof(FileSortSnapshot).Assembly);
        Assert.Same(coreAssembly, typeof(FileSortSnapshotBuilder).Assembly);
        Assert.Same(coreAssembly, typeof(DisplayFileFilter).Assembly);
        Assert.Same(coreAssembly, typeof(FolderOperationScope).Assembly);
        Assert.Same(coreAssembly, typeof(FolderContentOperations).Assembly);
    }

    private static string FindSrcDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            var srcDir = Path.Combine(current.FullName, "src");
            if (Directory.Exists(Path.Combine(srcDir, "ImageManager.App")))
                return srcDir;
            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/ImageManager.App from " + AppContext.BaseDirectory);
    }

    private static IEnumerable<string> EnumerateSourceCsFiles(string rootDir)
    {
        foreach (var file in Directory.EnumerateFiles(rootDir, "*.cs", SearchOption.AllDirectories))
        {
            var segments = Path.GetRelativePath(rootDir, file)
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(s =>
                string.Equals(s, "bin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "obj", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            yield return file;
        }
    }
}
