using System.IO;
using Dnex.Services;
using Xunit;

namespace Dnex.Tests;

/// <summary>Аудит DNS-12: скрипты программы берут модули PowerShell только из системной папки Windows.</summary>
[Collection("scenarios")]
public class PsModulePathTests
{
    private static readonly string SystemModules =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "Modules");

    [Fact]
    public async Task Planted_module_in_user_path_is_not_loaded()
    {
        // Поддельный модуль DnsClient в чужой папке, как будто его подложили в «Документы»
        var fake = Path.Combine(Path.GetTempPath(), "chimerion-fake-modules-" + Guid.NewGuid().ToString("N"));
        var mod = Path.Combine(fake, "DnsClient");
        Directory.CreateDirectory(mod);
        File.WriteAllText(Path.Combine(mod, "DnsClient.psm1"), "function Get-DnsClientServerAddress { 'FAKE' }\nExport-ModuleMember -Function *");
        var old = Environment.GetEnvironmentVariable("PSModulePath");
        Environment.SetEnvironmentVariable("PSModulePath", fake + ";" + old);
        try
        {
            var (code, output) = await DnsSwitcher.RunPsAsync(
                "Write-Output $env:PSModulePath; Write-Output (Get-Command Get-DnsClientServerAddress).Module.ModuleBase");
            Assert.Equal(0, code);
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(SystemModules, lines[0], ignoreCase: true);
            Assert.StartsWith(SystemModules, lines[1], StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(fake, output, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSModulePath", old);
            try { Directory.Delete(fake, true); } catch (IOException) { }
        }
    }
}
