using ImageManager.Core.Search;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class CompressedIdBitmapTests
{
    [Fact]
    public void CompressedIdBitmap_AllContainerCombinations_MatchHashSetExactly()
    {
        // Chunk 0: dense (>4096) vs sparse (<=4096)
        // Chunk 1 (offset 65536): sparse vs dense
        // Chunk 2 (offset 131072): dense vs dense
        // Chunk 5 (offset 327680): sparse vs sparse
        var leftSet = new HashSet<long>();
        var rightSet = new HashSet<long>();

        for (long i = 0; i < 10_000; i += 2) leftSet.Add(i); // 5000 (bitset)
        for (long i = 0; i < 5_000; i += 3) rightSet.Add(i); // 1667 (array)

        for (long i = 0; i < 2_000; i++) leftSet.Add(65_536 + i * 5); // 2000 (array)
        for (long i = 0; i < 12_000; i += 2) rightSet.Add(65_536 + i); // 6000 (bitset)

        for (long i = 0; i < 15_000; i += 2) leftSet.Add(131_072 + i); // 7500 (bitset)
        for (long i = 0; i < 15_000; i += 3) rightSet.Add(131_072 + i); // 5000 (bitset)

        for (long i = 0; i < 300; i++) leftSet.Add(327_680 + i * 7); // 300 (array)
        for (long i = 0; i < 300; i++) rightSet.Add(327_680 + i * 14); // 300 (array)

        // Chunk only on left / only on right
        leftSet.Add(1_000_000);
        rightSet.Add(2_000_000);

        var left = CompressedIdBitmap.FromUnsortedIds(leftSet);
        var right = CompressedIdBitmap.FromUnsortedIds(rightSet);

        Assert.Equal(leftSet.Count, left.Count);
        Assert.Equal(rightSet.Count, right.Count);

        var expectedAnd = leftSet.Intersect(rightSet).OrderBy(x => x).ToList();
        var actualAnd = left.And(right);
        Assert.Equal(expectedAnd.Count, actualAnd.Count);
        Assert.Equal(expectedAnd, actualAnd.ToList());
        Assert.Equal(expectedAnd, actualAnd.EnumerateIds().ToList());

        var expectedOr = leftSet.Union(rightSet).OrderBy(x => x).ToList();
        var actualOr = left.Or(right);
        Assert.Equal(expectedOr.Count, actualOr.Count);
        Assert.Equal(expectedOr, actualOr.ToList());

        var expectedDiff = leftSet.Except(rightSet).OrderBy(x => x).ToList();
        var actualDiff = left.AndNot(right);
        Assert.Equal(expectedDiff.Count, actualDiff.Count);
        Assert.Equal(expectedDiff, actualDiff.ToList());

        foreach (var sample in expectedAnd.Take(50))
            Assert.True(actualAnd.Contains(sample));
        Assert.False(actualAnd.Contains(1_000_000));
        Assert.False(actualAnd.Contains(-1));
    }

    [Fact]
    public void CompressedIdBitmap_MillionDenseIds_UsesAround130Kb()
    {
        var ids = Enumerable.Range(1, 1_000_000).Select(i => (long)i);
        var bitmap = CompressedIdBitmap.FromSortedIds(ids);

        Assert.Equal(1_000_000, bitmap.Count);
        Assert.True(bitmap.Contains(1));
        Assert.True(bitmap.Contains(500_000));
        Assert.True(bitmap.Contains(1_000_000));
        Assert.False(bitmap.Contains(1_000_001));
        // 16 chunks × ~8.2 KB ≈ 132 KB，远低于 200 KB
        Assert.InRange(bitmap.EstimatedMemoryBytes, 120_000, 180_000);
    }

    [Fact]
    public void CompressedIdBitmap_OrManyAndDuplicateHandling_WorkCorrectly()
    {
        var withDups = CompressedIdBitmap.FromSortedIds([1, 1, 5, 5, 5, 70_000, 70_000]);
        Assert.Equal([1L, 5L, 70_000L], withDups.ToList());

        Assert.Throws<ArgumentException>(() => CompressedIdBitmap.FromSortedIds([10, 5]));

        var bitmaps = Enumerable.Range(0, 20)
            .Select(g => CompressedIdBitmap.FromSortedIds(Enumerable.Range(0, 500).Select(i => (long)(g * 400 + i))))
            .ToList();
        var union = CompressedIdBitmap.OrMany(bitmaps);
        var expectedCount = Enumerable.Range(0, 20)
            .SelectMany(g => Enumerable.Range(0, 500).Select(i => (long)(g * 400 + i)))
            .Distinct()
            .Count();
        Assert.Equal(expectedCount, union.Count);
    }
}
