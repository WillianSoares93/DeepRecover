using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO.Compression;
using System.Text;
using System.Windows.Media.Imaging;

namespace DeepRecover.Core;

public enum Health { Ok, Repaired, Corrupt, Unchecked }

internal static class Crc
{
    private static readonly uint[] T = Make();
    private static uint[] Make()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }
    public static uint Update(uint crc, byte[] b, int off, int n)
    {
        for (int i = 0; i < n; i++) crc = T[(crc ^ b[off + i]) & 0xFF] ^ (crc >> 8);
        return crc;
    }
    public static uint Of(byte[] b, int off, int n) => ~Update(0xFFFFFFFF, b, off, n);
}

/// <summary>
/// Verifica a integridade de cada arquivo recuperado e tenta reparar automaticamente os formatos suportados
/// (JPEG, PNG, GIF, PDF, ZIP/DOCX/XLSX/PPTX). O arquivo original (antes do reparo) é mantido como ".original".
/// </summary>
public static class Integrity
{
    public static (Health h, string note) CheckAndRepair(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length == 0) return (Health.Corrupt, "Arquivo vazio");
            if (IsBlank(path)) return (Health.Corrupt, "Conteúdo zerado (provável TRIM do SSD ou área sobrescrita)");

            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".jpg": case ".jpeg": return Jpeg(path);
                case ".png": return Png(path);
                case ".gif": return Gif(path);
                case ".pdf": return Pdf(path);
                case ".zip": case ".docx": case ".xlsx": case ".pptx": case ".odt": case ".ods": case ".odp": return Zip(path);
                case ".mp4": case ".mov": case ".m4v": case ".m4a": return Mp4(path);
                default: return (Health.Unchecked, "");
            }
        }
        catch (Exception ex) { return (Health.Corrupt, ex.Message); }
    }

    private static bool IsBlank(string path)
    {
        using var fs = File.OpenRead(path);
        var b = new byte[(int)Math.Min(65536, fs.Length)];
        int n = fs.Read(b, 0, b.Length);
        for (int i = 0; i < n; i++) if (b[i] != 0) return false;
        return true;
    }

    private static void Replace(string path, string fixedPath)
    {
        File.Copy(path, path + ".original", true);
        File.Move(fixedPath, path, true);
    }

    private static bool Decodes(string p)
    {
        try
        {
            using var fs = File.OpenRead(p);
            var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return dec.Frames.Count > 0 && dec.Frames[0].PixelWidth > 0;
        }
        catch { return false; }
    }

    // ---------------------------------------------------------------- JPEG
    private static (Health, string) Jpeg(string path)
    {
        var d = File.ReadAllBytes(path);
        if (d.Length < 4 || d[0] != 0xFF || d[1] != 0xD8) return (Health.Corrupt, "Cabeçalho JPEG inválido");
        int end = d.Length;
        while (end > 2 && d[end - 1] == 0) end--;
        bool eoi = end >= 2 && d[end - 2] == 0xFF && d[end - 1] == 0xD9;

        if (eoi) return Decodes(path) ? (Health.Ok, "") : (Health.Corrupt, "Imagem não decodifica (dados danificados)");

        var fx = new byte[end + 2];
        Buffer.BlockCopy(d, 0, fx, 0, end);
        fx[end] = 0xFF; fx[end + 1] = 0xD9;
        string tmp = path + ".fix";
        File.WriteAllBytes(tmp, fx);
        if (Decodes(tmp)) { Replace(path, tmp); return (Health.Repaired, "Fim do JPEG reconstruído; a imagem pode estar cortada na parte de baixo"); }
        File.Delete(tmp);
        return (Health.Corrupt, "JPEG truncado e não decodificável");
    }

    // ---------------------------------------------------------------- PNG
    private static uint BE32(byte[] d, int p) => (uint)(d[p] << 24 | d[p + 1] << 16 | d[p + 2] << 8 | d[p + 3]);

    private static void WriteChunk(Stream ms, string type, byte[] src, int off, int len)
    {
        var body = new byte[4 + len];
        Encoding.ASCII.GetBytes(type, 0, 4, body, 0);
        Buffer.BlockCopy(src, off, body, 4, len);
        uint crc = Crc.Of(body, 0, body.Length);
        void W32(uint v) { ms.WriteByte((byte)(v >> 24)); ms.WriteByte((byte)(v >> 16)); ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
        W32((uint)len);
        ms.Write(body, 0, body.Length);
        W32(crc);
    }

    private static (Health, string) Png(string path)
    {
        var d = File.ReadAllBytes(path);
        byte[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        if (d.Length < 33 || !d.AsSpan(0, 8).SequenceEqual(sig)) return (Health.Corrupt, "Cabeçalho PNG inválido");

        var ms = new MemoryStream();
        ms.Write(sig, 0, 8);
        int p = 8;
        bool sawIend = false, changed = false;
        while (p + 12 <= d.Length)
        {
            uint len = BE32(d, p);
            string type = Encoding.ASCII.GetString(d, p + 4, 4);
            bool okType = true;
            foreach (char c in type) if (!char.IsAsciiLetter(c)) okType = false;
            if (!okType || len > 0x7FFFFFFF) { changed = true; break; }

            long chunkEnd = (long)p + 12 + len;
            if (chunkEnd > d.Length)
            {   // chunk truncado: aproveita o que existe de IDAT
                if (type == "IDAT") { int dl = d.Length - (p + 8); if (dl > 0) WriteChunk(ms, "IDAT", d, p + 8, dl); }
                changed = true;
                break;
            }
            uint crc = BE32(d, (int)chunkEnd - 4);
            if (crc != Crc.Of(d, p + 4, 4 + (int)len)) changed = true;
            WriteChunk(ms, type, d, p + 8, (int)len);   // regrava com CRC correto
            p = (int)chunkEnd;
            if (type == "IEND") { sawIend = true; break; }
        }
        if (!sawIend) { WriteChunk(ms, "IEND", d, 0, 0); changed = true; }

        if (!changed) return Decodes(path) ? (Health.Ok, "") : (Health.Corrupt, "PNG não decodifica (dados danificados)");

        string tmp = path + ".fix";
        File.WriteAllBytes(tmp, ms.ToArray());
        if (Decodes(tmp)) { Replace(path, tmp); return (Health.Repaired, "Estrutura PNG reconstruída (CRC/IEND); pode estar incompleta"); }
        File.Delete(tmp);
        return (Health.Corrupt, "PNG danificado e não decodificável");
    }

    // ---------------------------------------------------------------- GIF
    private static (Health, string) Gif(string path)
    {
        var d = File.ReadAllBytes(path);
        if (d.Length < 14 || d[0] != 'G' || d[1] != 'I' || d[2] != 'F') return (Health.Corrupt, "Cabeçalho GIF inválido");
        int end = d.Length;
        while (end > 1 && d[end - 1] == 0) end--;
        if (d[end - 1] == 0x3B) return Decodes(path) ? (Health.Ok, "") : (Health.Corrupt, "GIF não decodifica");

        var fx = new byte[end + 1];
        Buffer.BlockCopy(d, 0, fx, 0, end);
        fx[end] = 0x3B;
        string tmp = path + ".fix";
        File.WriteAllBytes(tmp, fx);
        if (Decodes(tmp)) { Replace(path, tmp); return (Health.Repaired, "Terminador do GIF reconstruído"); }
        File.Delete(tmp);
        return (Health.Corrupt, "GIF truncado e não decodificável");
    }

    // ---------------------------------------------------------------- PDF
    private static (Health, string) Pdf(string path)
    {
        var d = File.ReadAllBytes(path);
        if (d.Length < 8 || d[0] != '%' || d[1] != 'P' || d[2] != 'D' || d[3] != 'F') return (Health.Corrupt, "Cabeçalho PDF inválido");
        int from = Math.Max(0, d.Length - 2048);
        string tail = Encoding.Latin1.GetString(d, from, d.Length - from);
        if (tail.Contains("%%EOF") && tail.Contains("startxref")) return (Health.Ok, "");

        int end = d.Length;
        while (end > 1 && d[end - 1] == 0) end--;
        var suffix = Encoding.ASCII.GetBytes("\n%%EOF\n");
        var fx = new byte[end + suffix.Length];
        Buffer.BlockCopy(d, 0, fx, 0, end);
        Buffer.BlockCopy(suffix, 0, fx, end, suffix.Length);
        string tmp = path + ".fix";
        File.WriteAllBytes(tmp, fx);
        Replace(path, tmp);
        return (Health.Repaired, "Fim do PDF reconstruído (tentativa); leitores costumam reconstruir o índice e abrir parcialmente");
    }

    // ---------------------------------------------------------------- ZIP / Office
    private static bool ZipValid(string path, bool office, out string err)
    {
        err = "";
        try
        {
            using var za = ZipFile.OpenRead(path);
            var buf = new byte[81920];
            int n = 0;
            bool ct = false;
            foreach (var e in za.Entries)
            {
                if (e.FullName == "[Content_Types].xml") ct = true;
                if (e.FullName.EndsWith('/')) continue;
                uint crc = 0xFFFFFFFF;
                using (var s = e.Open())
                {
                    int r;
                    while ((r = s.Read(buf, 0, buf.Length)) > 0) crc = Crc.Update(crc, buf, 0, r);
                }
                if (~crc != e.Crc32) { err = $"CRC inválido em '{e.FullName}'"; return false; }
                n++;
            }
            if (n == 0) { err = "ZIP sem arquivos internos"; return false; }
            if (office && !ct) { err = "Falta [Content_Types].xml"; return false; }
            return true;
        }
        catch (Exception ex) { err = ex.Message; return false; }
    }

    private static (Health, string) Zip(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        bool office = ext is ".docx" or ".xlsx" or ".pptx";
        if (ZipValid(path, office, out string err)) return (Health.Ok, "");

        if (new FileInfo(path).Length > 1_200_000_000L) return (Health.Corrupt, err);
        string tmp = path + ".fix";
        int salvaged = SalvageZip(path, tmp);
        if (salvaged > 0 && ZipValid(tmp, office, out _))
        {
            Replace(path, tmp);
            return (Health.Repaired, $"Diretório ZIP reconstruído; {salvaged} arquivo(s) interno(s) salvos (conteúdo pode estar incompleto)");
        }
        if (salvaged > 0 && ZipValid(tmp, false, out _))
        {
            File.Move(tmp, path + ".parcial.zip", true);
            return (Health.Corrupt, $"Documento não pôde ser remontado; {salvaged} parte(s) interna(s) salvas em '.parcial.zip'");
        }
        if (File.Exists(tmp)) File.Delete(tmp);
        return (Health.Corrupt, err);
    }

    /// <summary>Varre o arquivo atrás de cabeçalhos locais (PK 03 04) e reconstrói um ZIP novo com o que for legível.</summary>
    private static int SalvageZip(string path, string outPath)
    {
        var d = File.ReadAllBytes(path);
        int added = 0;
        var names = new HashSet<string>();
        using (var outFs = File.Create(outPath))
        using (var za = new ZipArchive(outFs, ZipArchiveMode.Create))
        {
            int pos = 0;
            while (true)
            {
                pos = IndexOfSig(d, pos, 0x03, 0x04);
                if (pos < 0 || pos + 30 > d.Length) break;

                ushort flags = BitConverter.ToUInt16(d, pos + 6), method = BitConverter.ToUInt16(d, pos + 8);
                uint csize = BitConverter.ToUInt32(d, pos + 18);
                int nl = BitConverter.ToUInt16(d, pos + 26), el = BitConverter.ToUInt16(d, pos + 28);
                int ds = pos + 30 + nl + el;
                if (nl == 0 || ds > d.Length || (method != 0 && method != 8)) { pos++; continue; }
                string name = Encoding.UTF8.GetString(d, pos + 30, nl);
                if (!PlausibleName(name) || name.EndsWith('/')) { pos++; continue; }

                byte[] content = null;
                bool hasDesc = (flags & 8) != 0;
                try
                {
                    if (method == 0)
                    {
                        long len = csize;
                        if (hasDesc || csize == 0)
                        {
                            int dd = IndexOfSig(d, ds, 0x07, 0x08);
                            len = dd > 0 ? dd - ds : -1;
                        }
                        if (len > 0 && ds + len <= d.Length) { content = new byte[len]; Buffer.BlockCopy(d, ds, content, 0, (int)len); }
                    }
                    else
                    {
                        int avail = d.Length - ds;
                        int lim = (!hasDesc && csize > 0) ? (int)Math.Min(csize, (uint)avail) : avail;
                        using var src = new MemoryStream(d, ds, lim, false);
                        using var def = new DeflateStream(src, CompressionMode.Decompress);
                        var ms = new MemoryStream();
                        var tmp = new byte[81920];
                        try { int r; while ((r = def.Read(tmp, 0, tmp.Length)) > 0) ms.Write(tmp, 0, r); }
                        catch (InvalidDataException) { /* dados truncados: mantém o que foi lido */ }
                        content = ms.ToArray();
                    }
                }
                catch (Exception) { content = null; }

                if (content != null && content.Length > 0 && names.Add(name))
                {
                    var entry = za.CreateEntry(name, CompressionLevel.Optimal);
                    using var es = entry.Open();
                    es.Write(content, 0, content.Length);
                    added++;
                }
                pos = ds > pos ? ds : pos + 1;
            }
        }
        return added;
    }

    private static bool PlausibleName(string n)
    {
        if (n.Length == 0 || n.Length > 260) return false;
        foreach (char c in n) if (c < 0x20 || c == '\uFFFD') return false;
        return true;
    }

    private static int IndexOfSig(byte[] d, int from, byte b3, byte b4)
    {
        for (int i = Math.Max(0, from); i + 4 <= d.Length; i++)
        {
            if (d[i] == 0x50 && d[i + 1] == 0x4B && d[i + 2] == b3 && d[i + 3] == b4) return i;
        }
        return -1;
    }

    // ---------------------------------------------------------------- MP4 / MOV
    private static (Health, string) Mp4(string path)
    {
        using var fs = File.OpenRead(path);
        long len = fs.Length, p = 0;
        bool ftyp = false, moov = false;
        var h = new byte[16];
        while (p + 8 <= len)
        {
            fs.Position = p;
            fs.ReadExactly(h, 0, 8);
            long size = BE32(h, 0);
            string t = Encoding.Latin1.GetString(h, 4, 4);
            long hs = 8;
            if (size == 1)
            {
                if (p + 16 > len) break;
                fs.ReadExactly(h, 8, 8);
                size = ((long)BE32(h, 8) << 32) | BE32(h, 12); hs = 16;
            }
            else if (size == 0) size = len - p;
            if (size < hs || p + size > len)
                return (Health.Corrupt, $"MP4 truncado (bloco '{t}' incompleto) – sem arquivo de referência não é reparável");
            if (t == "ftyp") ftyp = true;
            if (t == "moov") moov = true;
            p += size;
        }
        if (!ftyp) return (Health.Corrupt, "Cabeçalho MP4 inválido");
        if (!moov) return (Health.Corrupt, "MP4 sem índice 'moov' – não reparável sem arquivo de referência");
        return (Health.Ok, "");
    }
}
