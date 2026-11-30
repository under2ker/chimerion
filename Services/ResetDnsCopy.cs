using System.IO;

namespace Dnex.Services;

/// <summary>
/// Копия аварийного сброса DNS (reset-dns.cmd и reset-dns.ps1) в папке данных. Если папку программы удалили, не отключившись,
/// DNS сервера, правила NRPT и выключенный IPv6 остаются, а сброс пропадает вместе с папкой (аудит DNS-14).
/// Копия кладется при запуске, только когда оба файла есть рядом с программой; одинаковые файлы не переписываются.
/// </summary>
public static class ResetDnsCopy
{
    public static readonly string[] Files = { "reset-dns.cmd", "reset-dns.ps1" };

    /// <summary>Возвращает true, если файлы скопированы или уже совпадали. Ошибки диска не мешают запуску программы.</summary>
    public static bool Ensure(string fromDir, string toDir)
    {
        try
        {
            if (Path.GetFullPath(fromDir).TrimEnd('\\').Equals(Path.GetFullPath(toDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;
            if (!Files.All(f => File.Exists(Path.Combine(fromDir, f)))) return false;
            Directory.CreateDirectory(toDir);
            foreach (var f in Files)
            {
                var src = Path.Combine(fromDir, f);
                var dst = Path.Combine(toDir, f);
                if (File.Exists(dst) && File.ReadAllBytes(dst).AsSpan().SequenceEqual(File.ReadAllBytes(src))) continue;
                File.Copy(src, dst, overwrite: true);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
