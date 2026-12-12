using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DeepRecover.Core;

/// <summary>Trecho contíguo de bytes no volume. Offset &lt; 0 = trecho esparso (zeros).</summary>
public readonly record struct Extent(long Offset, long Length);

public sealed class FoundFile : INotifyPropertyChanged
{
    private bool _selected;
    private string _status = "";

    public event PropertyChangedEventHandler PropertyChanged;
    private void On([CallerMemberName] string n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    public bool Selected { get => _selected; set { _selected = value; On(); } }
    public string Status { get => _status; set { _status = value; On(); } }

    public string Name { get; set; } = "";
    public string Folder { get; set; } = "";
    public long Size { get; set; }
    public DateTime? Modified { get; set; }
    public int Chance { get; set; }            // 0..100
    public string Origin { get; set; } = "";

    // Onde estão os dados:
    public byte[] Resident { get; set; }       // NTFS: dados dentro do próprio registro MFT
    public List<Extent> Extents { get; set; }  // demais casos

    public string SizeText => FormatSize(Size);
    public string ModifiedText => Modified?.ToString("dd/MM/yyyy HH:mm") ?? "—";
    public string ChanceText => Chance >= 90 ? $"Alta ({Chance}%)"
                              : Chance >= 50 ? $"Média ({Chance}%)"
                              : Chance > 0 ? $"Baixa ({Chance}%)"
                              : "Nenhuma (sobrescrito)";

    public static string FormatSize(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{b} B" : $"{v:0.##} {u[i]}";
    }
}
