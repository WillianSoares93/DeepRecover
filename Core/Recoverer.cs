using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text;

namespace DeepRecover.Core;

public sealed class RecoverSummary
{
    public int Ok, Repaired, Corrupt, Unchecked, Failed;
    public string Root = "";
}

public static class Recoverer
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
      "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

    public static RecoverSummary Run(string driveLetter, IList<FoundFile> files, string destDir, bool verify,
                                     IProgress<(double pct, string msg)> progress, CancellationToken ct)
    {
        var sum = new RecoverSummary();
        using var d = new DiskReader(driveLetter);
        string root = Path.Combine(destDir, "Recuperados_" + driveLetter.TrimEnd(':').ToUpperInvariant());
        sum.Root = root;
        Directory.CreateDirectory(root);

        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var f = files[i];
            progress.Report(((double)i / files.Count, $"Recuperando {i + 1}/{files.Count}: {f.Name}"));
            try
            {
                string dir = Path.Combine(root, SanitizePath(f.Folder));
                Directory.CreateDirectory(dir);
                string target = Unique(Path.Combine(dir, SanitizeName(f.Name)));
                Write(d, f, target);

                if (verify)
                {
                    var (h, note) = Integrity.CheckAndRepair(target);
                    switch (h)
                    {
                        case Health.Ok: sum.Ok++; f.Status = "✔ Íntegro"; break;
                        case Health.Repaired: sum.Repaired++; f.Status = "🔧 Reparado: " + note; break;
                        case Health.Corrupt: sum.Corrupt++; f.Status = "⚠ Corrompido: " + note; break;
                        default: sum.Unchecked++; f.Status = "Recuperado (formato sem verificação)"; break;
                    }
                }
                else { sum.Unchecked++; f.Status = "Recuperado"; }

                if (f.Modified is DateTime m) { try { File.SetLastWriteTime(target, m); } catch { } }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { sum.Failed++; f.Status = "✖ Falhou: " + ex.Message; }
        }
        progress.Report((1, "Recuperação concluída."));
        return sum;
    }

    private static void Write(DiskReader d, FoundFile f, string target)
    {
        if (f.Resident != null) { File.WriteAllBytes(target, f.Resident); return; }
        if (f.Extents == null) throw new InvalidOperationException("Sem informação de localização dos dados.");

        using var fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        var buf = new byte[4 << 20];
        long remaining = f.Size;
        foreach (var e in f.Extents)
        {
            if (remaining <= 0) break;
            long take = Math.Min(e.Length, remaining), done = 0;
            while (done < take)
            {
                int n = (int)Math.Min(buf.Length, take - done);
                if (e.Offset < 0) Array.Clear(buf, 0, n);
                else
                {
                    int got = d.Read(e.Offset + done, buf, 0, n);
                    if (got < n) Array.Clear(buf, Math.Max(got, 0), n - Math.Max(got, 0));
                }
                fs.Write(buf, 0, n);
                done += n;
            }
            remaining -= take;
        }
        // se os extents forem menores que o tamanho lógico, completa com zeros
        while (remaining > 0)
        {
            int n = (int)Math.Min(buf.Length, remaining);
            Array.Clear(buf, 0, n);
            fs.Write(buf, 0, n);
            remaining -= n;
        }
    }

    public static string SanitizeName(string name)
    {
        var inv = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (char c in name) sb.Append(c < ' ' || Array.IndexOf(inv, c) >= 0 ? '_' : c);
        string s = sb.ToString().TrimEnd(' ', '.');
        if (s.Length == 0) s = "arquivo";
        if (Reserved.Contains(Path.GetFileNameWithoutExtension(s))) s = "_" + s;
        if (s.Length > 200)
        {
            string ext = Path.GetExtension(s);
            if (ext.Length > 20) ext = "";
            s = s.Substring(0, 200 - ext.Length) + ext;
        }
        return s;
    }

    public static string SanitizePath(string p) =>
        string.Join(Path.DirectorySeparatorChar,
            (p ?? "").Split('\\', '/').Where(x => x.Length > 0).Select(SanitizeName));

    private static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            string c = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(c)) return c;
        }
    }
}
