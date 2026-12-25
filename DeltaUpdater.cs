using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace CleanTB;

/// <summary>
/// Content-defined chunked (FastCDC) HTTP Range delta updater.
/// Downloads only chunks missing from the local executable, then validates full SHA-256.
/// </summary>
public static class DeltaUpdater
{
    private const uint CdcMagic = 0x31434443u; // "CDC1"
    private const int MinChunk = 4096;
    private const int MaxChunk = 65536;
    private const uint AvgMask = 0x00003FFFu; // ~16 KB target average chunk
    private const long MergeGapBytes = 8192;
    private const long MaxRangeSpanBytes = 4L * 1024 * 1024;
    private const int MaxHttpRangeRequests = 128;

    private static readonly uint[] Gear = BuildGearTable();

    private static uint[] BuildGearTable()
    {
        var t = new uint[256];
        ulong x = 0x436C65616E544231UL; // "CleanTB1"
        for (int i = 0; i < 256; i++)
        {
            x += 0x9E3779B97F4A7C15UL;
            ulong z = x;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            t[i] = (uint)z;
        }
        return t;
    }

    public sealed record ChunkEntry(int Length, byte[] Sha256);

    public sealed record CdcIndex(long TotalSize, byte[] FullSha256, IReadOnlyList<ChunkEntry> Chunks);

    public sealed record LocalChunkLocation(long Offset, int Length);

    public sealed record CopyOp(long DestOffset, long SourceOffset, int Length);

    public sealed record DownloadSpan(long StartOffset, long EndOffsetInclusive)
    {
        public long Length => (EndOffsetInclusive - StartOffset) + 1;
    }

    public sealed record DeltaPlan(
        long TotalSize,
        long ReusedBytes,
        long DownloadBytes,
        IReadOnlyList<CopyOp> LocalCopies,
        IReadOnlyList<DownloadSpan> RemoteSpans);

