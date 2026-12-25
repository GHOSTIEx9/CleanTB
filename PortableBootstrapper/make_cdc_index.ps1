param(
    [Parameter(Mandatory=$true)][string]$InputFile,
    [Parameter(Mandatory=$true)][string]$OutputIndex
)

$ErrorActionPreference = "Stop"

Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

public static class CdcIndexBuilder {
    private const uint Magic = 0x31434443; // "CDC1"
    private const int MinChunk = 4096;
    private const int MaxChunk = 65536;
    private const uint AvgMask = 0x00003FFF; // ~16 KB target average chunk
    private static readonly uint[] Gear = BuildGearTable();

    private static uint[] BuildGearTable() {
        var t = new uint[256];
        ulong x = 0x436C65616E544231UL; // "CleanTB1"
        for (int i = 0; i < 256; i++) {
            x += 0x9E3779B97F4A7C15UL;
            ulong z = x;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            t[i] = (uint)z;
        }
        return t;
    }

    public static int Build(string inputPath, string outputPath) {
        byte[] data = File.ReadAllBytes(inputPath);
        byte[] fullHash;
        using (var sha = SHA256.Create()) {
            fullHash = sha.ComputeHash(data);
        }

        var lengths = new List<int>(Math.Max(16, data.Length / 16384));
        var hashes = new List<byte[]>(Math.Max(16, data.Length / 16384));

        using (var sha = SHA256.Create()) {
            int pos = 0;
            while (pos < data.Length) {
                int remaining = data.Length - pos;
                int chunkLen;
                if (remaining <= MinChunk) {
                    chunkLen = remaining;
                } else {
                    int maxLen = Math.Min(MaxChunk, remaining);
                    uint fp = 0;
                    chunkLen = maxLen;
                    for (int i = MinChunk; i < maxLen; i++) {
                        fp = (fp << 1) + Gear[data[pos + i]];
                        if ((fp & AvgMask) == 0) {
                            chunkLen = i + 1;
                            break;
                        }
                    }
                }

                lengths.Add(chunkLen);
                hashes.Add(sha.ComputeHash(data, pos, chunkLen));
                pos += chunkLen;
            }
        }

        string dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) {
            Directory.CreateDirectory(dir);
        }

        using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write))
        using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
        using (var bw = new BinaryWriter(gz)) {
            bw.Write(Magic);
            bw.Write((long)data.Length);
            bw.Write(fullHash);
            bw.Write(lengths.Count);
            for (int i = 0; i < lengths.Count; i++) {
                bw.Write(lengths[i]);
                bw.Write(hashes[i]);
            }
        }

        return lengths.Count;
    }
}
"@

$chunks = [CdcIndexBuilder]::Build((Resolve-Path $InputFile).Path, $OutputIndex)
Write-Host "Built CDC index $OutputIndex ($chunks chunks, $((Get-Item $OutputIndex).Length) bytes)"
