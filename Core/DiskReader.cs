using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeepRecover.Core;

/// <summary>
/// Leitura "crua" (raw) de um volume do Windows (\\.\C:), com alinhamento de setor
/// e tolerância a setores ruins (blocos ilegíveis viram zeros em vez de abortar a varredura).
/// </summary>
public sealed class DiskReader : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, uint inSize,
        out long outBuf, uint outSize, out uint returned, IntPtr overlapped);

    private const uint GENERIC_READ = 0x80000000, SHARE_RW = 3, OPEN_EXISTING = 3;
    private const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;
    private const int Align = 4096; // múltiplo de 512 e de 4096 (discos 4Kn)

    private readonly SafeFileHandle _h;
    private byte[] _tmp = new byte[1 << 20];

    public string Letter { get; }
    public long Length { get; }

    public DiskReader(string driveLetter)
    {
        Letter = driveLetter.Trim().TrimEnd(':', '\\').ToUpperInvariant();
        _h = CreateFileW($@"\\.\{Letter}:", GENERIC_READ, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (_h.IsInvalid)
            throw new IOException("Não foi possível abrir o volume. Execute o programa como Administrador. " +
                                  "Erro Win32: " + Marshal.GetLastWin32Error());

        if (DeviceIoControl(_h, IOCTL_DISK_GET_LENGTH_INFO, IntPtr.Zero, 0, out long len, 8, out _, IntPtr.Zero) && len > 0)
            Length = len;
        else
            Length = new DriveInfo(Letter + @":\").TotalSize;
    }

    /// <summary>Lê até <paramref name="count"/> bytes a partir de qualquer offset (não precisa ser alinhado).</summary>
    public int Read(long offset, byte[] dst, int index, int count)
    {
        if (count <= 0 || offset < 0 || offset >= Length) return 0;
        if (offset + count > Length) count = (int)(Length - offset);

        long aStart = offset & ~(long)(Align - 1);
        long aEnd = (offset + count + Align - 1) & ~(long)(Align - 1);
        if (aEnd > Length) aEnd = Length;
        int aLen = (int)(aEnd - aStart);
        if (_tmp.Length < aLen) _tmp = new byte[aLen];

        ReadAligned(aStart, aLen);

        int lead = (int)(offset - aStart);
        int n = Math.Min(count, aLen - lead);
        if (n <= 0) return 0;
        Buffer.BlockCopy(_tmp, lead, dst, index, n);
        return n;
    }

    public byte[] ReadBytes(long offset, int count)
    {
        var b = new byte[count];
        int n = Read(offset, b, 0, count);
        if (n < count) Array.Resize(ref b, n);
        return b;
    }

    private void ReadAligned(long start, int len)
    {
        int got = 0;
        try
        {
            while (got < len)
            {
                int n = RandomAccess.Read(_h, _tmp.AsSpan(got, len - got), start + got);
                if (n <= 0) break;
                got += n;
            }
        }
        catch (IOException) { /* cai no modo bloco a bloco abaixo */ }

        if (got >= len) return;

        // Fallback: lê bloco a bloco; o que não puder ser lido vira zeros.
        for (int p = got; p < len; p += Align)
        {
            int sz = Math.Min(Align, len - p);
            int n = 0;
            try { n = RandomAccess.Read(_h, _tmp.AsSpan(p, sz), start + p); }
            catch (IOException) { n = 0; }
            if (n < sz) Array.Clear(_tmp, p + Math.Max(n, 0), sz - Math.Max(n, 0));
        }
    }

    public void Dispose() => _h.Dispose();
}
