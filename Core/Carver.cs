using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text;

namespace DeepRecover.Core;

/// <summary>Janela de leitura byte a byte sobre o disco, limitada a [Start, Limit).</summary>
internal sealed class ByteWindow
{
    private readonly DiskReader _d;
    private readonly byte[] _c = new byte[1 << 20];
    private long _cs = -1;
    private int _cl;

    public long Start, Limit;
    public int Align;

    public ByteWindow(DiskReader d, int align) { _d = d; Align = align; }
    public void Reset(long start, long limit) { Start = start; Limit = limit; }

    public int B(long a)
    {
        if (a < Start || a >= Limit) return -1;
        if (_cs < 0 || a < _cs || a >= _cs + _cl)
        {
            _cs = a & ~4095L;
            _cl = _d.Read(_cs, _c, 0, _c.Length);
            if (_cl <= 0 || a >= _cs + _cl) { _cs = -1; return -1; }
        }
        return _c[a - _cs];
    }

    public long LE16(long a) { int x = B(a), y = B(a + 1); return (x | y) < 0 ? -1 : x | (y << 8); }
    public long BE16(long a) { int x = B(a), y = B(a + 1); return (x | y) < 0 ? -1 : (x << 8) | y; }
    public long LE32(long a) { long x = LE16(a), y = LE16(a + 2); return (x | y) < 0 ? -1 : x | (y << 16); }
    public long BE32(long a) { long x = BE16(a), y = BE16(a + 2); return (x | y) < 0 ? -1 : (x << 16) | y; }
    public long LE64(long a) { long x = LE32(a), y = LE32(a + 4); return (x | y) < 0 ? -1 : x | (y << 32); }

    public bool Match(long a, byte[] s)
    {
        for (int i = 0; i < s.Length; i++) if (B(a + i) != s[i]) return false;
        return true;
    }
}

/// <summary>
/// Varredura por assinatura ("file carving") no espaço livre do volume.
/// Para cada formato o tamanho real do arquivo é calculado lendo a estrutura interna
/// (segmentos JPEG, chunks PNG, caixas MP4, diretório central ZIP...), e não apenas procurando um rodapé.
/// Arquivos encontrados assim NÃO têm nome/pasta originais (esses dados só existem na tabela de arquivos).
/// </summary>
public sealed class Carver
{
    private sealed record Sig(string Ext, byte[] Magic, int MagicOff, long Min, long Max,
                              Func<ByteWindow, (long len, string ext)> Measure);

    private static byte[] A(string s) => Encoding.Latin1.GetBytes(s);

