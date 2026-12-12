using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text;

namespace DeepRecover.Core;

/// <summary>Leitura paginada da tabela FAT (evita carregar centenas de MB na memória).</summary>
internal sealed class FatTable
{
    private readonly DiskReader _d;
    private readonly long _off, _len;
    private readonly uint _mask;
    private readonly byte[] _page = new byte[4096];
    private long _pageStart = -1;

    public FatTable(DiskReader d, long off, long len, uint mask) { _d = d; _off = off; _len = len; _mask = mask; }

    public uint Get(uint c)
    {
        long pos = (long)c * 4;
        if (pos + 4 > _len) return 0xFFFFFFFF & _mask;
        long ps = pos & ~4095L;
        if (ps != _pageStart)
        {
            Array.Clear(_page);
            _d.Read(_off + ps, _page, 0, 4096);
            _pageStart = ps;
        }
        return BitConverter.ToUInt32(_page, (int)(pos - ps)) & _mask;
    }
}

internal static class DosTime
{
    public static DateTime? From(uint ts)
    {
        try
        {
            int y = 1980 + (int)(ts >> 25), mo = (int)((ts >> 21) & 0xF), d = (int)((ts >> 16) & 0x1F);
            int h = (int)((ts >> 11) & 0x1F), mi = (int)((ts >> 5) & 0x3F), s = (int)(ts & 0x1F) * 2;
            return new DateTime(y, mo, d, h, mi, Math.Min(s, 59));
        }
        catch { return null; }
    }
}

internal readonly record struct DirJob(uint First, long DataLen, bool Contiguous, string Path, bool Deleted, int Depth);

// =====================================================================================
//  exFAT  – nomes completos preservados nas entradas apagadas; ideal para pendrives/SD
// =====================================================================================
public sealed class ExFatScanner : IVolumeScanner
{
    private readonly DiskReader _d;
    private readonly int _cs;
    private readonly long _heapOff, _clusterCount, _fatOff, _fatLen;
    private readonly uint _root;
    private FatTable _fat;
    private byte[] _bitmap = Array.Empty<byte>();
    private const int MaxDirBytes = 128 << 20;

    public string FsName => "exFAT";
    public int AlignSize => _cs;
    public HashSet<long> KnownStarts { get; } = new();

    public ExFatScanner(DiskReader d, byte[] b)
    {
        _d = d;
        int bps = 1 << b[0x6C];
        _cs = bps << b[0x6D];
        _fatOff = BitConverter.ToUInt32(b, 0x50) * (long)bps;
        _fatLen = BitConverter.ToUInt32(b, 0x54) * (long)bps;
        _heapOff = BitConverter.ToUInt32(b, 0x58) * (long)bps;
        _clusterCount = BitConverter.ToUInt32(b, 0x5C);
        _root = BitConverter.ToUInt32(b, 0x60);
        if (bps < 512 || _cs <= 0 || _cs > (32 << 20) || _clusterCount == 0 || _root < 2)
            throw new InvalidDataException("Setor de boot exFAT inválido.");
    }

    private long ClusterOff(uint c) => _heapOff + (long)(c - 2) * _cs;

    public List<(long start, long length)> FreeRanges()
    {
        if (_bitmap.Length == 0) LoadBitmapIfNeeded();
        return BitmapUtil.FreeRuns(_bitmap, _clusterCount, _cs, _heapOff);
    }

    private void LoadBitmapIfNeeded()
    {
        _fat ??= new FatTable(_d, _fatOff, _fatLen, 0xFFFFFFFF);
        var data = ReadClusters(Chain(_root, false, 0));
        for (int i = 0; i + 32 <= data.Length; i += 32)
        {
            if (data[i] == 0) break;
            if (data[i] == 0x81)
            {
                uint first = BitConverter.ToUInt32(data, i + 20);
                long len = BitConverter.ToInt64(data, i + 24);
                if (len > 0 && len < (1L << 31))
                {
                    var raw = ReadClusters(Chain(first, false, len));
                    _bitmap = raw.AsSpan(0, (int)Math.Min(len, raw.Length)).ToArray();
                }
                return;
            }
        }
    }

