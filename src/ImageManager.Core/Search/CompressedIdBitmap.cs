using System.Numerics;

namespace ImageManager.Core.Search;

/// <summary>
/// Roaring 风格的分块压缩不可变 64 位正整型 ID 位图（每 65,536 个 ID 为一个容器）：
/// 稀疏容器（≤ 4096 项）采用有序 ushort[]，稠密容器（> 4096 项）采用 8 KB ulong[1024] 位图，
/// 支持亚毫秒级硬件位运算 AND / OR / ANDNOT 与精确内存预算统计。
/// </summary>
public sealed class CompressedIdBitmap
{
    internal const int ArrayMaxCardinality = 4096;
    private const int BitsetWordCount = 1024; // 1024 * 64 = 65536 bits
    private const long BaseObjectOverheadBytes = 48;

    public static CompressedIdBitmap Empty { get; } = new([], 0, BaseObjectOverheadBytes);

    private readonly Chunk[] _chunks;

    private CompressedIdBitmap(Chunk[] chunks, long count, long estimatedMemoryBytes)
    {
        _chunks = chunks;
        Count = count;
        EstimatedMemoryBytes = estimatedMemoryBytes;
    }

    public long Count { get; }

    public bool IsEmpty => Count == 0;

    public int ChunkCount => _chunks.Length;

    public long EstimatedMemoryBytes { get; }

    /// <summary>
    /// 从严格升序（允许重复）的非负 ID 流单遍 O(N) 构建压缩位图。
    /// 特别适合直接消费 SQLite 覆盖索引 idx_imagetag_tag_image(TagId, ImageMetaId) 的有序结果。
    /// </summary>
    public static CompressedIdBitmap FromSortedIds(IEnumerable<long> sortedIds)
    {
        ArgumentNullException.ThrowIfNull(sortedIds);

        var chunks = new List<Chunk>();
        var currentArray = new List<ushort>(64);
        ulong[]? currentBits = null;
        var currentHigh = -1L;
        var currentCount = 0;
        var lastId = -1L;

        foreach (var id in sortedIds)
        {
            if (id < 0)
                throw new ArgumentOutOfRangeException(nameof(sortedIds), "CompressedIdBitmap only supports non-negative IDs.");

            if (id == lastId)
                continue;
            if (id < lastId)
                throw new ArgumentException("Input IDs must be sorted in ascending order.", nameof(sortedIds));
            lastId = id;

            var high = id >> 16;
            var low = (ushort)(id & 0xFFFF);

            if (high != currentHigh)
            {
                if (currentCount > 0)
                    chunks.Add(FinalizeBuilderChunk(currentHigh, currentArray, currentBits, currentCount));

                currentHigh = high;
                currentArray.Clear();
                currentBits = null;
                currentCount = 0;
            }

            if (currentBits is not null)
            {
                currentBits[low >> 6] |= 1UL << (low & 63);
                currentCount++;
            }
            else if (currentArray.Count < ArrayMaxCardinality)
            {
                currentArray.Add(low);
                currentCount++;
            }
            else
            {
                currentBits = new ulong[BitsetWordCount];
                for (var i = 0; i < currentArray.Count; i++)
                {
                    var existing = currentArray[i];
                    currentBits[existing >> 6] |= 1UL << (existing & 63);
                }
                currentArray.Clear();
                currentBits[low >> 6] |= 1UL << (low & 63);
                currentCount++;
            }
        }

        if (currentCount > 0)
            chunks.Add(FinalizeBuilderChunk(currentHigh, currentArray, currentBits, currentCount));

        return CreateFromChunks(chunks);
    }

    public static CompressedIdBitmap FromUnsortedIds(IEnumerable<long> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var list = ids as List<long> ?? ids.ToList();
        if (list.Count == 0)
            return Empty;

        var copy = new long[list.Count];
        list.CopyTo(copy);
        Array.Sort(copy);
        return FromSortedIds(copy);
    }

    public bool Contains(long id)
    {
        if (id < 0 || _chunks.Length == 0)
            return false;

        var high = id >> 16;
        var index = FindChunkIndex(high);
        if (index < 0)
            return false;

        var low = (ushort)(id & 0xFFFF);
        ref readonly var chunk = ref _chunks[index];
        if (chunk.Array is not null)
            return System.Array.BinarySearch(chunk.Array, low) >= 0;

        return (chunk.Bits![low >> 6] & (1UL << (low & 63))) != 0;
    }

