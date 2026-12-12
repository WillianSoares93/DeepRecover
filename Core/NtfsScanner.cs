using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text;

namespace DeepRecover.Core;

/// <summary>
/// Varredura profunda da MFT do NTFS: encontra TODOS os registros marcados como apagados,
/// reconstrói o caminho original das pastas (inclusive pastas apagadas) e estima a chance
/// de recuperação consultando o $Bitmap (clusters já reutilizados = dados sobrescritos).
/// </summary>
public sealed class NtfsScanner : IVolumeScanner
{
    private sealed class Rec
    {
        public uint Num; public ushort Seq; public bool InUse, IsDir;
        public string Name; public uint Parent; public ushort ParentSeq;
        public DateTime? Modified;
        public bool HasData, Unsupported;
        public long Size;
        public byte[] Resident;
        public List<(long lcn, long len)> Runs;
    }

    private readonly DiskReader _d;
    private readonly int _bps, _cs, _rs;
    private readonly long _totalClusters, _mftOffset;
    private List<(long lcn, long len)> _mftRuns = new();
    private long _mftSize;
    private byte[] _bitmap = Array.Empty<byte>();

    public string FsName => "NTFS";
    public int AlignSize => _cs;
    public HashSet<long> KnownStarts { get; } = new();

    public NtfsScanner(DiskReader d, byte[] boot)
    {
        _d = d;
        _bps = BitConverter.ToUInt16(boot, 0x0B);
        int spc = boot[0x0D];
        if (spc > 0x80) spc = 1 << (256 - spc);
        if (_bps < 512 || _bps > 4096 || spc <= 0) throw new InvalidDataException("Setor de boot NTFS inválido.");
        _cs = _bps * spc;
        _totalClusters = BitConverter.ToInt64(boot, 0x28) / spc;
        _mftOffset = BitConverter.ToInt64(boot, 0x30) * _cs;
        sbyte c = (sbyte)boot[0x40];
        _rs = c > 0 ? c * _cs : 1 << -c;
        if (_rs < 512 || _rs > 65536) throw new InvalidDataException("Tamanho de registro MFT inválido.");
    }

    // ------------------------------------------------------------------ varredura

    public void Scan(IProgress<(double pct, string msg)> progress, CancellationToken ct, Action<IList<FoundFile>> onBatch)
    {
        progress.Report((0, "Lendo estruturas do NTFS…"));
        LoadMeta();

        long totalRecs = _mftSize / _rs;
        var dirs = new Dictionary<uint, Rec>();
        var deleted = new List<Rec>();
        var buf = new byte[(4 << 20) / _rs * _rs];
        long recNo = 0;

        foreach (var (lcn, len) in _mftRuns)
        {
            long bytes = len * _cs;
            if (lcn < 0) { recNo += bytes / _rs; continue; }

            for (long off = 0; off < bytes && recNo < totalRecs;)
            {
                ct.ThrowIfCancellationRequested();
                int n = (int)Math.Min(buf.Length, bytes - off);
                n -= n % _rs;
                if (n <= 0) break;
                int got = _d.Read(lcn * _cs + off, buf, 0, n);
                int recs = got / _rs;

                for (int i = 0; i < recs && recNo + i < totalRecs; i++)
                {
                    int o = i * _rs;
                    if (buf[o] != 'F') continue;
                    ushort fl = BitConverter.ToUInt16(buf, o + 0x16);
                    if ((fl & 1) != 0 && (fl & 2) == 0) continue;   // arquivo em uso: irrelevante
                    if (!Fixup(buf, o)) continue;
                    var r = Parse(buf, o, (uint)(recNo + i), false);
                    if (r == null) continue;
                    if (r.IsDir) { dirs[r.Num] = r; continue; }
                    if (r.InUse || !r.HasData || r.Unsupported || r.Name == null ||
                        r.Name.StartsWith('$') || r.Size <= 0) continue;
                    deleted.Add(r);
                }

                recNo += n / _rs;
                off += n;
                progress.Report((Math.Min(0.8, (double)recNo / Math.Max(1, totalRecs) * 0.8),
                    $"Lendo a tabela MFT… {recNo:N0} de {totalRecs:N0} registros • {deleted.Count:N0} apagados"));
            }
        }

        // Fase 2: reconstruir caminhos e montar resultados
        var cache = new Dictionary<uint, string>();
        var list = new List<FoundFile>();
        int k = 0;
        foreach (var r in deleted)
        {
            ct.ThrowIfCancellationRequested();
            string folder = PathOf(r.Parent, r.ParentSeq, dirs, cache, 0);
            var ff = ToFound(r, folder);
            if (ff != null)
            {
                list.Add(ff);
                if (list.Count >= 500) { onBatch(list); list = new List<FoundFile>(); }
            }
            if ((++k & 0x3FF) == 0)
                progress.Report((0.8 + 0.2 * k / deleted.Count, $"Reconstruindo pastas originais… {k:N0}/{deleted.Count:N0}"));
        }
        if (list.Count > 0) onBatch(list);
        progress.Report((1, $"Tabela de arquivos analisada: {deleted.Count:N0} registros apagados."));
    }

