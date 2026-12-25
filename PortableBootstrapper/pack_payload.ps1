param(
    [Parameter(Mandatory=$true)][string]$InputExe,
    [Parameter(Mandatory=$true)][string]$OutputBin
)

$ErrorActionPreference = "Stop"

Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public static class LzmsPacker {
    private const uint COMPRESS_ALGORITHM_LZMS = 5;
    private const int BlockSize = 262144; // 256 KB independent blocks for high delta-update chunk reuse

    [DllImport("cabinet.dll", SetLastError = true)]
    private static extern bool CreateCompressor(uint Algorithm, IntPtr AllocationRoutines, out IntPtr CompressorHandle);

    [DllImport("cabinet.dll", SetLastError = true)]
    private static extern bool Compress(IntPtr CompressorHandle, byte[] UncompressedData, UIntPtr UncompressedDataSize, byte[] CompressedBuffer, UIntPtr CompressedBufferSize, out UIntPtr CompressedDataSize);

    [DllImport("cabinet.dll", SetLastError = true)]
    private static extern bool CloseCompressor(IntPtr CompressorHandle);

    public static void Pack(string inputPath, string outputPath) {
        byte[] raw = File.ReadAllBytes(inputPath);
        byte[] hash;
        using (var sha = SHA256.Create()) { hash = sha.ComputeHash(raw); }
        uint tag = BitConverter.ToUInt32(hash, 0);

        int blockCount = (raw.Length + BlockSize - 1) / BlockSize;
        if (blockCount == 0) blockCount = 1;

        var compressedBlocks = new List<byte[]>(blockCount);
        var rawBlockLengths = new List<uint>(blockCount);

        for (int i = 0; i < blockCount; i++) {
            int offset = i * BlockSize;
            int chunkLen = Math.Min(BlockSize, raw.Length - offset);
            byte[] blockBuf = new byte[chunkLen];
            if (chunkLen > 0) {
                Buffer.BlockCopy(raw, offset, blockBuf, 0, chunkLen);
            }

            IntPtr hComp;
            if (!CreateCompressor(COMPRESS_ALGORITHM_LZMS, IntPtr.Zero, out hComp)) {
                throw new Exception("CreateCompressor failed: " + Marshal.GetLastWin32Error());
            }

            try {
                UIntPtr needed;
                Compress(hComp, blockBuf, (UIntPtr)chunkLen, null, UIntPtr.Zero, out needed);
                byte[] comp = new byte[(int)needed];
                UIntPtr actual;
                if (!Compress(hComp, blockBuf, (UIntPtr)chunkLen, comp, needed, out actual)) {
                    throw new Exception("Compress failed: " + Marshal.GetLastWin32Error());
                }

                byte[] trimmed = new byte[(int)actual];
                Buffer.BlockCopy(comp, 0, trimmed, 0, (int)actual);
                compressedBlocks.Add(trimmed);
                rawBlockLengths.Add((uint)chunkLen);
            } finally {
                CloseCompressor(hComp);
            }
        }

        string dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) {
            Directory.CreateDirectory(dir);
        }

        using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write))
        using (var bw = new BinaryWriter(fs)) {
            bw.Write((uint)0x32425443); // "CTB2"
            bw.Write((uint)raw.Length);
            bw.Write(tag);
            bw.Write((uint)blockCount);
            for (int i = 0; i < blockCount; i++) {
                bw.Write(rawBlockLengths[i]);
                bw.Write((uint)compressedBlocks[i].Length);
                bw.Write(compressedBlocks[i]);
            }
        }
    }
}
"@

[LzmsPacker]::Pack($InputExe, $OutputBin)
Write-Host "Packed CTB2 $InputExe -> $OutputBin ($((Get-Item $OutputBin).Length) bytes)"