    public CompressedIdBitmap And(CompressedIdBitmap other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (IsEmpty || other.IsEmpty)
            return Empty;
        if (ReferenceEquals(this, other))
            return this;

        var result = new List<Chunk>(Math.Min(_chunks.Length, other._chunks.Length));
        var i = 0;
        var j = 0;
        while (i < _chunks.Length && j < other._chunks.Length)
        {
            var leftHigh = _chunks[i].HighKey;
            var rightHigh = other._chunks[j].HighKey;
            if (leftHigh == rightHigh)
            {
                var intersected = IntersectChunk(_chunks[i], other._chunks[j]);
                if (intersected.Count > 0)
                    result.Add(intersected);
                i++;
                j++;
            }
            else if (leftHigh < rightHigh)
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return CreateFromChunks(result);
    }

    public CompressedIdBitmap Or(CompressedIdBitmap other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (IsEmpty)
            return other;
        if (other.IsEmpty || ReferenceEquals(this, other))
            return this;

        var result = new List<Chunk>(_chunks.Length + other._chunks.Length);
        var i = 0;
        var j = 0;
        while (i < _chunks.Length && j < other._chunks.Length)
        {
            var leftHigh = _chunks[i].HighKey;
            var rightHigh = other._chunks[j].HighKey;
            if (leftHigh == rightHigh)
            {
                result.Add(UnionChunk(_chunks[i], other._chunks[j]));
                i++;
                j++;
            }
            else if (leftHigh < rightHigh)
            {
                result.Add(_chunks[i++]);
            }
            else
            {
                result.Add(other._chunks[j++]);
            }
        }

        while (i < _chunks.Length)
            result.Add(_chunks[i++]);
        while (j < other._chunks.Length)
            result.Add(other._chunks[j++]);

        return CreateFromChunks(result);
    }

    public static CompressedIdBitmap OrMany(IReadOnlyList<CompressedIdBitmap> bitmaps)
    {
        ArgumentNullException.ThrowIfNull(bitmaps);
        if (bitmaps.Count == 0)
            return Empty;
        if (bitmaps.Count == 1)
            return bitmaps[0];

        // 分治归并，避免大量标签 OR 时产生 O(N^2) 中间拷贝。
        var current = new List<CompressedIdBitmap>(bitmaps.Count);
        for (var i = 0; i < bitmaps.Count; i++)
        {
            if (!bitmaps[i].IsEmpty)
                current.Add(bitmaps[i]);
        }

        if (current.Count == 0)
            return Empty;

        while (current.Count > 1)
        {
            var next = new List<CompressedIdBitmap>((current.Count + 1) / 2);
            for (var i = 0; i < current.Count; i += 2)
            {
                next.Add(i + 1 < current.Count ? current[i].Or(current[i + 1]) : current[i]);
            }
            current = next;
        }

        return current[0];
    }

    public CompressedIdBitmap AndNot(CompressedIdBitmap other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (IsEmpty || other.IsEmpty)
            return this;
        if (ReferenceEquals(this, other))
            return Empty;

        var result = new List<Chunk>(_chunks.Length);
        var i = 0;
        var j = 0;
        while (i < _chunks.Length && j < other._chunks.Length)
        {
            var leftHigh = _chunks[i].HighKey;
            var rightHigh = other._chunks[j].HighKey;
            if (leftHigh == rightHigh)
            {
                var diff = DifferenceChunk(_chunks[i], other._chunks[j]);
                if (diff.Count > 0)
                    result.Add(diff);
                i++;
                j++;
            }
            else if (leftHigh < rightHigh)
            {
                result.Add(_chunks[i++]);
            }
            else
            {
                j++;
            }
        }

        while (i < _chunks.Length)
            result.Add(_chunks[i++]);

        return CreateFromChunks(result);
    }

    public List<long> ToList()
    {
        var list = new List<long>((int)Math.Min(Count, int.MaxValue));
        CopyTo(list);
        return list;
    }

    public void CopyTo(List<long> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (Count == 0)
            return;

        destination.EnsureCapacity(destination.Count + (int)Math.Min(Count, int.MaxValue - destination.Count));
        for (var c = 0; c < _chunks.Length; c++)
        {
            ref readonly var chunk = ref _chunks[c];
            var baseId = chunk.HighKey << 16;
            if (chunk.Array is not null)
            {
                var arr = chunk.Array;
                for (var i = 0; i < arr.Length; i++)
                    destination.Add(baseId | arr[i]);
            }
            else
            {
                var bits = chunk.Bits!;
                for (var wordIndex = 0; wordIndex < BitsetWordCount; wordIndex++)
                {
                    var word = bits[wordIndex];
                    while (word != 0)
                    {
                        var bit = BitOperations.TrailingZeroCount(word);
                        destination.Add(baseId | (uint)((wordIndex << 6) | bit));
                        word &= word - 1;
                    }
                }
            }
        }
    }

    public IEnumerable<long> EnumerateIds()
    {
        for (var c = 0; c < _chunks.Length; c++)
        {
            var chunk = _chunks[c];
            var baseId = chunk.HighKey << 16;
            if (chunk.Array is not null)
            {
                foreach (var low in chunk.Array)
                    yield return baseId | low;
            }
            else
            {
                var bits = chunk.Bits!;
                for (var wordIndex = 0; wordIndex < BitsetWordCount; wordIndex++)
                {
                    var word = bits[wordIndex];
                    while (word != 0)
                    {
                        var bit = BitOperations.TrailingZeroCount(word);
                        yield return baseId | (uint)((wordIndex << 6) | bit);
                        word &= word - 1;
                    }
                }
            }
        }
    }

    private int FindChunkIndex(long highKey)
    {
        var low = 0;
        var high = _chunks.Length - 1;
        while (low <= high)
        {
            var mid = low + ((high - low) >> 1);
            var midKey = _chunks[mid].HighKey;
            if (midKey == highKey)
                return mid;
            if (midKey < highKey)
                low = mid + 1;
            else
                high = mid - 1;
        }
        return -1;
    }

    private static Chunk FinalizeBuilderChunk(long highKey, List<ushort> array, ulong[]? bits, int count)
    {
        if (bits is not null)
            return new Chunk(highKey, count, null, bits);

        return new Chunk(highKey, count, array.ToArray(), null);
    }

    private static CompressedIdBitmap CreateFromChunks(List<Chunk> chunks)
    {
        if (chunks.Count == 0)
            return Empty;

        var array = chunks.ToArray();
        long totalCount = 0;
        long totalBytes = BaseObjectOverheadBytes + array.Length * 32L;
        for (var i = 0; i < array.Length; i++)
        {
            totalCount += array[i].Count;
            totalBytes += array[i].PayloadBytes;
        }

        return new CompressedIdBitmap(array, totalCount, totalBytes);
    }

    private static Chunk IntersectChunk(in Chunk left, in Chunk right)
    {
        if (left.Array is not null && right.Array is not null)
            return IntersectArrays(left.HighKey, left.Array, right.Array);

        if (left.Array is not null && right.Bits is not null)
            return IntersectArrayAndBits(left.HighKey, left.Array, right.Bits);

        if (left.Bits is not null && right.Array is not null)
            return IntersectArrayAndBits(left.HighKey, right.Array, left.Bits);

        var bits = new ulong[BitsetWordCount];
        var leftBits = left.Bits!;
        var rightBits = right.Bits!;
        var count = 0;
        for (var i = 0; i < BitsetWordCount; i++)
        {
            var word = leftBits[i] & rightBits[i];
            bits[i] = word;
            count += BitOperations.PopCount(word);
        }

        return CreateNormalizedFromBits(left.HighKey, bits, count);
    }

    private static Chunk IntersectArrays(long highKey, ushort[] left, ushort[] right)
    {
        var smaller = left.Length <= right.Length ? left : right;
        var larger = left.Length <= right.Length ? right : left;

        var buffer = new ushort[smaller.Length];
        var pos = 0;
        if (larger.Length > smaller.Length * 16)
        {
            for (var i = 0; i < smaller.Length; i++)
            {
                if (System.Array.BinarySearch(larger, smaller[i]) >= 0)
                    buffer[pos++] = smaller[i];
            }
        }
        else
        {
            var i = 0;
            var j = 0;
            while (i < smaller.Length && j < larger.Length)
            {
                var a = smaller[i];
                var b = larger[j];
                if (a == b)
                {
                    buffer[pos++] = a;
                    i++;
                    j++;
                }
                else if (a < b)
                {
                    i++;
                }
                else
                {
                    j++;
                }
            }
        }

        if (pos == 0)
            return default;
        if (pos == buffer.Length)
            return new Chunk(highKey, pos, buffer, null);

        var trimmed = new ushort[pos];
        System.Array.Copy(buffer, trimmed, pos);
        return new Chunk(highKey, pos, trimmed, null);
    }

    private static Chunk IntersectArrayAndBits(long highKey, ushort[] array, ulong[] bits)
    {
        var buffer = new ushort[array.Length];
        var pos = 0;
        for (var i = 0; i < array.Length; i++)
        {
            var v = array[i];
            if ((bits[v >> 6] & (1UL << (v & 63))) != 0)
                buffer[pos++] = v;
        }

        if (pos == 0)
            return default;
        if (pos == buffer.Length)
            return new Chunk(highKey, pos, buffer, null);

        var trimmed = new ushort[pos];
        System.Array.Copy(buffer, trimmed, pos);
        return new Chunk(highKey, pos, trimmed, null);
    }

    private static Chunk UnionChunk(in Chunk left, in Chunk right)
    {
        if (left.Array is not null && right.Array is not null)
            return UnionArrays(left.HighKey, left.Array, right.Array);

        if (left.Bits is not null && right.Array is not null)
            return UnionBitsAndArray(left.HighKey, left.Bits, left.Count, right.Array);

        if (left.Array is not null && right.Bits is not null)
            return UnionBitsAndArray(left.HighKey, right.Bits, right.Count, left.Array);

        var bits = new ulong[BitsetWordCount];
        var leftBits = left.Bits!;
        var rightBits = right.Bits!;
        var count = 0;
        for (var i = 0; i < BitsetWordCount; i++)
        {
            var word = leftBits[i] | rightBits[i];
            bits[i] = word;
            count += BitOperations.PopCount(word);
        }

        return new Chunk(left.HighKey, count, null, bits);
    }

    private static Chunk UnionArrays(long highKey, ushort[] left, ushort[] right)
    {
        if (left.Length + right.Length <= ArrayMaxCardinality)
        {
            var buffer = new ushort[left.Length + right.Length];
            var i = 0;
            var j = 0;
            var pos = 0;
            while (i < left.Length && j < right.Length)
            {
                var a = left[i];
                var b = right[j];
                if (a == b)
                {
                    buffer[pos++] = a;
                    i++;
                    j++;
                }
                else if (a < b)
                {
                    buffer[pos++] = a;
                    i++;
                }
                else
                {
                    buffer[pos++] = b;
                    j++;
                }
            }
            while (i < left.Length) buffer[pos++] = left[i++];
            while (j < right.Length) buffer[pos++] = right[j++];

            if (pos == buffer.Length)
                return new Chunk(highKey, pos, buffer, null);

            var trimmed = new ushort[pos];
            System.Array.Copy(buffer, trimmed, pos);
            return new Chunk(highKey, pos, trimmed, null);
        }

        var bits = new ulong[BitsetWordCount];
        var count = 0;
        for (var i = 0; i < left.Length; i++)
        {
            var v = left[i];
            var mask = 1UL << (v & 63);
            if ((bits[v >> 6] & mask) == 0)
            {
                bits[v >> 6] |= mask;
                count++;
            }
        }
        for (var i = 0; i < right.Length; i++)
        {
            var v = right[i];
            var mask = 1UL << (v & 63);
            if ((bits[v >> 6] & mask) == 0)
            {
                bits[v >> 6] |= mask;
                count++;
            }
        }

        return CreateNormalizedFromBits(highKey, bits, count);
    }

    private static Chunk UnionBitsAndArray(long highKey, ulong[] sourceBits, int sourceCount, ushort[] array)
    {
        var bits = new ulong[BitsetWordCount];
        System.Array.Copy(sourceBits, bits, BitsetWordCount);
        var count = sourceCount;
        for (var i = 0; i < array.Length; i++)
        {
            var v = array[i];
            var mask = 1UL << (v & 63);
            if ((bits[v >> 6] & mask) == 0)
            {
                bits[v >> 6] |= mask;
                count++;
            }
        }

        return new Chunk(highKey, count, null, bits);
    }

    private static Chunk DifferenceChunk(in Chunk left, in Chunk right)
    {
        if (left.Array is not null && right.Array is not null)
        {
            var a = left.Array;
            var b = right.Array;
            var buffer = new ushort[a.Length];
            var i = 0;
            var j = 0;
            var pos = 0;
            while (i < a.Length && j < b.Length)
            {
                if (a[i] == b[j])
                {
                    i++;
                    j++;
                }
                else if (a[i] < b[j])
                {
                    buffer[pos++] = a[i++];
                }
                else
                {
                    j++;
                }
            }
            while (i < a.Length) buffer[pos++] = a[i++];

            if (pos == 0)
                return default;
            if (pos == buffer.Length)
                return new Chunk(left.HighKey, pos, buffer, null);

            var trimmed = new ushort[pos];
            System.Array.Copy(buffer, trimmed, pos);
            return new Chunk(left.HighKey, pos, trimmed, null);
        }

        if (left.Array is not null && right.Bits is not null)
        {
            var a = left.Array;
            var bBits = right.Bits;
            var buffer = new ushort[a.Length];
            var pos = 0;
            for (var i = 0; i < a.Length; i++)
            {
                var v = a[i];
                if ((bBits[v >> 6] & (1UL << (v & 63))) == 0)
                    buffer[pos++] = v;
            }
            if (pos == 0)
                return default;
            if (pos == buffer.Length)
                return new Chunk(left.HighKey, pos, buffer, null);

            var trimmed = new ushort[pos];
            System.Array.Copy(buffer, trimmed, pos);
            return new Chunk(left.HighKey, pos, trimmed, null);
        }

        if (left.Bits is not null && right.Array is not null)
        {
            var bits = new ulong[BitsetWordCount];
            System.Array.Copy(left.Bits, bits, BitsetWordCount);
            var count = left.Count;
            var b = right.Array;
            for (var i = 0; i < b.Length; i++)
            {
                var v = b[i];
                var mask = 1UL << (v & 63);
                if ((bits[v >> 6] & mask) != 0)
                {
                    bits[v >> 6] &= ~mask;
                    count--;
                }
            }
            return CreateNormalizedFromBits(left.HighKey, bits, count);
        }

        var diffBits = new ulong[BitsetWordCount];
        var lBits = left.Bits!;
        var rBits = right.Bits!;
        var diffCount = 0;
        for (var i = 0; i < BitsetWordCount; i++)
        {
            var word = lBits[i] & ~rBits[i];
            diffBits[i] = word;
            diffCount += BitOperations.PopCount(word);
        }

        return CreateNormalizedFromBits(left.HighKey, diffBits, diffCount);
    }

    private static Chunk CreateNormalizedFromBits(long highKey, ulong[] bits, int count)
    {
        if (count == 0)
            return default;
        if (count > ArrayMaxCardinality)
            return new Chunk(highKey, count, null, bits);

        var array = new ushort[count];
        var pos = 0;
        for (var wordIndex = 0; wordIndex < BitsetWordCount; wordIndex++)
        {
            var word = bits[wordIndex];
            while (word != 0)
            {
                var bit = BitOperations.TrailingZeroCount(word);
                array[pos++] = (ushort)((wordIndex << 6) | bit);
                word &= word - 1;
            }
        }

        return new Chunk(highKey, count, array, null);
    }

    private readonly struct Chunk(long highKey, int count, ushort[]? array, ulong[]? bits)
    {
        public readonly long HighKey = highKey;
        public readonly int Count = count;
        public readonly ushort[]? Array = array;
        public readonly ulong[]? Bits = bits;

        public long PayloadBytes => Array is not null
            ? 24L + Array.Length * 2L
            : 24L + BitsetWordCount * 8L;
    }
}