    public List<(long start, long length)> FreeRanges() =>
        BitmapUtil.FreeRuns(_bitmap, _totalClusters, _cs, 0);

    // ------------------------------------------------------------------ metadados

    private void LoadMeta()
    {
        var buf = _d.ReadBytes(_mftOffset, _rs);
        if (buf.Length < _rs || !Fixup(buf, 0)) throw new InvalidDataException("Não foi possível ler o $MFT.");
        var r0 = Parse(buf, 0, 0, true);
        if (r0?.Runs == null || r0.Runs.Count == 0) throw new InvalidDataException("$MFT sem lista de extents.");
        _mftRuns = r0.Runs;
        _mftSize = r0.Size;

        var r6 = ReadRecord(6);
        if (r6 != null)
        {
            if (r6.Resident != null) _bitmap = r6.Resident;
            else if (r6.Runs != null && r6.Size > 0 && r6.Size < (1L << 31)) _bitmap = ReadRuns(r6.Runs, r6.Size);
        }
        if (_bitmap.Length == 0) throw new InvalidDataException("Não foi possível ler o $Bitmap do volume.");
    }

    private long MapMft(long byteInMft)
    {
        long rem = byteInMft;
        foreach (var (lcn, len) in _mftRuns)
        {
            long rb = len * _cs;
            if (rem < rb) return lcn < 0 ? -1 : lcn * _cs + rem;
            rem -= rb;
        }
        return -1;
    }

    private Rec ReadRecord(long n)
    {
        long pos = MapMft(n * _rs);
        if (pos < 0) return null;
        var b = _d.ReadBytes(pos, _rs);
        if (b.Length < _rs || !Fixup(b, 0)) return null;
        return Parse(b, 0, (uint)n, true);
    }

    private byte[] ReadRuns(List<(long lcn, long len)> runs, long size)
    {
        var res = new byte[size];
        long pos = 0;
        foreach (var (lcn, len) in runs)
        {
            long take = Math.Min(len * _cs, size - pos);
            if (take <= 0) break;
            if (lcn >= 0)
            {
                long done = 0;
                while (done < take)
                {
                    int n = (int)Math.Min(16 << 20, take - done);
                    int got = _d.Read(lcn * _cs + done, res, (int)(pos + done), n);
                    if (got <= 0) break;
                    done += got;
                }
            }
            pos += take;
        }
        return res;
    }

    // ------------------------------------------------------------------ parsing

    private bool Fixup(byte[] b, int off)
    {
        if (b.Length < off + _rs) return false;
        if (b[off] != 'F' || b[off + 1] != 'I' || b[off + 2] != 'L' || b[off + 3] != 'E') return false;
        int uo = BitConverter.ToUInt16(b, off + 4), uc = BitConverter.ToUInt16(b, off + 6);
        if (uc < 2 || uo + uc * 2 > _rs) return false;
        int blocks = _rs / 512;
        for (int i = 1; i < uc && i <= blocks; i++)
        {
            int pe = off + i * 512 - 2;
            if (b[pe] != b[off + uo] || b[pe + 1] != b[off + uo + 1]) return false; // registro "rasgado"
            b[pe] = b[off + uo + i * 2];
            b[pe + 1] = b[off + uo + i * 2 + 1];
        }
        return true;
    }

    private Rec Parse(byte[] b, int off, uint num, bool full)
    {
        try
        {
            ushort flags = BitConverter.ToUInt16(b, off + 0x16);
            bool inUse = (flags & 1) != 0, isDir = (flags & 2) != 0;
            if (!full && inUse && !isDir) return null;
            if ((BitConverter.ToInt64(b, off + 0x20) & 0xFFFFFFFFFFFFL) != 0) return null; // registro de extensão

            var r = new Rec { Num = num, Seq = BitConverter.ToUInt16(b, off + 0x10), InUse = inUse, IsDir = isDir };
            int end = off + Math.Min(_rs, (int)BitConverter.ToUInt32(b, off + 0x18));
            int p = off + BitConverter.ToUInt16(b, off + 0x14);
            int bestRank = 0;

            while (p + 16 <= end)
            {
                uint type = BitConverter.ToUInt32(b, p);
                if (type == 0xFFFFFFFF) break;
                int len = (int)BitConverter.ToUInt32(b, p + 4);
                if (len < 16 || p + len > off + _rs) break;
                bool nonRes = b[p + 8] != 0;
                int nameLen = b[p + 9];
                ushort aflags = BitConverter.ToUInt16(b, p + 0x0C);

                if (type == 0x10 && !nonRes)
                {
                    int co = p + BitConverter.ToUInt16(b, p + 0x14);
                    r.Modified = FromFt(BitConverter.ToInt64(b, co + 8));
                }
                else if (type == 0x30 && !nonRes)
                {
                    int co = p + BitConverter.ToUInt16(b, p + 0x14);
                    int nl = b[co + 0x40];
                    byte ns = b[co + 0x41];
                    int rank = (ns == 1 || ns == 3) ? 3 : ns == 0 ? 2 : 1;   // prefere nome Win32 ao nome DOS 8.3
                    if (rank > bestRank)
                    {
                        bestRank = rank;
                        r.Name = Encoding.Unicode.GetString(b, co + 0x42, nl * 2);
                        long pr = BitConverter.ToInt64(b, co);
                        r.Parent = (uint)(pr & 0xFFFFFFFF);
                        r.ParentSeq = (ushort)((pr >> 48) & 0xFFFF);
                    }
                }
                else if (type == 0x80 && nameLen == 0)
                {
                    if (!nonRes)
                    {
                        int cl = (int)BitConverter.ToUInt32(b, p + 0x10);
                        int co = p + BitConverter.ToUInt16(b, p + 0x14);
                        if (cl >= 0 && co + cl <= p + len)
                        {
                            r.Resident = new byte[cl];
                            Buffer.BlockCopy(b, co, r.Resident, 0, cl);
                            r.Size = cl; r.HasData = true;
                        }
                    }
                    else if (BitConverter.ToInt64(b, p + 0x10) == 0)
                    {
                        r.Size = BitConverter.ToInt64(b, p + 0x30);
                        r.Runs = ParseRuns(b, p + BitConverter.ToUInt16(b, p + 0x20), p + len);
                        r.HasData = true;
                        if ((aflags & 0x0001) != 0 || (aflags & 0x4000) != 0) r.Unsupported = true; // comprimido / EFS
                    }
                }
                p += len;
            }
            return r;
        }
        catch (Exception) { return null; }
    }

