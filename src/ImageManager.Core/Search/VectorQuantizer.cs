using System.Numerics;
using System.Runtime.CompilerServices;

namespace ImageManager.Core.Search;

/// <summary>
/// 面向百万级本地向量检索的纯内存量化与相似度计算内核：
/// 支持 SQ8（Int8 标量量化，4× 压缩）与 BQ1（1-bit 二值量化，32× 压缩）两阶段粗排/精排。
/// </summary>
public static class VectorQuantizer
{
    public static int GetBq1WordCount(int dimension)
    {
        if (dimension <= 0)
            throw new ArgumentOutOfRangeException(nameof(dimension), "向量维度必须大于 0。");
        return (dimension + 63) >> 6;
    }

    public static int GetBq1ByteLength(int dimension) => GetBq1WordCount(dimension) * sizeof(ulong);

    /// <summary>
    /// 校验向量有效性并执行 L2 单位归一化；含 NaN/Infinity 或全零向量时返回 false。
    /// </summary>
    public static bool TryNormalizeL2(ReadOnlySpan<float> source, Span<float> destination)
    {
        if (source.Length == 0 || destination.Length < source.Length)
            return false;

        double sumSq = 0;
        for (var i = 0; i < source.Length; i++)
        {
            var v = source[i];
            if (!float.IsFinite(v))
                return false;
            sumSq += (double)v * v;
        }

        if (sumSq <= 1e-18)
            return false;

        var invNorm = (float)(1.0 / Math.Sqrt(sumSq));
        for (var i = 0; i < source.Length; i++)
            destination[i] = source[i] * invNorm;

        return true;
    }

    /// <summary>
    /// 对单位向量执行对称 SQ8 标量量化（sbyte [-127, 127]），输出还原缩放因子 <paramref name="scale"/>。
    /// </summary>
    public static void QuantizeSq8(ReadOnlySpan<float> unitVector, Span<sbyte> destination, out float scale)
    {
        if (destination.Length < unitVector.Length)
            throw new ArgumentException("目标 SQ8 缓冲区长度不足。", nameof(destination));

        float maxAbs = 0f;
        for (var i = 0; i < unitVector.Length; i++)
        {
            var a = MathF.Abs(unitVector[i]);
            if (a > maxAbs)
                maxAbs = a;
        }

        if (maxAbs <= 1e-12f)
        {
            destination[..unitVector.Length].Clear();
            scale = 0f;
            return;
        }

        scale = maxAbs / 127f;
        var invScale = 127f / maxAbs;
        for (var i = 0; i < unitVector.Length; i++)
        {
            var q = (int)MathF.Round(unitVector[i] * invScale);
            destination[i] = (sbyte)Math.Clamp(q, -127, 127);
        }
    }

    /// <summary>
    /// 将向量按符号位打包为 1-bit 二值编码（每 64 维占 1 个 ulong，尾 bit 置 0）。
    /// </summary>
    public static void QuantizeBq1(ReadOnlySpan<float> vector, Span<ulong> destination)
    {
        var words = GetBq1WordCount(vector.Length);
        if (destination.Length < words)
            throw new ArgumentException("目标 BQ1 缓冲区长度不足。", nameof(destination));

        destination[..words].Clear();
        for (var i = 0; i < vector.Length; i++)
        {
            if (vector[i] >= 0f)
                destination[i >> 6] |= 1UL << (i & 63);
        }
    }

    /// <summary>
    /// 基于硬件 POPCNT 计算两段 BQ1 二值编码的汉明距离（越小代表方向越相似）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ComputeHammingDistance(ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right)
    {
        var len = Math.Min(left.Length, right.Length);
        int dist = 0;
        var i = 0;
        for (; i <= len - 4; i += 4)
        {
            dist += BitOperations.PopCount(left[i] ^ right[i])
                  + BitOperations.PopCount(left[i + 1] ^ right[i + 1])
                  + BitOperations.PopCount(left[i + 2] ^ right[i + 2])
                  + BitOperations.PopCount(left[i + 3] ^ right[i + 3]);
        }

        for (; i < len; i++)
            dist += BitOperations.PopCount(left[i] ^ right[i]);

        return dist;
    }

    /// <summary>
    /// 计算 float32 查询单位向量与 SQ8 量化候选向量的高精度余弦相似度（4 路流水线展开，零托管分配）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float DotProductFloatSq8(
        ReadOnlySpan<float> queryUnit,
        ReadOnlySpan<sbyte> candidateSq8,
        float candidateScale)
    {
        if (candidateScale == 0f || queryUnit.Length != candidateSq8.Length)
            return 0f;

        float acc0 = 0f, acc1 = 0f, acc2 = 0f, acc3 = 0f;
        var len = queryUnit.Length;
        var i = 0;
        for (; i <= len - 4; i += 4)
        {
            acc0 += queryUnit[i] * candidateSq8[i];
            acc1 += queryUnit[i + 1] * candidateSq8[i + 1];
            acc2 += queryUnit[i + 2] * candidateSq8[i + 2];
            acc3 += queryUnit[i + 3] * candidateSq8[i + 3];
        }

        float sum = (acc0 + acc1) + (acc2 + acc3);
        for (; i < len; i++)
            sum += queryUnit[i] * candidateSq8[i];

        return sum * candidateScale;
    }

    /// <summary>
    /// 计算两个 SQ8 量化单位向量的余弦相似度（SIMD 宽整数点积 + 零托管分配，用于 SSCD 派生图聚类精排）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float DotProductSq8Sq8(
        ReadOnlySpan<sbyte> leftSq8,
        float leftScale,
        ReadOnlySpan<sbyte> rightSq8,
        float rightScale)
    {
        if (leftScale == 0f || rightScale == 0f || leftSq8.Length != rightSq8.Length)
            return 0f;

        var len = leftSq8.Length;
        var i = 0;
        var intSum = 0;

        if (Vector.IsHardwareAccelerated && len >= Vector<sbyte>.Count)
        {
            var width = Vector<sbyte>.Count;
            var acc = Vector<int>.Zero;
            for (; i <= len - width; i += width)
            {
                var vl = new Vector<sbyte>(leftSq8.Slice(i, width));
                var vr = new Vector<sbyte>(rightSq8.Slice(i, width));
                Vector.Widen(vl, out var l0, out var l1);
                Vector.Widen(vr, out var r0, out var r1);
                var p0 = l0 * r0;
                var p1 = l1 * r1;
                Vector.Widen(p0, out var p0a, out var p0b);
                Vector.Widen(p1, out var p1a, out var p1b);
                acc += (p0a + p0b) + (p1a + p1b);
            }

            intSum = Vector.Sum(acc);
        }

        int s0 = 0, s1 = 0, s2 = 0, s3 = 0;
        for (; i <= len - 4; i += 4)
        {
            s0 += leftSq8[i] * rightSq8[i];
            s1 += leftSq8[i + 1] * rightSq8[i + 1];
            s2 += leftSq8[i + 2] * rightSq8[i + 2];
            s3 += leftSq8[i + 3] * rightSq8[i + 3];
        }

        intSum += (s0 + s1) + (s2 + s3);
        for (; i < len; i++)
            intSum += leftSq8[i] * rightSq8[i];

        return intSum * (leftScale * rightScale);
    }
}
