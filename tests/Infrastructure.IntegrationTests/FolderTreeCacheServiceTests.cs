using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class FolderTreeCacheServiceTests : IDisposable
{
    private readonly string _testRoot;
    private readonly string _cacheDir;

    public FolderTreeCacheServiceTests()
    {
        _testRoot = Path.Combine(
            Path.GetTempPath(),
            "ImageManager2-FolderTreeCacheTests-" + Guid.NewGuid().ToString("N"));
        _cacheDir = Path.Combine(_testRoot, "cache");
        Directory.CreateDirectory(_testRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testRoot))
                Directory.Delete(_testRoot, recursive: true);
        }
        catch
        {
            // Ignore temp directory cleanup errors.
        }
    }

    [Fact]
    public async Task SaveAndTryGet_PersistsAcrossInstances()
    {
        var photosDir = Path.Combine(_testRoot, "Photos");
        var emptyDir = Path.Combine(_testRoot, "Empty");
        var expectedChildren = new CachedFolderChild[]
        {
            new("2025", HasChildren: true),
            new("2026", HasChildren: false)
        };

        using (var writer = new FolderTreeCacheService(_cacheDir))
        {
            await writer.SaveChildrenAsync(photosDir, expectedChildren);
            await writer.SaveChildrenAsync(emptyDir, Array.Empty<CachedFolderChild>());

            var immediateHit = await writer.TryGetChildrenAsync(photosDir);
            Assert.NotNull(immediateHit);
            Assert.Equal(expectedChildren, immediateHit);

            var immediateEmptyHit = await writer.TryGetChildrenAsync(emptyDir);
            Assert.NotNull(immediateEmptyHit);
            Assert.Empty(immediateEmptyHit);

            await writer.FlushAsync();
        }

        var cacheFile = Path.Combine(_cacheDir, "folder-tree-cache.json");
        Assert.True(File.Exists(cacheFile));
        Assert.Empty(Directory.GetFiles(_cacheDir, "*.tmp"));

        using var reader = new FolderTreeCacheService(_cacheDir);
        var reloaded = await reader.TryGetChildrenAsync(photosDir);
        Assert.NotNull(reloaded);
        Assert.Equal(expectedChildren, reloaded);

        var reloadedEmpty = await reader.TryGetChildrenAsync(emptyDir);
        Assert.NotNull(reloadedEmpty);
        Assert.Empty(reloadedEmpty);
    }

    [Fact]
    public async Task TryGetChildrenAsync_WhenCacheMiss_ReturnsNull()
    {
        using var cache = new FolderTreeCacheService(_cacheDir);

        Assert.Null(await cache.TryGetChildrenAsync(Path.Combine(_testRoot, "MissingBeforeWrite")));

        await cache.SaveChildrenAsync(
            Path.Combine(_testRoot, "Existing"),
            [new CachedFolderChild("Child", HasChildren: false)]);

        Assert.Null(await cache.TryGetChildrenAsync(Path.Combine(_testRoot, "OtherMissing")));
    }

    [Fact]
    public async Task TryGetChildrenAsync_ReturnsImmutableCopy_AndSaveCopiesCallerInput()
    {
        var folder = Path.Combine(_testRoot, "ImmutableTarget");
        var mutableInput = new List<CachedFolderChild>
        {
            new("Initial", HasChildren: true)
        };

        using var cache = new FolderTreeCacheService(_cacheDir);
        await cache.SaveChildrenAsync(folder, mutableInput);

        // Mutating caller list after save must not affect cached state.
        mutableInput.Add(new CachedFolderChild("InjectedLater", HasChildren: false));

        var snapshot1 = await cache.TryGetChildrenAsync(folder);
        var snapshot2 = await cache.TryGetChildrenAsync(folder);

        Assert.NotNull(snapshot1);
        Assert.NotNull(snapshot2);
        Assert.Single(snapshot1);
        Assert.Equal(new CachedFolderChild("Initial", HasChildren: true), snapshot1[0]);
        Assert.NotSame(snapshot1, snapshot2);
        Assert.IsNotType<List<CachedFolderChild>>(snapshot1);
        Assert.IsNotType<CachedFolderChild[]>(snapshot1);

        var asIList = Assert.IsAssignableFrom<IList<CachedFolderChild>>(snapshot1);
        Assert.True(asIList.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => asIList.Add(new CachedFolderChild("Mutated", false)));
        Assert.Throws<NotSupportedException>(() => asIList[0] = new CachedFolderChild("Replaced", false));
    }

    [Fact]
    public async Task PathNormalization_CaseTrailingSeparatorsAndDotSegments_ResolveToSameEntry()
    {
        var basePath = Path.Combine(_testRoot, "Library", "Anime");
        var siblingDummy = Path.Combine(_testRoot, "Library", "Other");
        var expected = new[] { new CachedFolderChild("Season1", HasChildren: true) };

        using var cache = new FolderTreeCacheService(_cacheDir);
        await cache.SaveChildrenAsync(basePath, expected);

        var variants = new[]
        {
            basePath,
            basePath + Path.DirectorySeparatorChar,
            basePath + Path.AltDirectorySeparatorChar,
            basePath.ToUpperInvariant(),
            basePath.ToLowerInvariant().Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "/",
            Path.Combine(siblingDummy, "..", "Anime")
        };

        foreach (var variant in variants)
        {
            var hit = await cache.TryGetChildrenAsync(variant);
            Assert.NotNull(hit);
            Assert.Equal(expected, hit);
        }

        // Invalid / over-long paths must fall back safely instead of throwing ArgumentException/PathTooLongException.
        var nullCharPath = Path.Combine(_testRoot, "bad\0path");
        var overLongPath = Path.Combine(_testRoot, new string('a', 40000));
        await cache.SaveChildrenAsync(nullCharPath, expected);
        Assert.Equal(expected, await cache.TryGetChildrenAsync(nullCharPath + "/"));
        Assert.Null(await cache.TryGetChildrenAsync(overLongPath));
        Assert.Null(await cache.TryGetChildrenAsync("   "));
    }

    [Fact]
    public async Task InvalidateAsync_Exact_RemovesOnlyTargetPath()
    {
        var dirA = Path.Combine(_testRoot, "A");
        var dirASub = Path.Combine(dirA, "Sub");
        var dirADeep = Path.Combine(dirASub, "Deep");
        var dirAB = Path.Combine(_testRoot, "AB");

        using (var cache = new FolderTreeCacheService(_cacheDir))
        {
            await cache.SaveChildrenAsync(dirA, [new CachedFolderChild("Sub", true)]);
            await cache.SaveChildrenAsync(dirASub, [new CachedFolderChild("Deep", false)]);
            await cache.SaveChildrenAsync(dirADeep, Array.Empty<CachedFolderChild>());
            await cache.SaveChildrenAsync(dirAB, [new CachedFolderChild("Other", false)]);

            await cache.InvalidateAsync(dirA + Path.DirectorySeparatorChar, includeDescendants: false);

            Assert.Null(await cache.TryGetChildrenAsync(dirA));
            Assert.NotNull(await cache.TryGetChildrenAsync(dirASub));
            Assert.NotNull(await cache.TryGetChildrenAsync(dirADeep));
            Assert.NotNull(await cache.TryGetChildrenAsync(dirAB));

            await cache.FlushAsync();
        }

        using var reloaded = new FolderTreeCacheService(_cacheDir);
        Assert.Null(await reloaded.TryGetChildrenAsync(dirA));
        Assert.NotNull(await reloaded.TryGetChildrenAsync(dirASub));
        Assert.NotNull(await reloaded.TryGetChildrenAsync(dirADeep));
        Assert.NotNull(await reloaded.TryGetChildrenAsync(dirAB));
    }

    [Fact]
    public async Task InvalidateAsync_IncludeDescendants_RemovesSubtreeAndPreservesPrefixSibling()
    {
        var dirA = Path.Combine(_testRoot, "A");
        var dirASub = Path.Combine(dirA, "Sub");
        var dirADeep = Path.Combine(dirASub, "Deep");
        var dirAB = Path.Combine(_testRoot, "AB");

        using (var cache = new FolderTreeCacheService(_cacheDir))
        {
            await cache.SaveChildrenAsync(dirA, [new CachedFolderChild("Sub", true)]);
            await cache.SaveChildrenAsync(dirASub, [new CachedFolderChild("Deep", false)]);
            await cache.SaveChildrenAsync(dirADeep, Array.Empty<CachedFolderChild>());
            await cache.SaveChildrenAsync(dirAB, [new CachedFolderChild("Sibling", false)]);

            var mixedCaseWithAltSlash = dirA.ToLowerInvariant()
                .Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "/";
            await cache.InvalidateAsync(mixedCaseWithAltSlash, includeDescendants: true);

            Assert.Null(await cache.TryGetChildrenAsync(dirA));
            Assert.Null(await cache.TryGetChildrenAsync(dirASub));
            Assert.Null(await cache.TryGetChildrenAsync(dirADeep));

            var siblingHit = await cache.TryGetChildrenAsync(dirAB);
            Assert.NotNull(siblingHit);
            Assert.Equal([new CachedFolderChild("Sibling", false)], siblingHit);

            await cache.FlushAsync();
        }

        using var reloaded = new FolderTreeCacheService(_cacheDir);
        Assert.Null(await reloaded.TryGetChildrenAsync(dirA));
        Assert.Null(await reloaded.TryGetChildrenAsync(dirASub));
        Assert.Null(await reloaded.TryGetChildrenAsync(dirADeep));
        Assert.NotNull(await reloaded.TryGetChildrenAsync(dirAB));
    }

    [Fact]
    public async Task LazyLoad_SaveBeforeRead_PreservesExistingDiskEntries()
    {
        var folder1 = Path.Combine(_testRoot, "Folder1");
        var folder2 = Path.Combine(_testRoot, "Folder2");

        using (var first = new FolderTreeCacheService(_cacheDir))
        {
            await first.SaveChildrenAsync(folder1, [new CachedFolderChild("One", false)]);
            await first.FlushAsync();
        }

        using (var second = new FolderTreeCacheService(_cacheDir))
        {
            // Save Folder2 without calling TryGetChildrenAsync first.
            await second.SaveChildrenAsync(folder2, [new CachedFolderChild("Two", true)]);
            await second.FlushAsync();
        }

        using var third = new FolderTreeCacheService(_cacheDir);
        Assert.Equal([new CachedFolderChild("One", false)], await third.TryGetChildrenAsync(folder1));
        Assert.Equal([new CachedFolderChild("Two", true)], await third.TryGetChildrenAsync(folder2));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("{corrupt-json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"version\":999,\"entries\":{}}")]
    [InlineData("{\"version\":1,\"entries\":null}")]
    public async Task LazyLoad_CorruptOrEmptyJson_FallsBackSafelyAndRecoversOnSave(string rawPayload)
    {
        Directory.CreateDirectory(_cacheDir);
        var cacheFile = Path.Combine(_cacheDir, "folder-tree-cache.json");
        await File.WriteAllTextAsync(cacheFile, rawPayload);

        var targetDir = Path.Combine(_testRoot, "Recovered");
        var recoveredChildren = new[] { new CachedFolderChild("ValidChild", HasChildren: true) };

        using (var cache = new FolderTreeCacheService(_cacheDir))
        {
            var initial = await cache.TryGetChildrenAsync(targetDir);
            Assert.Null(initial);

            await cache.SaveChildrenAsync(targetDir, recoveredChildren);
            await cache.FlushAsync();
        }

        using var verified = new FolderTreeCacheService(_cacheDir);
        var reloaded = await verified.TryGetChildrenAsync(targetDir);
        Assert.NotNull(reloaded);
        Assert.Equal(recoveredChildren, reloaded);
    }

    [Fact]
    public async Task DebouncedSave_CoalescesRapidWrites_AndPersistsAfterDelay()
    {
        var folders = Enumerable.Range(0, 5)
            .Select(i => Path.Combine(_testRoot, $"Debounced_{i}"))
            .ToArray();

        using var writer = new FolderTreeCacheService(_cacheDir, saveDebounce: TimeSpan.FromMilliseconds(90));
        for (var i = 0; i < folders.Length; i++)
        {
            await writer.SaveChildrenAsync(folders[i], [new CachedFolderChild($"Child_{i}", i % 2 == 0)]);
        }

        var cacheFile = Path.Combine(_cacheDir, "folder-tree-cache.json");
        var persistedAll = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);

        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(cacheFile))
            {
                using var probe = new FolderTreeCacheService(_cacheDir);
                var last = await probe.TryGetChildrenAsync(folders[^1]);
                if (last is not null)
                {
                    persistedAll = true;
                    break;
                }
            }

            await Task.Delay(30);
        }

        Assert.True(persistedAll, "Debounced background write did not persist rapid saves within timeout.");
        Assert.Empty(Directory.GetFiles(_cacheDir, "*.tmp"));

        using var verifier = new FolderTreeCacheService(_cacheDir);
        for (var i = 0; i < folders.Length; i++)
        {
            var hit = await verifier.TryGetChildrenAsync(folders[i]);
            Assert.NotNull(hit);
            Assert.Equal([new CachedFolderChild($"Child_{i}", i % 2 == 0)], hit);
        }
    }

    [Fact]
    public async Task ConcurrentSavesInvalidationsAndFlushes_RemainStableAndConsistent()
    {
        var sharedDirs = Enumerable.Range(0, 8)
            .Select(i => Path.Combine(_testRoot, $"Concurrent_{i}"))
            .ToArray();
        var stableDir = Path.Combine(_testRoot, "StableFinal");
        var invalidatedRoot = Path.Combine(_testRoot, "InvalidatedTree");
        var invalidatedChild = Path.Combine(invalidatedRoot, "Sub");

        using (var cache = new FolderTreeCacheService(_cacheDir, saveDebounce: TimeSpan.FromMilliseconds(15)))
        {
            var workers = Enumerable.Range(0, 12).Select(workerId => Task.Run(async () =>
            {
                for (var step = 0; step < 25; step++)
                {
                    var folder = sharedDirs[(workerId + step) % sharedDirs.Length];
                    await cache.SaveChildrenAsync(
                        folder,
                        [new CachedFolderChild($"Item_{workerId}_{step}", step % 2 == 0)]);

                    if (step % 4 == 0)
                        _ = await cache.TryGetChildrenAsync(folder);

                    if (step % 7 == 0)
                        await cache.InvalidateAsync(folder, includeDescendants: false);

                    if (step % 9 == 0)
                        await cache.FlushAsync();
                }
            })).ToArray();

            await Task.WhenAll(workers);

            await cache.SaveChildrenAsync(stableDir, [new CachedFolderChild("FinalChild", HasChildren: true)]);
            await cache.SaveChildrenAsync(invalidatedRoot, [new CachedFolderChild("Sub", HasChildren: true)]);
            await cache.SaveChildrenAsync(invalidatedChild, [new CachedFolderChild("Leaf", HasChildren: false)]);
            await cache.InvalidateAsync(invalidatedRoot, includeDescendants: true);
            await cache.FlushAsync();
        }

        Assert.Empty(Directory.GetFiles(_cacheDir, "*.tmp"));

        using var verifier = new FolderTreeCacheService(_cacheDir);
        var stableHit = await verifier.TryGetChildrenAsync(stableDir);
        Assert.NotNull(stableHit);
        Assert.Equal([new CachedFolderChild("FinalChild", HasChildren: true)], stableHit);
        Assert.Null(await verifier.TryGetChildrenAsync(invalidatedRoot));
        Assert.Null(await verifier.TryGetChildrenAsync(invalidatedChild));
    }

    [Fact]
    public async Task Dispose_FlushesPendingChangesAndRejectsSubsequentCalls()
    {
        var dir = Path.Combine(_testRoot, "FlushOnDispose");
        var expected = new[] { new CachedFolderChild("Child", HasChildren: false) };

        var cache = new FolderTreeCacheService(_cacheDir, saveDebounce: TimeSpan.FromSeconds(30));
        await cache.SaveChildrenAsync(dir, expected);
        cache.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => cache.TryGetChildrenAsync(dir));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => cache.SaveChildrenAsync(dir, expected));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => cache.InvalidateAsync(dir));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => cache.FlushAsync());

        using var verifier = new FolderTreeCacheService(_cacheDir);
        var hit = await verifier.TryGetChildrenAsync(dir);
        Assert.NotNull(hit);
        Assert.Equal(expected, hit);
    }
}