    public void Scan(IProgress<(double pct, string msg)> progress, CancellationToken ct, Action<IList<FoundFile>> onBatch)
    {
        progress.Report((0, "Lendo estruturas do exFAT…"));
        _fat = new FatTable(_d, _fatOff, _fatLen, 0xFFFFFFFF);
        LoadBitmapIfNeeded();

        var stack = new Stack<DirJob>();
        var visited = new HashSet<uint> { _root };
        stack.Push(new DirJob(_root, 0, false, "", false, 0));
        var list = new List<FoundFile>();
        int done = 0, found = 0;

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var job = stack.Pop();
            var data = ReadClusters(Chain(job.First, job.Contiguous, job.DataLen));
            found += ParseDir(data, job, stack, visited, list);
            if (list.Count >= 300) { onBatch(list); list = new List<FoundFile>(); }
            if ((++done & 0xF) == 0)
                progress.Report((done / (double)(done + stack.Count), $"Lendo pastas… {done:N0} • {found:N0} apagados encontrados"));
        }
        if (list.Count > 0) onBatch(list);
        progress.Report((1, $"Estrutura exFAT analisada: {found:N0} arquivos apagados."));
    }

    private List<uint> Chain(uint first, bool contiguous, long dataLen)
    {
        var l = new List<uint>();
        int max = MaxDirBytes / _cs + 1;
        if (first < 2 || first > _clusterCount + 1) return l;
        if (contiguous)
        {
            long need = Math.Max(1, (dataLen + _cs - 1) / _cs);
            for (long i = 0; i < need && i < max && first + i <= _clusterCount + 1; i++) l.Add((uint)(first + i));
            return l;
        }
        uint c = first;
        while (c >= 2 && c <= _clusterCount + 1 && l.Count < max)
        {
            l.Add(c);
            uint n = _fat.Get(c);
            if (n == 0 || n >= 0xFFFFFFF7) break;
            c = n;
        }
        return l;
    }

    private byte[] ReadClusters(List<uint> chain)
    {
        var res = new byte[(long)chain.Count * _cs];
        for (int i = 0; i < chain.Count; i++) _d.Read(ClusterOff(chain[i]), res, i * _cs, _cs);
        return res;
    }

    private int ParseDir(byte[] data, DirJob job, Stack<DirJob> stack, HashSet<uint> visited, List<FoundFile> list)
    {
        int found = 0;
        int i = 0;
        while (i + 32 <= data.Length)
        {
            byte t = data[i];
            if (t == 0) break;
            if ((t & 0x7F) != 0x05) { i += 32; continue; }          // 0x85 (em uso) ou 0x05 (apagado)

            int sc = data[i + 1];
            if (sc < 2 || i + 32 * (1 + sc) > data.Length) { i += 32; continue; }
            int e = i + 32;
            if ((data[e] & 0x7F) != 0x40) { i += 32; continue; }   // precisa ter a entrada "stream extension"

            ushort attr = BitConverter.ToUInt16(data, i + 4);
            uint ts = BitConverter.ToUInt32(data, i + 12);
            bool noChain = (data[e + 1] & 2) != 0;
            int nameLen = data[e + 3];
            uint first = BitConverter.ToUInt32(data, e + 20);
            long dlen = BitConverter.ToInt64(data, e + 24);

            var sb = new StringBuilder();
            for (int k = 2; k <= sc; k++)
            {
                int ne = i + 32 * k;
                if ((data[ne] & 0x7F) != 0x41) break;
                for (int j = 0; j < 15 && sb.Length < nameLen; j++)
                    sb.Append((char)BitConverter.ToUInt16(data, ne + 2 + 2 * j));
            }
            string name = sb.ToString();
            bool inUse = (t & 0x80) != 0;
            bool deleted = !inUse || job.Deleted;       // filhos de pasta apagada também estão perdidos
            bool isDir = (attr & 0x10) != 0;
            i += 32 * (1 + sc);
            if (name.Length == 0) continue;

            if (isDir)
            {
                if (first >= 2 && first <= _clusterCount + 1 && job.Depth < 40 && visited.Add(first))
                    stack.Push(new DirJob(first, dlen, noChain || deleted, Join(job.Path, name), deleted, job.Depth + 1));
                continue;
            }
            if (!deleted || dlen <= 0 || first < 2) continue;

            long need = (dlen + _cs - 1) / _cs;
            if (first - 2 + need > _clusterCount) continue;
            long used = _bitmap.Length > 0 ? BitmapUtil.CountSet(_bitmap, first - 2, need) : 0;
            int chance = (int)(100 * (need - used) / need);
            if (!noChain) chance = Math.Min(chance, 60);   // sem "NoFatChain" pode ter sido fragmentado

            long off = ClusterOff(first);
            KnownStarts.Add(off);
            list.Add(new FoundFile
            {
                Name = name, Folder = job.Path, Size = dlen, Modified = DosTime.From(ts), Chance = chance,
                Origin = "Diretório exFAT – nome original",
                Extents = new List<Extent> { new(off, dlen) }
            });
            found++;
        }
        return found;
    }

    private static string Join(string a, string b) => a.Length == 0 ? b : a + "\\" + b;
}