    private static readonly Sig[] Sigs =
    {
        new("jpg",  new byte[] { 0xFF, 0xD8, 0xFF }, 0, 4096, 300L << 20, Jpeg),
        new("png",  new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 512, 300L << 20, Png),
        new("gif",  A("GIF8"), 0, 512, 300L << 20, Gif),
        new("pdf",  A("%PDF-"), 0, 1024, 2000L << 20, Pdf),
        new("zip",  new byte[] { 0x50, 0x4B, 0x03, 0x04 }, 0, 100, 2000L << 20, Zip),
        new("7z",   new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }, 0, 64, 4000L << 20, SevenZip),
        new("mp4",  A("ftyp"), 4, 8192, 16000L << 20, Mp4),
        new("bmp",  A("BM"), 0, 4096, 300L << 20, Bmp),
        new("wav",  A("RIFF"), 0, 4096, 4000L << 20, Riff),
        new("sqlite", A("SQLite format 3\0"), 0, 4096, 4000L << 20, Sqlite),
    };

    private static Sig MatchSig(byte[] buf, int off, int got)
    {
        foreach (var s in Sigs)
        {
            int o = off + s.MagicOff;
            if (o + s.Magic.Length > got) continue;
            bool ok = true;
            for (int k = 0; k < s.Magic.Length; k++) if (buf[o + k] != s.Magic[k]) { ok = false; break; }
            if (ok) return s;
        }
        return null;
    }

    private static bool LooksLikeHeader(ByteWindow w, long pos)
    {
        foreach (var s in Sigs) if (w.Match(pos + s.MagicOff, s.Magic)) return true;
        return false;
    }

    // ------------------------------------------------------------------ laço principal

    public void Run(IVolumeScanner vol, DiskReader d, IProgress<(double pct, string msg)> progress,
                    CancellationToken ct, Action<IList<FoundFile>> onBatch)
    {
        var ranges = vol.FreeRanges();
        long total = 0;
        foreach (var r in ranges) total += r.length;
        if (total <= 0) { progress.Report((1, "Sem espaço livre para varrer.")); return; }

        int align = Math.Max(512, vol.AlignSize);
        var buf = new byte[8 << 20];
        var win = new ByteWindow(d, align);
        var batch = new List<FoundFile>();
        int found = 0;
        long done = 0, lastReport = 0;

        foreach (var (rs, rl) in ranges)
        {
            long end = rs + rl, pos = rs;
            while (pos < end)
            {
                ct.ThrowIfCancellationRequested();
                int got = d.Read(pos, buf, 0, (int)Math.Min(buf.Length, end - pos));
                if (got <= 0) break;
                bool last = pos + got >= end;
                int off = 0;
                long jump = -1;

                for (; off < got; off += align)
                {
                    if (!last && off + 64 > got) break;      // deixa o final do buffer para a próxima leitura
                    var sig = MatchSig(buf, off, got);
                    if (sig == null) continue;
                    long abs = pos + off;
                    if (vol.KnownStarts.Contains(abs)) continue;

                    win.Reset(abs, end);
                    (long len, string ext) res;
                    try { res = sig.Measure(win); } catch { continue; }
                    if (res.len < sig.Min || res.len > sig.Max || abs + res.len > end) continue;

                    string e = res.ext ?? sig.Ext;
                    batch.Add(new FoundFile
                    {
                        Name = $"arquivo_{++found:000000}.{e}",
                        Folder = "_Sem_nome_original\\" + e.ToUpperInvariant(),
                        Size = res.len,
                        Chance = 85,
                        Origin = "Assinatura (nome original não existe mais)",
                        Extents = new List<Extent> { new(abs, res.len) }
                    });
                    if (batch.Count >= 100) { onBatch(batch); batch = new List<FoundFile>(); }
                    jump = abs + ((res.len + align - 1) / align) * align;
                    break;
                }

                long newPos = jump >= 0 ? jump : pos + off;
                if (newPos <= pos) newPos = pos + got;
                done += Math.Min(newPos, end) - pos;
                pos = newPos;

                if (done - lastReport > (64L << 20))
                {
                    lastReport = done;
                    progress.Report(((double)done / total,
                        $"Varredura profunda por assinatura… {FoundFile.FormatSize(done)} de {FoundFile.FormatSize(total)} • {found:N0} arquivos"));
                }
            }
        }
        if (batch.Count > 0) onBatch(batch);
        progress.Report((1, $"Varredura por assinatura concluída: {found:N0} arquivos."));
    }

    // ------------------------------------------------------------------ medidores de tamanho por formato

    private static string Four(ByteWindow w, long a)
    {
        var c = new char[4];
        for (int i = 0; i < 4; i++) { int b = w.B(a + i); if (b < 0) return null; c[i] = (char)b; }
        return new string(c);
    }

    private static (long, string) Jpeg(ByteWindow w)
    {
        long p = w.Start + 2;
        while (true)
        {
            if (w.B(p) != 0xFF) return (-1, null);
            int m = w.B(p + 1);
            if (m < 0) return (-1, null);
            if (m == 0xFF) { p++; continue; }
            if (m == 0xD9) return (p + 2 - w.Start, "jpg");
            if (m == 0x00 || m == 0x01 || (m >= 0xD0 && m <= 0xD7)) { p += 2; continue; }
            long len = w.BE16(p + 2);
            if (len < 2) return (-1, null);
            p += 2 + len;
            if (m == 0xDA)
            {   // dados comprimidos: vai até o próximo marcador "de verdade"
                while (true)
                {
                    int c = w.B(p);
                    if (c < 0) return (-1, null);
                    if (c == 0xFF)
                    {
                        int n = w.B(p + 1);
                        if (n < 0) return (-1, null);
                        if (n == 0x00 || (n >= 0xD0 && n <= 0xD7)) { p += 2; continue; }
                        if (n == 0xFF) { p++; continue; }
                        break;
                    }
                    p++;
                }
            }
        }
    }

    private static (long, string) Png(ByteWindow w)
    {
        long p = w.Start + 8;
        while (true)
        {
            long len = w.BE32(p);
            if (len < 0 || len > 0x7FFFFFFF) return (-1, null);
            string t = Four(w, p + 4);
            if (t == null) return (-1, null);
            foreach (char ch in t) if (!char.IsAsciiLetter(ch)) return (-1, null);
            p += 12 + len;
            if (w.B(p - 1) < 0) return (-1, null);
            if (t == "IEND") return (p - w.Start, "png");
        }
    }

    private static long SkipSub(ByteWindow w, long p)
    {
        while (true)
        {
            int n = w.B(p);
            if (n < 0) return -1;
            p++;
            if (n == 0) return p;
            p += n;
        }
    }

    private static (long, string) Gif(ByteWindow w)
    {
        int v = w.B(w.Start + 4), a = w.B(w.Start + 5);
        if ((v != '7' && v != '9') || a != 'a') return (-1, null);
        long p = w.Start + 6;
        int flags = w.B(p + 4);
        if (flags < 0) return (-1, null);
        p += 7;
        if ((flags & 0x80) != 0) p += 3L * (1 << ((flags & 7) + 1));
        while (true)
        {
            int b = w.B(p);
            if (b < 0) return (-1, null);
            if (b == 0x3B) return (p + 1 - w.Start, "gif");
            if (b == 0x21) { p = SkipSub(w, p + 2); if (p < 0) return (-1, null); }
            else if (b == 0x2C)
            {
                int lf = w.B(p + 9);
                if (lf < 0) return (-1, null);
                p += 10;
                if ((lf & 0x80) != 0) p += 3L * (1 << ((lf & 7) + 1));
                p = SkipSub(w, p + 1);
                if (p < 0) return (-1, null);
            }
            else return (-1, null);
        }
    }

    private static (long, string) Pdf(ByteWindow w)
    {
        long lastEof = -1;
        long cap = Math.Min(w.Limit, w.Start + (512L << 20));
        for (long p = w.Start + 5; p + 5 <= cap; p++)
        {
            if (w.B(p) != '%' || w.B(p + 1) != '%' || w.B(p + 2) != 'E' || w.B(p + 3) != 'O' || w.B(p + 4) != 'F') continue;
            long q = p + 5;
            for (int k = 0; k < 2 && (w.B(q) == 13 || w.B(q) == 10); k++) q++;
            lastEof = q;

            // O PDF termina aqui se logo depois (no próximo cluster) vem lixo zerado, outro arquivo ou fim da região
            long na = w.Start + ((q - w.Start + w.Align - 1) / w.Align) * w.Align;
            if (na >= w.Limit) return (q - w.Start, "pdf");
            bool zeros = true;
            for (int k = 0; k < 16; k++) if (w.B(na + k) != 0) { zeros = false; break; }
            if (zeros || LooksLikeHeader(w, na)) return (q - w.Start, "pdf");
        }
        return lastEof > 0 ? (lastEof - w.Start, "pdf") : (-1, null);
    }

    private static (long, string) Zip(ByteWindow w)
    {
        long max = Math.Min(w.Limit, w.Start + (1500L << 20));
        for (long p = w.Start + 30; p + 22 <= max; p++)
        {
            if (w.B(p) != 'P' || w.B(p + 1) != 'K' || w.B(p + 2) != 5 || w.B(p + 3) != 6) continue;
            long cdSize = w.LE32(p + 12), cdOff = w.LE32(p + 16), cmt = w.LE16(p + 20);
            if (cdSize < 0 || cdOff < 0 || cmt < 0) continue;
            if (w.Start + cdOff + cdSize != p) continue;            // o diretório central tem que terminar exatamente aqui
            long end = p + 22 + cmt;
            if (end > w.Limit) continue;

            string ext = "zip";
            long q = w.Start + cdOff;
            for (int n = 0; n < 60 && w.B(q) == 'P' && w.B(q + 1) == 'K' && w.B(q + 2) == 1 && w.B(q + 3) == 2; n++)
            {
                long nl = w.LE16(q + 28), el = w.LE16(q + 30), cl = w.LE16(q + 32);
                if (nl < 0 || el < 0 || cl < 0) break;
                var sb = new StringBuilder();
                for (int i = 0; i < Math.Min(nl, 40); i++) sb.Append((char)w.B(q + 46 + i));
                string name = sb.ToString();
                if (name.StartsWith("word/")) { ext = "docx"; break; }
                if (name.StartsWith("xl/")) { ext = "xlsx"; break; }
                if (name.StartsWith("ppt/")) { ext = "pptx"; break; }
                q += 46 + nl + el + cl;
            }
            return (end - w.Start, ext);
        }
        return (-1, null);
    }

    private static (long, string) SevenZip(ByteWindow w)
    {
        long off = w.LE64(w.Start + 12), size = w.LE64(w.Start + 20);
        if (off < 0 || size <= 0) return (-1, null);
        long len = 32 + off + size;
        return len <= w.Limit - w.Start ? (len, "7z") : (-1, null);
    }

    private static readonly HashSet<string> Mp4Boxes = new()
    { "ftyp", "moov", "mdat", "free", "skip", "wide", "uuid", "moof", "mfra", "sidx", "styp", "meta", "pnot", "junk" };

    private static (long, string) Mp4(ByteWindow w)
    {
        long p = w.Start;
        bool moov = false;
        int boxes = 0;
        while (boxes < 200000)
        {
            long size = w.BE32(p);
            string t = Four(w, p + 4);
            if (size < 0 || t == null || !Mp4Boxes.Contains(t)) break;
            long hdr = 8;
            if (size == 1)
            {
                long hi = w.BE32(p + 8), lo = w.BE32(p + 12);
                if (hi < 0 || lo < 0) break;
                size = (hi << 32) | lo; hdr = 16;
            }
            if (size < hdr || p + size > w.Limit) break;
            if (t == "moov") moov = true;
            p += size;
            boxes++;
        }
        if (!moov || boxes < 2) return (-1, null);
        return (p - w.Start, Four(w, w.Start + 8) == "qt  " ? "mov" : "mp4");
    }

    private static (long, string) Bmp(ByteWindow w)
    {
        long size = w.LE32(w.Start + 2), res = w.LE32(w.Start + 6), dataOff = w.LE32(w.Start + 10), dib = w.LE32(w.Start + 14);
        if (size < 54 || size > (300L << 20) || res != 0 || dataOff < 26 || dataOff >= size) return (-1, null);
        if (dib != 12 && dib != 40 && dib != 52 && dib != 56 && dib != 108 && dib != 124) return (-1, null);
        return (size, "bmp");
    }

    private static (long, string) Riff(ByteWindow w)
    {
        long size = w.LE32(w.Start + 4);
        string t = Four(w, w.Start + 8);
        if (size < 36) return (-1, null);
        if (t == "WAVE") return (size + 8, "wav");
        if (t == "AVI ") return (size + 8, "avi");
        return (-1, null);
    }

    private static (long, string) Sqlite(ByteWindow w)
    {
        long ps = w.BE16(w.Start + 16), pc = w.BE32(w.Start + 28);
        if (ps == 1) ps = 65536;
        if (ps < 512 || ps > 65536 || (ps & (ps - 1)) != 0 || pc <= 0) return (-1, null);
        if (w.B(w.Start + 21) != 64 || w.B(w.Start + 22) != 32 || w.B(w.Start + 23) != 32) return (-1, null);
        return (ps * pc, "sqlite");
    }
}
