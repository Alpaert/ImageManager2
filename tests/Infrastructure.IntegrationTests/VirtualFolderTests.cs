using System.Diagnostics;
using Dapper;
using ImageManager.Core.Models;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class VirtualFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "IM2-Virtual-" + Guid.NewGuid().ToString("N"));
    private readonly DbContextFactory _factory;
    private readonly VirtualFolderRepository _folders;
    private readonly ImageMetaRepository _media;

    public VirtualFolderTests()
    {
        Directory.CreateDirectory(_root);
        _factory = new DbContextFactory(Path.Combine(_root, "test.db"));
        using var connection = _factory.CreateConnection();
        DatabaseInitializer.Initialize(connection);
        _folders = new(_factory);
        _media = new(_factory);
    }

    private string File(string name)
    {
        var path = Path.Combine(_root, name);
        System.IO.File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    [Fact]
    public async Task HierarchyNamesPrefixAndSettingsPersist()
    {
        var root = await _folders.CreateAsync(null, " Travel ");
        var child = await _folders.CreateAsync(root.Id, "海边");
        var nested = await _folders.CreateAsync(child.Id, "100%_海");
        var second = await _folders.CreateAsync(null, "Other");
        await _folders.CreateAsync(second.Id, "海边");
        Assert.True((await _folders.GetChildrenAsync(null)).Single(f => f.Id == root.Id).HasChildren);
        Assert.Equal(VirtualFolderError.DuplicateName, (await Assert.ThrowsAsync<VirtualFolderOperationException>(() => _folders.CreateAsync(null, "travel"))).Code);
        Assert.Equal(VirtualFolderError.InvalidName, (await Assert.ThrowsAsync<VirtualFolderOperationException>(() => _folders.CreateAsync(null, " / "))).Code);
        var matches = await _folders.FindByPrefixAsync("海");
        Assert.Equal(2, matches.Count);
        Assert.Equal("Travel / 海边", matches[0].FullPath);
        Assert.Equal(nested.Id, Assert.Single(await _folders.FindByPrefixAsync("100%_")).Id);
        Assert.Empty(await _folders.FindByPrefixAsync("100_"));
        Assert.Equal(new[] { root.Id, child.Id, nested.Id }, (await _folders.GetAncestorsAsync(nested.Id)).Select(f => f.Id));
        await _folders.SetLastPageIndexAsync(child.Id, 3);
        await _folders.RenameAsync(child.Id, "Sea");
        var reopened = new VirtualFolderRepository(_factory);
        Assert.Equal(3, (await reopened.GetByIdAsync(child.Id))!.LastPageIndex);
        Assert.Equal("Sea", (await reopened.GetByIdAsync(child.Id))!.Name);
        var settings = new SettingsRepository(_factory);
        await settings.SaveAsync(new AppSettings { LastLocationKind = "Virtual", LastVirtualFolderId = nested.Id });
        Assert.Equal(nested.Id, (await settings.LoadAsync()).LastVirtualFolderId);
    }

    [Fact]
    public async Task SearchByKeywordMatchesDeepSubstringsPathsAndLiteralWildcards()
    {
        var root = await _folders.CreateAsync(null, "人物");
        var game = await _folders.CreateAsync(root.Id, "游戏");
        var endfield = await _folders.CreateAsync(game.Id, "终末地");
        var perlica = await _folders.CreateAsync(endfield.Id, "佩丽卡");
        var si = await _folders.CreateAsync(endfield.Id, "祀");
        var literal = await _folders.CreateAsync(game.Id, "100%_限定");

        // Substring match inside deeply nested leaf (not prefix)
        var subHits = await _folders.SearchByKeywordAsync("丽卡");
        Assert.Single(subHits);
        Assert.Equal(perlica.Id, subHits[0].Id);
        Assert.Equal("人物 / 游戏 / 终末地 / 佩丽卡", subHits[0].FullPath);

        // Parent name match ranks exact parent first, followed by descendant collections
        var pathHits = await _folders.SearchByKeywordAsync("终末地");
        Assert.Equal(3, pathHits.Count);
        Assert.Equal(endfield.Id, pathHits[0].Id);
        Assert.Contains(pathHits, m => m.Id == perlica.Id);
        Assert.Contains(pathHits, m => m.Id == si.Id);

        // Multi-token path disambiguation
        var multiHits = await _folders.SearchByKeywordAsync("终末地 佩丽卡");
        Assert.Single(multiHits);
        Assert.Equal(perlica.Id, multiHits[0].Id);

        // Literal wildcard chars do not behave like SQL LIKE
        Assert.Equal(literal.Id, Assert.Single(await _folders.SearchByKeywordAsync("100%_")).Id);
        Assert.Empty(await _folders.SearchByKeywordAsync("100_"));

        // Max results limit is respected
        var limited = await _folders.SearchByKeywordAsync("游戏", maxResults: 2);
        Assert.Equal(2, limited.Count);
    }

    [Fact]
    public async Task MembershipIsAtomicIdempotentAndPreservesPersonalMetadata()
    {
        var root = await _folders.CreateAsync(null, "root");
        var child = await _folders.CreateAsync(root.Id, "child");
        var other = await _folders.CreateAsync(root.Id, "other");
        var a = File("a.png");
        var b = File("b.mp4");
        await _media.SetPersonalRatingAsync(a, 5);
        var meta = (await _media.GetByPathAsync(a))!;
        await _media.SetTagsAsync(meta.Id, ["keep"]);
        var result = await _folders.AddMembersAsync(child.Id, [new(meta.Id, "ignored"), new(null, a.ToUpperInvariant()), new(null, b)]);
        Assert.Equal(2, result.RequestedCount);
        Assert.Equal(2, result.AddedCount);
        var repeat = await _folders.AddMembersAsync(child.Id, [new(null, a), new(null, b)]);
        Assert.Equal(0, repeat.AddedCount);
        Assert.Equal(2, repeat.ExistingCount);
        await _folders.AddMembersAsync(other.Id, [new(meta.Id, a)]);
        await _folders.AddMembersAsync(root.Id, [new(meta.Id, a)]);
        var aggregated = await _folders.GetMembersAsync(root.Id, true);
        Assert.Equal(2, aggregated.Count);
        Assert.Equal(new[] { root.Id, child.Id, other.Id }, aggregated.Single(m => m.Media.Id == meta.Id).MembershipFolderIds);
        Assert.Equal(-1, aggregated.Single(m => m.Media.Id == meta.Id).GroupSortOrder);
        Assert.Single(await _folders.GetMembersAsync(root.Id, false));
        Assert.Equal(5, (await _media.GetByIdAsync(meta.Id))!.PersonalRating);
        Assert.Contains((await _media.GetByIdAsync(meta.Id))!.Tags, t => t.Name == "keep");

        var fresh = File("fresh.mp3");
        await Assert.ThrowsAsync<VirtualFolderOperationException>(() => _folders.AddMembersAsync(child.Id,
            [new(null, fresh), new(null, Path.Combine(_root, "missing.png"))]));
        Assert.Null(await _media.GetByPathAsync(fresh));
        Assert.Equal(2, (await _folders.GetMembersAsync(child.Id, false)).Count);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _folders.AddMembersAsync(child.Id, [new(null, fresh)], canceled.Token));
        Assert.Null(await _media.GetByPathAsync(fresh));
    }

    [Fact]
    public async Task RemovalIsScopedAndReferencedMediaSurvivesCleanup()
    {
        var root = await _folders.CreateAsync(null, "root");
        var child = await _folders.CreateAsync(root.Id, "child");
        var outside = await _folders.CreateAsync(null, "outside");
        var path = File("a.png");
        var id = (await _folders.AddMembersAsync(child.Id, [new(null, path)])).MediaIds.Single();
        await _folders.AddMembersAsync(outside.Id, [new(id, path)]);
        await Assert.ThrowsAsync<VirtualFolderOperationException>(() => _folders.RemoveMembersAsync(root.Id, true,
            [new(child.Id, id), new(outside.Id, id)]));
        Assert.Single(await _folders.GetMembersAsync(root.Id, true));
        Assert.Equal(0, await _media.DeleteAsync(id));
        Assert.Equal(0, await _media.DeleteByPathAsync(path));
        Assert.Equal(0, await _media.DeleteByFolderAsync(_root));
        System.IO.File.Delete(path);
        Assert.Single(await _folders.GetMembersAsync(root.Id, true));
        Assert.Equal(1, await _folders.RemoveMembersAsync(root.Id, true, [new(child.Id, id)]));
        Assert.Empty(await _folders.GetMembersAsync(root.Id, true));
        Assert.Single(await _folders.GetMembersAsync(outside.Id, false));
    }

    [Fact]
    public async Task DeleteRequiresCurrentScopeAndNeverDeletesSourceOrOtherMemberships()
    {
        var root = await _folders.CreateAsync(null, "root");
        var child = await _folders.CreateAsync(root.Id, "child");
        var outside = await _folders.CreateAsync(null, "outside");
        var path = File("a.png");
        var id = (await _folders.AddMembersAsync(child.Id, [new(null, path)])).MediaIds.Single();
        await _folders.AddMembersAsync(outside.Id, [new(id, path)]);
        var original = await _folders.PreviewDeleteAsync(root.Id);
        Assert.Equal(1, original.DescendantCount);
        await _folders.CreateAsync(child.Id, "new");
        Assert.Equal(VirtualFolderError.ScopeChanged, (await Assert.ThrowsAsync<VirtualFolderOperationException>(
            () => _folders.DeleteSubtreeAsync(root.Id, original.SnapshotToken))).Code);
        var updated = await _folders.PreviewDeleteAsync(root.Id);
        await _folders.DeleteSubtreeAsync(root.Id, updated.SnapshotToken);
        Assert.Null(await _folders.GetByIdAsync(child.Id));
        Assert.Single(await _folders.GetMembersAsync(outside.Id, false));
        Assert.True(System.IO.File.Exists(path));
        Assert.NotNull(await _media.GetByIdAsync(id));
    }

    [Fact]
    public async Task RelinkPreservesIdentityRejectsConflictAndInvalidatesContent()
    {
        var folder = await _folders.CreateAsync(null, "root");
        var oldPath = File("old.png");
        var id = (await _folders.AddMembersAsync(folder.Id, [new(null, oldPath)])).MediaIds.Single();
        await _media.SetPersonalRatingAsync(oldPath, 4);
        await _media.SetTagsAsync(id, ["preserved"]);
        using (var c = _factory.CreateConnection())
            await c.ExecuteAsync("UPDATE ImageMeta SET FileHash='oldhash',PerceptualHash='oldphash',Width=100,Height=100,HashStatus=1 WHERE Id=@id", new { id });
        var newPath = Path.Combine(_root, "new.png");
        System.IO.File.Move(oldPath, newPath);
        var service = new MediaRelinkService(_factory);
        var result = await service.RelinkAsync(new(id, oldPath, newPath));
        Assert.Equal(id, result.ImageMetaId);
        var meta = (await _media.GetByIdAsync(id))!;
        Assert.Equal(newPath, meta.FilePath);
        Assert.Equal(4, meta.PersonalRating);
        Assert.Contains(meta.Tags, t => t.Name == "preserved");
        Assert.Null(meta.FileHash);
        Assert.Null(meta.PerceptualHash);
        Assert.Equal(0, meta.Width);
        Assert.Equal(newPath, (await _folders.GetMembersAsync(folder.Id, false)).Single().Media.FilePath);
        await Assert.ThrowsAsync<VirtualFolderOperationException>(() => service.RelinkAsync(new(id, oldPath, newPath)));
        var conflict = File("conflict.png");
        await _media.SetPersonalRatingAsync(conflict, 1);
        System.IO.File.Delete(newPath);
        Assert.Equal(VirtualFolderError.IdentityConflict, (await Assert.ThrowsAsync<VirtualFolderOperationException>(
            () => service.RelinkAsync(new(id, newPath, conflict)))).Code);
        Assert.Equal(newPath, (await _media.GetByIdAsync(id))!.FilePath);
        Assert.Equal(1, (await _media.GetByPathAsync(conflict))!.PersonalRating);
    }

    [Fact]
    public async Task ConcurrentAddsHaveOneMembershipAndUpgradeFromVersionTwoKeepsRatings()
    {
        var folder = await _folders.CreateAsync(null, "root");
        var path = File("a.png");
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _folders.AddMembersAsync(folder.Id, [new(null, path)])));
        Assert.Equal(1, results.Sum(r => r.AddedCount));
        await _media.SetPersonalRatingAsync(path, 5);
        using var c = _factory.CreateConnection();
        await c.ExecuteAsync("DROP TABLE VirtualFolderMember; DROP TABLE VirtualFolder; PRAGMA user_version=2;");
        DatabaseInitializer.Initialize(c);
        DatabaseInitializer.Initialize(c);
        Assert.Equal(8, await c.ExecuteScalarAsync<int>("PRAGMA user_version"));
        Assert.Equal(5, (await _media.GetByPathAsync(path))!.PersonalRating);
        Assert.Empty(await _folders.GetChildrenAsync(null));
    }

    [Fact]
    public async Task DescendantRegistrationAndRelinkFollowImportedRootRelocation()
    {
        var physical = Path.Combine(_root, "managed");
        var nested = Path.Combine(physical, "child");
        Directory.CreateDirectory(nested);
        var physicalFolders = new FolderRepository(_factory);
        await physicalFolders.AddAsync(physical);
        var imported = (await physicalFolders.GetByPathAsync(physical))!;
        var category = await _folders.CreateAsync(null, "category");
        var path = Path.Combine(nested, "a.png");
        System.IO.File.WriteAllBytes(path, [1, 2, 3]);
        var id = (await _folders.AddMembersAsync(category.Id, [new(null, path)])).MediaIds.Single();
        Assert.Equal(imported.Id, (await _media.GetByIdAsync(id))!.FolderId);
        var old = File("old-outside.png");
        var second = (await _folders.AddMembersAsync(category.Id, [new(null, old)])).MediaIds.Single();
        var newPath = Path.Combine(nested, "b.png");
        System.IO.File.Move(old, newPath);
        await new MediaRelinkService(_factory).RelinkAsync(new(second, old, newPath));
        Assert.Equal(imported.Id, (await _media.GetByIdAsync(second))!.FolderId);
        var relocated = Path.Combine(_root, "renamed-managed");
        Directory.Move(physical, relocated);
        await physicalFolders.RelocateFolderAsync(imported.Id, relocated);
        var members = await _folders.GetMembersAsync(category.Id, false);
        Assert.Equal(2, members.Count);
        Assert.All(members, member => Assert.True(System.IO.File.Exists(member.Media.FilePath)));
        Assert.Equal(new[] { id, second }, members.Select(member => member.Media.Id));
    }

    [Fact]
    public async Task DeepTreePrefixSharesAncestryUntilAMatchIsVisited()
    {
        using (var c = _factory.CreateConnection())
            await c.ExecuteAsync("""
                INSERT INTO VirtualFolder(Id,Name) VALUES(1,'node1');
                WITH RECURSIVE n(x) AS (VALUES(2) UNION ALL SELECT x+1 FROM n WHERE x<10000)
                INSERT INTO VirtualFolder(Id,ParentId,Name) SELECT x,x-1,'node'||x FROM n;
                """);
        var matches = await _folders.FindByPrefixAsync("node");
        Assert.Equal(10000, matches.Count);
        Assert.Equal(10000, matches[^1].Ancestors.Count);
        Assert.Equal(1, matches[^1].Ancestors[0].Id);
        Assert.Equal(10000, matches[^1].Ancestors[^1].Id);
    }

    [Fact]
    public async Task LargeTreeAndMembershipQueriesAreDeduplicatedAndCancellable()
    {
        using (var c = _factory.CreateConnection())
        using (var tx = c.BeginTransaction())
        {
            await c.ExecuteAsync("""
                INSERT INTO VirtualFolder(Id,Name) VALUES(1,'root');
                WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<10000)
                INSERT INTO VirtualFolder(Id,ParentId,Name,SortOrder) SELECT x+1,1,'node'||x,x FROM n;
                WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<10000)
                INSERT INTO ImageMeta(FilePath) SELECT 'stress/'||x||'.png' FROM n;
                INSERT INTO VirtualFolderMember(VirtualFolderId,ImageMetaId)
                SELECT f.Id,m.Id FROM VirtualFolder f CROSS JOIN ImageMeta m WHERE f.Id BETWEEN 2 AND 11;
                """, transaction: tx);
            tx.Commit();
        }
        var watch = Stopwatch.StartNew();
        Assert.Equal(10000, (await _folders.FindByPrefixAsync("node")).Count);
        var entries = await _folders.GetMembersAsync(1, true);
        Assert.Equal(10000, entries.Count);
        Assert.All(entries, entry => Assert.Equal(10, entry.MembershipFolderIds.Count));
        Console.WriteLine($"Virtual folder scale: 10,001 nodes / 100,000 memberships, query {watch.ElapsedMilliseconds} ms");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _folders.GetMembersAsync(1, true, canceled.Token));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
