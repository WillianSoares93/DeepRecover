using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Numerics;
using System.Text;

namespace DeepRecover.Core;

public interface IVolumeScanner
{
    string FsName { get; }
    /// <summary>Alinhamento (tamanho do cluster) usado na varredura por assinatura.</summary>
    int AlignSize { get; }
    /// <summary>Offsets iniciais de arquivos já encontrados com nome original (evita duplicar na varredura por assinatura).</summary>
    HashSet<long> KnownStarts { get; }
    void Scan(IProgress<(double pct, string msg)> progress, CancellationToken ct, Action<IList<FoundFile>> onBatch);
    /// <summary>Regiões NÃO alocadas do volume (offset, tamanho em bytes).</summary>
    List<(long start, long length)> FreeRanges();
}

public static class VolumeFactory
{
    public static IVolumeScanner Create(DiskReader d)
    {
        var b = d.ReadBytes(0, 512);
        if (b.Length >= 512)
        {
            string oem = Encoding.ASCII.GetString(b, 3, 8);
            if (oem == "NTFS    ") return new NtfsScanner(d, b);
            if (oem == "EXFAT   ") return new ExFatScanner(d, b);
            if (Encoding.ASCII.GetString(b, 0x52, 8) == "FAT32   ") return new Fat32Scanner(d, b);
        }
        return new RawScanner(d);
    }
}

/// <summary>Sistema de arquivos desconhecido/danificado: só varredura por assinatura, no volume inteiro.</summary>
public sealed class RawScanner : IVolumeScanner
{
    private readonly DiskReader _d;
    public RawScanner(DiskReader d) => _d = d;
    public string FsName => "Desconhecido/RAW (somente varredura por assinatura)";
    public int AlignSize => 512;
    public HashSet<long> KnownStarts { get; } = new();
    public void Scan(IProgress<(double pct, string msg)> progress, CancellationToken ct, Action<IList<FoundFile>> onBatch) { }
    public List<(long start, long length)> FreeRanges() => new() { (0, _d.Length) };
}

/// <summary>Utilitários para bitmaps de alocação (bit 1 = cluster em uso). Usado por NTFS e exFAT.</summary>
public static class BitmapUtil
{
    private static bool Get(byte[] bm, long i)
    {
        long bi = i >> 3;
        return bi >= bm.Length || (bm[bi] & (1 << (int)(i & 7))) != 0;
    }

    public static long CountSet(byte[] bm, long start, long len)
    {
        long end = start + len, c = 0, i = start;
        while (i < end && (i & 7) != 0) { if (Get(bm, i)) c++; i++; }
        while (i + 8 <= end)
        {
            long bi = i >> 3;
            c += bi < bm.Length ? BitOperations.PopCount(bm[bi]) : 8;
            i += 8;
        }
        while (i < end) { if (Get(bm, i)) c++; i++; }
        return c;
    }

    /// <summary>Converte as regiões com bit 0 em intervalos de bytes: offset = baseOffset + bit * clusterSize.</summary>
    public static List<(long start, long length)> FreeRuns(byte[] bm, long bits, long clusterSize, long baseOffset)
    {
        var res = new List<(long, long)>();
        long runStart = -1, i = 0;
        while (i < bits)
        {
            if ((i & 7) == 0 && i + 8 <= bits)
            {
                byte b = (i >> 3) < bm.Length ? bm[i >> 3] : (byte)0xFF;
                if (b == 0xFF)
                {
                    if (runStart >= 0) { res.Add((baseOffset + runStart * clusterSize, (i - runStart) * clusterSize)); runStart = -1; }
                    i += 8; continue;
                }
                if (b == 0) { if (runStart < 0) runStart = i; i += 8; continue; }
            }
            if (!Get(bm, i)) { if (runStart < 0) runStart = i; }
            else if (runStart >= 0) { res.Add((baseOffset + runStart * clusterSize, (i - runStart) * clusterSize)); runStart = -1; }
            i++;
        }
        if (runStart >= 0) res.Add((baseOffset + runStart * clusterSize, (bits - runStart) * clusterSize));
        return res;
    }
}