// =====================================================================================
//  FAT32  – nomes longos (LFN) são preservados; nomes curtos perdem o 1º caractere
// =====================================================================================
public sealed class Fat32Scanner : IVolumeScanner
{
    private readonly DiskReader _d;
    private readonly int _cs;
    private readonly long _fatOff, _fatLen, _dataStart, _clusters;
    private readonly uint _root;
    private readonly FatTable _fat;

    public string FsName => "FAT32";
    public int AlignSize => _cs;
    public HashSet<long> KnownStarts { get; } = new();

    public Fat32Scanner(DiskReader d, byte[] b)
    {
        _d = d;
        int bps = BitConverter.ToUInt16(b, 0x0B), spc = b[0x0D];
        int reserved = BitConverter.ToUInt16(b, 0x0E), nfats = b[0x10];
        long fatsz = BitConverter.ToUInt32(b, 0x24);
        long total = BitConverter.ToUInt32(b, 0x20);
        if (total == 0) total = BitConverter.ToUInt16(b, 0x13);
        _root = BitConverter.ToUInt32(b, 0x2C);
        if (bps < 512 || spc <= 0 || fatsz == 0 || nfats == 0 || _root < 2) throw new InvalidDataException("Setor de boot FAT32 inválido.");
        _cs = bps * spc;
        _fatOff = (long)reserved * bps;
        _fatLen = fatsz * bps;
        long dataSectors = reserved + nfats * fatsz;
        _dataStart = dataSectors * bps;
        _clusters = (total - dataSectors) / spc;
        _fat = new FatTable(d, _fatOff, _fatLen, 0x0FFFFFFF);
    }

    private long ClusterOff(long c) => _dataStart + (c - 2) * _cs;

    public List<(long start, long length)> FreeRanges()
    {
        var res = new List<(long, long)>();
        var buf = new byte[1 << 20];
        long runStart = -1;
        for (long c0 = 2; c0 < _clusters + 2;)
        {
            long entries = Math.Min(buf.Length / 4, _clusters + 2 - c0);
            int got = _d.Read(_fatOff + c0 * 4, buf, 0, (int)(entries * 4));
            int ge = got / 4;
            if (ge <= 0) break;
            for (int i = 0; i < ge; i++)
            {
                bool free = (BitConverter.ToUInt32(buf, i * 4) & 0x0FFFFFFF) == 0;
                long c = c0 + i;
                if (free) { if (runStart < 0) runStart = c; }
                else if (runStart >= 0) { res.Add((ClusterOff(runStart), (c - runStart) * _cs)); runStart = -1; }
            }
            c0 += ge;
        }
        if (runStart >= 0) res.Add((ClusterOff(runStart), (_clusters + 2 - runStart) * _cs));
        return res;
    }

