using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Dnex.Tests;

/// <summary>
/// Аудит CR-21: проверки сервера общей карты (backend/crowd/*.mjs, Node) идут вместе с тестами программы.
/// Без Node на компьютере проверка пропускается с пометкой в выводе: программе Node не нужен.
/// </summary>
public class CrowdScriptTests
{
    private readonly ITestOutputHelper _out;
    public CrowdScriptTests(ITestOutputHelper output) => _out = output;

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "CHIMERION.csproj"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    /// <summary>Код выхода и вывод node; null, если node не найден.</summary>
    private static (int Code, string Output)? Node(string root, params string[] args)
    {
        var psi = new ProcessStartInfo("node") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process? p;
        try { p = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        if (p == null) return null;
        using (p)
        {
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60_000)) { try { p.Kill(true); } catch (Exception) { } return (-1, "node не уложился в 60 с"); }
            return (p.ExitCode, stdout.Result + stderr.Result);
        }
    }

    private void RunScript(string script, bool needsSqlite)
    {
        var root = Root();
        if (Node(root, "--version") is not { Code: 0 } ver) { _out.WriteLine("Node не найден: проверка сервера карты пропущена"); return; }
        if (needsSqlite && Node(root, "-e", "import('node:sqlite').then(()=>process.exit(0),()=>process.exit(3))") is not { Code: 0 })
        {
            _out.WriteLine($"В Node {ver.Output.Trim()} нет node:sqlite: проверка {script} пропущена");
            return;
        }
        var r = Node(root, Path.Combine("backend", "crowd", script))!.Value;
        _out.WriteLine(r.Output);
        Assert.True(r.Code == 0, $"{script}: {string.Join("\n", r.Output.Split('\n').Where(l => l.StartsWith("FAIL")))}");
        Assert.Contains("all ok", r.Output);
    }

    [Fact]
    public void Worker_parsing_checks_pass() => RunScript("test-worker.mjs", needsSqlite: false);

    [Fact]
    public void Worker_discovery_checks_pass() => RunScript("test-discover.mjs", needsSqlite: true);
}
