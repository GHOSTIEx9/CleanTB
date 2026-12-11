param(
    [Parameter(Mandatory=$true)][string]$InputExe,
    [Parameter(Mandatory=$true)][string]$OutputBin
)

$ErrorActionPreference = "Stop"

Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public static class LzmsPacker {
    private const uint COMPRESS_ALGORITHM_LZMS = 5;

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

        IntPtr hComp;
        if (!CreateCompressor(COMPRESS_ALGORITHM_LZMS, IntPtr.Zero, out hComp)) {
            throw new Exception("CreateCompressor failed: " + Marshal.GetLastWin32Error());
        }

        try {
            UIntPtr needed;
            Compress(hComp, raw, (UIntPtr)raw.Length, null, UIntPtr.Zero, out needed);
            byte[] comp = new byte[(int)needed];
            UIntPtr actual;
            if (!Compress(hComp, raw, (UIntPtr)raw.Length, comp, needed, out actual)) {
                throw new Exception("Compress failed: " + Marshal.GetLastWin32Error());
            }

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath));
            using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs)) {
                bw.Write((uint)0x31425443); // "CTB1"
                bw.Write((uint)raw.Length);
                bw.Write(tag);
                bw.Write((uint)1); // LZMS
                bw.Write(comp, 0, (int)actual);
            }
        } finally {
            CloseCompressor(hComp);
        }
    }
}
"@

[LzmsPacker]::Pack($InputExe, $OutputBin)
Write-Host "Packed $InputExe -> $OutputBin ($((Get-Item $OutputBin).Length) bytes)"