    private readonly struct HashKey : IEquatable<HashKey>
    {
        private readonly ulong _a, _b, _c, _d;

        public HashKey(ReadOnlySpan<byte> sha256)
        {
            _a = BitConverter.ToUInt64(sha256[0..8]);
            _b = BitConverter.ToUInt64(sha256[8..16]);
            _c = BitConverter.ToUInt64(sha256[16..24]);
            _d = BitConverter.ToUInt64(sha256[24..32]);
        }

        public bool Equals(HashKey other) =>
            _a == other._a && _b == other._b && _c == other._c && _d == other._d;

        public override bool Equals(object? obj) => obj is HashKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_a, _b, _c, _d);
    }

    public static byte[] BuildCdcIndexBytes(byte[] data)
    {
        byte[] fullHash = SHA256.HashData(data);
        var lengths = new List<int>(Math.Max(16, data.Length / 16384));
        var hashes = new List<byte[]>(Math.Max(16, data.Length / 16384));

        int pos = 0;
        while (pos < data.Length)
        {
            int chunkLen = FindChunkLength(data.AsSpan(pos));
            lengths.Add(chunkLen);
            hashes.Add(SHA256.HashData(data.AsSpan(pos, chunkLen)));
            pos += chunkLen;
        }

        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        using (var bw = new BinaryWriter(gz))
        {
            bw.Write(CdcMagic);
            bw.Write((long)data.Length);
            bw.Write(fullHash);
            bw.Write(lengths.Count);
            for (int i = 0; i < lengths.Count; i++)
            {
                bw.Write(lengths[i]);
                bw.Write(hashes[i]);
            }
        }
        return ms.ToArray();
    }

    public static CdcIndex ParseCdcIndex(byte[] gzBytes)
    {
        using var ms = new MemoryStream(gzBytes, writable: false);
        using var gz = new GZipStream(ms, CompressionMode.Decompress);
        using var br = new BinaryReader(gz);

        uint magic = br.ReadUInt32();
        if (magic != CdcMagic)
        {
            throw new InvalidDataException($"Unsupported CDC index magic: 0x{magic:X8}");
        }

        long totalSize = br.ReadInt64();
        byte[] fullSha256 = br.ReadBytes(32);
        if (fullSha256.Length != 32 || totalSize <= 0)
        {
            throw new InvalidDataException("Invalid CDC index header.");
        }

        int count = br.ReadInt32();
        if (count <= 0 || count > 2_000_000)
        {
            throw new InvalidDataException("Invalid CDC chunk count.");
        }

        var chunks = new List<ChunkEntry>(count);
        long summed = 0;
        for (int i = 0; i < count; i++)
        {
            int len = br.ReadInt32();
            byte[] h = br.ReadBytes(32);
            if (len <= 0 || len > MaxChunk || h.Length != 32)
            {
                throw new InvalidDataException($"Invalid CDC chunk entry at {i}.");
            }
            chunks.Add(new ChunkEntry(len, h));
            summed += len;
        }

        if (summed != totalSize)
        {
            throw new InvalidDataException("CDC chunk lengths do not sum to total size.");
        }

        return new CdcIndex(totalSize, fullSha256, chunks);
    }

    private static int FindChunkLength(ReadOnlySpan<byte> span)
    {
        int remaining = span.Length;
        if (remaining <= MinChunk) return remaining;

        int maxLen = Math.Min(MaxChunk, remaining);
        uint fp = 0;
        for (int i = MinChunk; i < maxLen; i++)
        {
            fp = (fp << 1) + Gear[span[i]];
            if ((fp & AvgMask) == 0)
            {
                return i + 1;
            }
        }
        return maxLen;
    }

    private static Dictionary<HashKey, LocalChunkLocation> IndexLocalFile(string localFilePath)
    {
        byte[] localBytes = File.ReadAllBytes(localFilePath);
        return IndexLocalBytes(localBytes);
    }

    private static Dictionary<HashKey, LocalChunkLocation> IndexLocalBytes(byte[] localBytes)
    {
        var map = new Dictionary<HashKey, LocalChunkLocation>(Math.Max(16, localBytes.Length / 16384));
        Span<byte> hash = stackalloc byte[32];
        int pos = 0;
        while (pos < localBytes.Length)
        {
            int chunkLen = FindChunkLength(localBytes.AsSpan(pos));
            SHA256.HashData(localBytes.AsSpan(pos, chunkLen), hash);
            var key = new HashKey(hash);
            map.TryAdd(key, new LocalChunkLocation(pos, chunkLen));
            pos += chunkLen;
        }
        return map;
    }

    public static DeltaPlan BuildPlan(CdcIndex targetIndex, byte[] localBytes)
    {
        var localMap = IndexLocalBytes(localBytes);
        return BuildPlanFromMap(targetIndex, localMap);
    }

    private static DeltaPlan BuildPlanFromMap(CdcIndex targetIndex, Dictionary<HashKey, LocalChunkLocation> localMap)
    {
        var copies = new List<CopyOp>();
        var rawMissing = new List<DownloadSpan>();

        long destOffset = 0;
        long reusedBytes = 0;

        foreach (var chunk in targetIndex.Chunks)
        {
            var key = new HashKey(chunk.Sha256);
            if (localMap.TryGetValue(key, out var src) && src.Length == chunk.Length)
            {
                copies.Add(new CopyOp(destOffset, src.Offset, chunk.Length));
                reusedBytes += chunk.Length;
            }
            else
            {
                long start = destOffset;
                long end = destOffset + chunk.Length - 1;
                if (rawMissing.Count > 0 && start == rawMissing[^1].EndOffsetInclusive + 1)
                {
                    rawMissing[^1] = new DownloadSpan(rawMissing[^1].StartOffset, end);
                }
                else
                {
                    rawMissing.Add(new DownloadSpan(start, end));
                }
            }
            destOffset += chunk.Length;
        }

        // Coalesce nearby missing spans separated by tiny reused gaps to minimize HTTP Range requests
        var merged = new List<DownloadSpan>(rawMissing.Count);
        foreach (var span in rawMissing)
        {
            if (merged.Count > 0)
            {
                var prev = merged[^1];
                long gap = span.StartOffset - (prev.EndOffsetInclusive + 1);
                long combinedLen = (span.EndOffsetInclusive - prev.StartOffset) + 1;
                if (gap <= MergeGapBytes && combinedLen <= MaxRangeSpanBytes)
                {
                    merged[^1] = new DownloadSpan(prev.StartOffset, span.EndOffsetInclusive);
                    continue;
                }
            }

            // Split oversized contiguous spans into MaxRangeSpanBytes chunks for smooth progress updates
            long cur = span.StartOffset;
            while (cur <= span.EndOffsetInclusive)
            {
                long end = Math.Min(span.EndOffsetInclusive, cur + MaxRangeSpanBytes - 1);
                merged.Add(new DownloadSpan(cur, end));
                cur = end + 1;
            }
        }

        long dlBytes = 0;
        foreach (var span in merged) dlBytes += span.Length;

        return new DeltaPlan(targetIndex.TotalSize, reusedBytes, dlBytes, copies, merged);
    }

    public static void ApplyPlan(
        DeltaPlan plan,
        Stream localSource,
        Stream destStream,
        Func<DownloadSpan, byte[]> fetchSpan)
    {
        destStream.SetLength(plan.TotalSize);

        byte[] copyBuf = new byte[65536];
        foreach (var op in plan.LocalCopies)
        {
            localSource.Position = op.SourceOffset;
            destStream.Position = op.DestOffset;
            int rem = op.Length;
            while (rem > 0)
            {
                int read = localSource.Read(copyBuf, 0, Math.Min(rem, copyBuf.Length));
                if (read <= 0) throw new EndOfStreamException("Unexpected EOF reading local chunk.");
                destStream.Write(copyBuf, 0, read);
                rem -= read;
            }
        }

        foreach (var span in plan.RemoteSpans)
        {
            byte[] remoteData = fetchSpan(span);
            if (remoteData.Length != span.Length)
            {
                throw new InvalidDataException($"Remote range length mismatch: expected {span.Length}, got {remoteData.Length}.");
            }
            destStream.Position = span.StartOffset;
            destStream.Write(remoteData, 0, remoteData.Length);
        }

        destStream.Flush();
    }

    public static async Task<bool> TryDownloadDeltaAsync(
        HttpClient client,
        string localExePath,
        string deltaIndexUrl,
        string downloadUrl,
        string tempFilePath,
        Action<int, string> reportProgress,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(localExePath) || !File.Exists(localExePath) || string.IsNullOrEmpty(deltaIndexUrl))
        {
            return false;
        }

        try
        {
            reportProgress(2, "Checking changed update blocks...");
            using var idxResp = await client.GetAsync(deltaIndexUrl, ct);
            if (!idxResp.IsSuccessStatusCode) return false;

            byte[] idxBytes = await idxResp.Content.ReadAsByteArrayAsync(ct);
            CdcIndex targetIndex = ParseCdcIndex(idxBytes);

            Dictionary<HashKey, LocalChunkLocation> localMap;
            try
            {
                localMap = IndexLocalFile(localExePath);
            }
            catch
            {
                return false;
            }

            DeltaPlan plan = BuildPlanFromMap(targetIndex, localMap);

            // Already identical on disk
            if (plan.RemoteSpans.Count == 0)
            {
                File.Copy(localExePath, tempFilePath, overwrite: true);
                if (VerifyFileSha256(tempFilePath, targetIndex.FullSha256))
                {
                    reportProgress(100, "Update ready...");
                    return true;
                }
                return false;
            }

            // Fall back cleanly if too many range requests or negligible delta savings (<15%)
            if (plan.RemoteSpans.Count > MaxHttpRangeRequests || plan.DownloadBytes >= (long)(plan.TotalSize * 0.85))
            {
                return false;
            }

            long totalToDownload = Math.Max(1, plan.DownloadBytes);
            long downloaded = 0;
            string effectiveUrl = downloadUrl;
            byte[] transferBuf = new byte[65536];

            await using (var src = new FileStream(localExePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            await using (var dst = new FileStream(tempFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: false))
            {
                dst.SetLength(plan.TotalSize);

                // 1. Copy unchanged content-matched blocks from local exe
                reportProgress(5, $"Reusing {plan.ReusedBytes / (1024.0 * 1024.0):F1} MB existing content...");
                foreach (var op in plan.LocalCopies)
                {
                    ct.ThrowIfCancellationRequested();
                    src.Position = op.SourceOffset;
                    dst.Position = op.DestOffset;
                    int rem = op.Length;
                    while (rem > 0)
                    {
                        int read = src.Read(transferBuf, 0, Math.Min(rem, transferBuf.Length));
                        if (read <= 0) return false;
                        dst.Write(transferBuf, 0, read);
                        rem -= read;
                    }
                }

                // 2. Fetch only changed spans via HTTP 206 Partial Content
                foreach (var span in plan.RemoteSpans)
                {
                    ct.ThrowIfCancellationRequested();

                    HttpResponseMessage? rangeResp = null;
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, effectiveUrl);
                        req.Headers.Range = new RangeHeaderValue(span.StartOffset, span.EndOffsetInclusive);
                        rangeResp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

                        // If resolved CDN signed URL expired, retry once via original GitHub release URL
                        if (!rangeResp.IsSuccessStatusCode && !string.Equals(effectiveUrl, downloadUrl, StringComparison.Ordinal))
                        {
                            rangeResp.Dispose();
                            effectiveUrl = downloadUrl;
                            using var retryReq = new HttpRequestMessage(HttpMethod.Get, effectiveUrl);
                            retryReq.Headers.Range = new RangeHeaderValue(span.StartOffset, span.EndOffsetInclusive);
                            rangeResp = await client.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct);
                        }

                        if (rangeResp.StatusCode != HttpStatusCode.PartialContent)
                        {
                            return false;
                        }

                        if (rangeResp.RequestMessage?.RequestUri != null)
                        {
                            effectiveUrl = rangeResp.RequestMessage.RequestUri.AbsoluteUri;
                        }

                        await using var remoteStream = await rangeResp.Content.ReadAsStreamAsync(ct);
                        dst.Position = span.StartOffset;
                        long remaining = span.Length;
                        while (remaining > 0)
                        {
                            int n = await remoteStream.ReadAsync(transferBuf.AsMemory(0, (int)Math.Min(remaining, transferBuf.Length)), ct);
                            if (n <= 0) break;
                            dst.Write(transferBuf, 0, n);
                            remaining -= n;
                            downloaded += n;

                            int pct = (int)Math.Clamp((downloaded * 95L) / totalToDownload + 5L, 5, 99);
                            string statusText = totalToDownload < 1024 * 1024
                                ? $"Downloading delta update... ({downloaded / 1024.0:F0} KB / {totalToDownload / 1024.0:F0} KB)"
                                : $"Downloading delta update... ({downloaded / (1024.0 * 1024.0):F1} MB / {totalToDownload / (1024.0 * 1024.0):F1} MB)";
                            reportProgress(pct, statusText);
                        }

                        if (remaining != 0) return false;
                    }
                    finally
                    {
                        rangeResp?.Dispose();
                    }
                }

                dst.Flush();
                dst.Position = 0;
                reportProgress(99, "Verifying SHA-256 checksum...");
                byte[] actualHash = SHA256.HashData(dst);
                if (!actualHash.AsSpan().SequenceEqual(targetIndex.FullSha256))
                {
                    return false;
                }
            }

            reportProgress(100, "Delta update verified.");
            return true;
        }
        catch (OperationCanceledException)
        {
            TryDeleteSilent(tempFilePath);
            throw;
        }
        catch
        {
            TryDeleteSilent(tempFilePath);
            return false;
        }
    }

    private static bool VerifyFileSha256(string filePath, byte[] expectedSha256)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] actual = SHA256.HashData(fs);
            return actual.AsSpan().SequenceEqual(expectedSha256);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteSilent(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }
}