    public void Scan(IProgress<(double pct, string msg)> progress, CancellationToken ct, Action<IList<FoundFile>> onBatch)
    {
        progress.Report((0, "Lendo estruturas do FAT32…"));
        var stack = new Stack<DirJob>();
        var visited = new HashSet<uint> { _root };
        stack.Push(new DirJob(_root, 0, false, "", false, 0));
        var list = new List<FoundFile>();
        int done = 0, found = 0;

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var job = stack.Pop();
            var data = ReadDir(job);
            if (data.Length == 0) continue;
            // pasta apagada só é considerada se ainda começa com "." (indício de que não foi sobrescrita)
            if (job.Deleted && job.Depth > 0 && !(data[0] == (byte)'.' && (data[11] & 0x10) != 0)) continue;
            found += ParseDir(data, job, stack, visited, list);
            if (list.Count >= 300) { onBatch(list); list = new List<FoundFile>(); }
            if ((++done & 0xF) == 0)
                progress.Report((done / (double)(done + stack.Count), $"Lendo pastas… {done:N0} • {found:N0} apagados encontrados"));
        }
        if (list.Count > 0) onBatch(list);
        progress.Report((1, $"Estrutura FAT32 analisada: {found:N0} arquivos apagados."));
    }

    private byte[] ReadDir(DirJob job)
    {
        var ms = new MemoryStream();
        var buf = new byte[_cs];
        if (!job.Contiguous)
        {
            uint c = job.First;
            for (int n = 0; c >= 2 && c < _clusters + 2 && n < 65536; n++)
            {
                _d.Read(ClusterOff(c), buf, 0, _cs);
                ms.Write(buf, 0, _cs);
                uint nx = _fat.Get(c);
                if (nx < 2 || nx >= 0x0FFFFFF7) break;
                c = nx;
            }
        }
        else
        {
            for (int n = 0; n < 64 && job.First + n < _clusters + 2; n++)
            {
                _d.Read(ClusterOff(job.First + n), buf, 0, _cs);
                ms.Write(buf, 0, _cs);
                bool end = false;
                for (int i = 0; i + 32 <= _cs; i += 32) if (buf[i] == 0) { end = true; break; }
                if (end) break;
            }
        }
        return ms.ToArray();
    }

    private int ParseDir(byte[] data, DirJob job, Stack<DirJob> stack, HashSet<uint> visited, List<FoundFile> list)
    {
        int found = 0;
        var lfn = new List<int>();
        for (int i = 0; i + 32 <= data.Length; i += 32)
        {
            byte b0 = data[i];
            if (b0 == 0x00) break;
            byte attr = data[i + 11];
            if ((attr & 0x3F) == 0x0F) { lfn.Add(i); continue; }          // entrada de nome longo
            if ((attr & 0x08) != 0) { lfn.Clear(); continue; }            // rótulo do volume

            bool delEntry = b0 == 0xE5;
            string name = BuildName(data, i, lfn);
            lfn.Clear();
            if (name == "." || name == "..") continue;

            bool isDir = (attr & 0x10) != 0;
            uint first = ((uint)BitConverter.ToUInt16(data, i + 0x14) << 16) | BitConverter.ToUInt16(data, i + 0x1A);
            uint size = BitConverter.ToUInt32(data, i + 0x1C);
            bool deleted = delEntry || job.Deleted;
            string path = job.Path.Length == 0 ? "" : job.Path;

            if (isDir)
            {
                if (first >= 2 && first < _clusters + 2 && job.Depth < 40 && visited.Add(first))
                    stack.Push(new DirJob(first, 0, deleted, path.Length == 0 ? name : path + "\\" + name, deleted, job.Depth + 1));
                continue;
            }
            if (!deleted || size == 0 || first < 2) continue;

            long need = (size + _cs - 1) / _cs;
            if (first - 2 + need > _clusters) continue;
            long free = 0;
            for (long k = 0; k < need; k++) if (_fat.Get((uint)(first + k)) == 0) free++;
            // a cadeia FAT é apagada ao excluir: assume-se arquivo contíguo (pode falhar se estava fragmentado)
            int chance = Math.Min((int)(100 * free / need), 85);

            long off = ClusterOff(first);
            KnownStarts.Add(off);
            uint ts = ((uint)BitConverter.ToUInt16(data, i + 0x18) << 16) | BitConverter.ToUInt16(data, i + 0x16);
            list.Add(new FoundFile
            {
                Name = name, Folder = path, Size = size, Modified = DosTime.From(ts), Chance = chance,
                Origin = "Diretório FAT32 – nome original",
                Extents = new List<Extent> { new(off, size) }
            });
            found++;
        }
        return found;
    }

    private static string BuildName(byte[] data, int i, List<int> lfn)
    {
        if (lfn.Count > 0)
        {
            var sb = new StringBuilder();
            for (int k = lfn.Count - 1; k >= 0; k--)
            {
                int o = lfn[k];
                Append(sb, data, o + 1, 5);
                Append(sb, data, o + 14, 6);
                Append(sb, data, o + 28, 2);
            }
            string s = sb.ToString();
            int z = s.IndexOf('\0');
            if (z >= 0) s = s.Substring(0, z);
            s = s.Replace("\uFFFF", "");
            if (s.Length > 0) return s;
        }
        string n = Encoding.Latin1.GetString(data, i, 8).TrimEnd(' ');
        string e = Encoding.Latin1.GetString(data, i + 8, 3).TrimEnd(' ');
        if (data[i] == 0xE5) n = "_" + n.Substring(Math.Min(1, n.Length));   // 1º caractere foi perdido na exclusão
        byte nt = data[i + 12];
        if ((nt & 0x08) != 0) n = n.ToLowerInvariant();
        if ((nt & 0x10) != 0) e = e.ToLowerInvariant();
        return e.Length > 0 ? n + "." + e : n;
    }

    private static void Append(StringBuilder sb, byte[] d, int off, int count)
    {
        for (int j = 0; j < count; j++) sb.Append((char)BitConverter.ToUInt16(d, off + 2 * j));
    }
}