    private static List<(long lcn, long len)> ParseRuns(byte[] a, int pos, int end)
    {
        var list = new List<(long, long)>();
        long lcn = 0;
        while (pos < end && a[pos] != 0)
        {
            int lenSz = a[pos] & 0xF, offSz = a[pos] >> 4;
            pos++;
            if (lenSz == 0 || lenSz > 8 || offSz > 8 || pos + lenSz + offSz > end) break;
            long len = 0;
            for (int i = 0; i < lenSz; i++) len |= (long)a[pos + i] << (8 * i);
            pos += lenSz;
            if (offSz == 0) list.Add((-1, len));
            else
            {
                long delta = 0;
                for (int i = 0; i < offSz; i++) delta |= (long)a[pos + i] << (8 * i);
                if ((a[pos + offSz - 1] & 0x80) != 0 && offSz < 8) delta |= -1L << (8 * offSz);
                pos += offSz;
                lcn += delta;
                list.Add((lcn, len));
            }
        }
        return list;
    }

    private static DateTime? FromFt(long ft)
    {
        if (ft <= 0 || ft > 2650467743990000000L) return null;
        try { return DateTime.FromFileTimeUtc(ft).ToLocalTime(); } catch { return null; }
    }

    // ------------------------------------------------------------------ caminhos e resultado

    private static string PathOf(uint dir, ushort refSeq, Dictionary<uint, Rec> dirs, Dictionary<uint, string> cache, int depth)
    {
        if (dir == 5) return "";
        if (depth > 64 || !dirs.TryGetValue(dir, out var r)) return "[Pasta_perdida]";

        // O número de sequência confirma que o registro ainda é a mesma pasta (não foi reaproveitado)
        int diff = r.Seq - refSeq;
        bool ok = r.InUse ? diff == 0 : (diff == 0 || diff == 1);
        if (!ok) return "[Pasta_perdida]";

        if (cache.TryGetValue(dir, out var c)) return c;
        string parent = r.Num == 5 ? "" : PathOf(r.Parent, r.ParentSeq, dirs, cache, depth + 1);
        string name = r.Name ?? "_";
        string full = parent.Length == 0 ? name : parent + "\\" + name;
        cache[dir] = full;
        return full;
    }

    private FoundFile ToFound(Rec r, string folder)
    {
        var f = new FoundFile
        {
            Name = r.Name, Folder = folder, Size = r.Size, Modified = r.Modified,
            Origin = "Tabela de arquivos (MFT) – nome original"
        };
        if (r.Resident != null) { f.Resident = r.Resident; f.Chance = 100; return f; }
        if (r.Runs == null || r.Runs.Count == 0) return null;

        long totalC = 0, allocC = 0;
        var ext = new List<Extent>();
        foreach (var (lcn, len) in r.Runs)
        {
            if (lcn < 0) { ext.Add(new Extent(-1, len * _cs)); continue; }
            if (len <= 0 || lcn + len > _totalClusters) return null;
            totalC += len;
            allocC += BitmapUtil.CountSet(_bitmap, lcn, len);
            ext.Add(new Extent(lcn * _cs, len * _cs));
        }
        if (totalC == 0) return null;
        f.Extents = ext;
        f.Chance = (int)(100 * (totalC - allocC) / totalC);
        foreach (var e in ext) if (e.Offset >= 0) { KnownStarts.Add(e.Offset); break; }
        return f;
    }
}
