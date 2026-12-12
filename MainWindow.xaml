using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using DeepRecover.Core;
using Microsoft.Win32;

namespace DeepRecover;

public sealed class DriveItem
{
    public string Letter { get; init; }
    public string Text { get; init; }
    public override string ToString() => Text;
}

public sealed class BulkCollection<T> : ObservableCollection<T>
{
    public void AddRange(IEnumerable<T> items)
    {
        foreach (var i in items) Items.Add(i);
        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

public partial class MainWindow : Window
{
    private readonly BulkCollection<FoundFile> _items = new();
    private readonly ICollectionView _view;
    private CancellationTokenSource _cts;
    private string _destDir = "";
    private string _scannedLetter = "";

    public MainWindow()
    {
        InitializeComponent();
        _view = CollectionViewSource.GetDefaultView(_items);
        _view.Filter = Filter;
        ResultGrid.ItemsSource = _view;
        RefreshDrives();
    }

    // ------------------------------------------------------------ unidades

    private void RefreshDrives()
    {
        var list = new List<DriveItem>();
        foreach (var di in DriveInfo.GetDrives())
        {
            if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable) continue;
            string letter = di.Name.Substring(0, 1);
            string text;
            try
            {
                text = di.IsReady
                    ? $"{letter}:  {di.VolumeLabel}  ({di.DriveFormat}, {FoundFile.FormatSize(di.TotalSize)})"
                    : $"{letter}:  (não pronto)";
            }
            catch { text = $"{letter}:"; }
            list.Add(new DriveItem { Letter = letter, Text = text });
        }
        DriveBox.ItemsSource = list;
        if (list.Count > 0) DriveBox.SelectedIndex = 0;
    }

    private void RefreshBtn_Click(object sender, RoutedEventArgs e) => RefreshDrives();

    // ------------------------------------------------------------ filtro

    private bool Filter(object o)
    {
        var f = (FoundFile)o;
        if (HideZeroCheck?.IsChecked == true && f.Chance <= 0) return false;
        string t = FilterBox?.Text;
        if (string.IsNullOrWhiteSpace(t)) return true;
        return f.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
               f.Folder.Contains(t, StringComparison.OrdinalIgnoreCase);
    }

    private void FilterBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) { _view?.Refresh(); UpdateCount(); }
    private void Filter_Changed(object sender, RoutedEventArgs e) { _view?.Refresh(); UpdateCount(); }

    private void SelectVisible_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in _view.Cast<FoundFile>()) f.Selected = true;
        UpdateCount();
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in _items) f.Selected = false;
        UpdateCount();
    }

    private void UpdateCount()
    {
        if (_view == null || CountText == null) return;
        int visible = _view.Cast<object>().Count();
        int sel = _items.Count(i => i.Selected);
        CountText.Text = $"{_items.Count:N0} encontrados • {visible:N0} visíveis • {sel:N0} marcados";
    }

    private void AddBatch(IList<FoundFile> b) => Dispatcher.Invoke(() =>
    {
        _items.AddRange(b);
        CountText.Text = $"{_items.Count:N0} encontrados";
    });

    // ------------------------------------------------------------ varredura

    private async void ScanBtn_Click(object sender, RoutedEventArgs e)
    {
        if (DriveBox.SelectedItem is not DriveItem drv) { MessageBox.Show("Selecione uma unidade."); return; }

        var ok = MessageBox.Show(
            "A varredura apenas LÊ o disco, sem alterar nada.\n\n" +
            "Para não sobrescrever os arquivos que você quer recuperar, evite instalar programas ou baixar arquivos " +
            "na unidade analisada.\n\nIniciar?",
            "DeepRecover", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (ok != MessageBoxResult.Yes) return;

        _items.Clear();
        UpdateCount();
        _scannedLetter = drv.Letter;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);

        bool carve = CarveCheck.IsChecked == true;
        double split = carve ? 0.25 : 1.0;
        var p1 = new Progress<(double pct, string msg)>(p => { Bar.Value = p.pct * split * 100; StatusText.Text = p.msg; });
        var p2 = new Progress<(double pct, string msg)>(p => { Bar.Value = (split + p.pct * (1 - split)) * 100; StatusText.Text = p.msg; });

        try
        {
            await Task.Run(() =>
            {
                using var d = new DiskReader(drv.Letter);
                var vol = VolumeFactory.Create(d);
                Dispatcher.Invoke(() => StatusText.Text = "Sistema de arquivos detectado: " + vol.FsName);
                vol.Scan(p1, ct, AddBatch);
                if (carve || vol is RawScanner) new Carver().Run(vol, d, p2, ct, AddBatch);
            }, ct);
            StatusText.Text = $"Varredura concluída: {_items.Count:N0} arquivos encontrados.";
            Bar.Value = 100;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Varredura interrompida. Os resultados parciais continuam disponíveis.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Erro: " + ex.Message;
            MessageBox.Show(ex.Message, "Erro na varredura", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            UpdateCount();
        }
    }

    private void StopBtn_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    // ------------------------------------------------------------ recuperação

    private void BrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Escolha a pasta de destino (em OUTRA unidade)" };
        if (dlg.ShowDialog(this) == true)
        {
            _destDir = dlg.FolderName;
            DestBox.Text = _destDir;
        }
    }

    private async void RecoverBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = _items.Where(i => i.Selected).ToList();
        if (sel.Count == 0) { MessageBox.Show("Marque pelo menos um arquivo na lista."); return; }
        if (string.IsNullOrEmpty(_destDir)) BrowseBtn_Click(sender, e);
        if (string.IsNullOrEmpty(_destDir)) return;

        string root = Path.GetPathRoot(Path.GetFullPath(_destDir)) ?? "";
        if (root.Length > 0 && char.ToUpperInvariant(root[0]) == char.ToUpperInvariant(_scannedLetter[0]))
        {
            MessageBox.Show("A pasta de destino está na MESMA unidade que está sendo recuperada.\n" +
                            "Isso pode sobrescrever os próprios arquivos. Escolha outra unidade.",
                            "Destino inválido", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        bool verify = VerifyCheck.IsChecked == true;
        var prog = new Progress<(double pct, string msg)>(p => { Bar.Value = p.pct * 100; StatusText.Text = p.msg; });

        try
        {
            var sum = await Task.Run(() => Recoverer.Run(_scannedLetter, sel, _destDir, verify, prog, ct), ct);
            StatusText.Text = "Recuperação concluída.";
            var r = MessageBox.Show(
                $"Recuperação concluída.\n\n✔ Íntegros: {sum.Ok}\n🔧 Reparados: {sum.Repaired}\n⚠ Corrompidos (sem reparo possível): {sum.Corrupt}\n" +
                $"Sem verificação (formato não suportado): {sum.Unchecked}\n✖ Falhas: {sum.Failed}\n\nAbrir a pasta de destino?",
                "DeepRecover", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (r == MessageBoxResult.Yes) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{sum.Root}\"") { UseShellExecute = true });
        }
        catch (OperationCanceledException) { StatusText.Text = "Recuperação interrompida."; }
        catch (Exception ex)
        {
            StatusText.Text = "Erro: " + ex.Message;
            MessageBox.Show(ex.Message, "Erro na recuperação", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        ScanBtn.IsEnabled = !busy;
        RecoverBtn.IsEnabled = !busy;
        DriveBox.IsEnabled = !busy;
        RefreshBtn.IsEnabled = !busy;
        StopBtn.IsEnabled = busy;
        if (!busy) Bar.Value = 0;
    }
}
