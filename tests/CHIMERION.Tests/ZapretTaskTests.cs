using System.Xml.Linq;
using Dnex.Services.Tools;
using Xunit;

namespace Dnex.Tests;

/// <summary>
/// Задания Планировщика для обхода zapret: права спрашиваются один раз, дальше обход включается без вопроса Windows.
/// Задание с наивысшими правами, поэтому важно, кто может его менять и что именно оно запускает.
/// </summary>
public class ZapretTaskTests
{
    private const string Sid = "S-1-5-21-1000-2000-3000-1001";
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private static XDocument Doc(string exe = @"C:\Program Files\CHIMERION\CHIMERION.exe", string verb = "start") =>
        XDocument.Parse(ZapretTask.Xml(exe, verb, Sid));

    [Fact]
    public void Task_runs_this_exe_in_helper_mode_with_highest_rights()
    {
        var d = Doc();
        Assert.Equal("\"C:\\Program Files\\CHIMERION\\CHIMERION.exe\"", d.Descendants(Ns + "Command").Single().Value);
        Assert.Equal("--zapret-helper start", d.Descendants(Ns + "Arguments").Single().Value);
        Assert.Equal("HighestAvailable", d.Descendants(Ns + "RunLevel").Single().Value);
        Assert.Equal("InteractiveToken", d.Descendants(Ns + "LogonType").Single().Value);
        Assert.Equal(Sid, d.Descendants(Ns + "UserId").Single().Value);
    }

    [Fact]
    public void Stop_task_has_its_own_verb()
    {
        Assert.Equal("--zapret-helper stop", Doc(verb: "stop").Descendants(Ns + "Arguments").Single().Value);
    }

    [Fact]
    public void Only_admins_can_change_the_task_user_can_only_read_and_run()
    {
        var sddl = Doc().Descendants(Ns + "SecurityDescriptor").Single().Value;
        Assert.Contains("(A;;FA;;;BA)", sddl);
        Assert.Contains("(A;;FA;;;SY)", sddl);
        Assert.Contains($"(A;;GRGX;;;{Sid})", sddl);
        Assert.DoesNotContain($"(A;;FA;;;{Sid})", sddl);
    }

    [Fact]
    public void Task_has_no_schedule_it_runs_only_on_demand()
    {
        var d = Doc();
        Assert.Empty(d.Descendants(Ns + "Triggers"));
        Assert.Equal("true", d.Descendants(Ns + "AllowStartOnDemand").Single().Value);
    }

    [Fact]
    public void Path_with_ampersand_stays_valid_xml()
    {
        var d = Doc(@"D:\Tools & Apps\CHIMERION.exe");
        Assert.Equal("\"D:\\Tools & Apps\\CHIMERION.exe\"", d.Descendants(Ns + "Command").Single().Value);
    }

    [Fact]
    public void Path_compare_ignores_garbled_cyrillic_from_console_output()
    {
        // schtasks печатает в кодировке консоли: «Рабочий стол» может прийти как «????? ????» или нечитаемыми знаками
        Assert.Equal(ZapretTask.Ascii(@"C:\Users\Саша\Рабочий стол\CHIMERION.exe"), ZapretTask.Ascii(@"C:\Users\????\??????? ????\CHIMERION.exe"));
        Assert.NotEqual(ZapretTask.Ascii(@"C:\A\CHIMERION.exe"), ZapretTask.Ascii(@"C:\B\CHIMERION.exe"));
    }
}

public class ZapretTaskSecurityTests
{
    [Fact]
    public void Helper_copy_lives_in_program_files_where_users_cannot_write()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.StartsWith(pf, Dnex.Services.Tools.ZapretTask.HelperDir, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(Dnex.Services.Tools.ZapretTask.HelperDir, Dnex.Services.Tools.ZapretTask.HelperExe, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(Dnex.Services.Tools.ZapretTask.HelperDir, Dnex.Services.Tools.ZapretTask.HelperBin, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Task_xml_runs_the_protected_copy()
    {
        var xml = Dnex.Services.Tools.ZapretTask.Xml(Dnex.Services.Tools.ZapretTask.HelperExe, "start", "S-1-5-21-1");
        Assert.Contains(Dnex.Services.Tools.ZapretTask.HelperExe, xml);
        Assert.Contains("--zapret-helper start", xml);
    }

    [Fact]
    public void Test_process_is_not_the_protected_copy() => Assert.False(Dnex.Services.Tools.ZapretTask.IsHelperCopy);

    [Fact]
    public void Helper_refuses_to_start_winws_outside_the_protected_copy() =>
        Assert.NotEqual(0, Dnex.Services.Tools.ZapretTool.RunHelper("start"));
}

/// <summary>Параметры winws, которые помощник с правами администратора соглашается запустить.</summary>
public class ZapretArgsSafetyTests
{
    private const string Bin = @"C:\Program Files\CHIMERION\helper\zapret-bin\";
    private const string Lists = @"C:\ProgramData\DNEX\zapret\lists\";

    // Строка запуска из general.bat сборки Flowseal (сокращена)
    private const string Bat = "start \"zapret: %~n0\" /min \"%BIN%winws.exe\" --wf-tcp=80,443,%GameFilterTCP% --wf-udp=443,%GameFilterUDP% ^\n" +
        "--filter-udp=443 --hostlist=\"%LISTS%list-general.txt\" --ipset-exclude=\"%LISTS%ipset-exclude.txt\" --dpi-desync=fake --dpi-desync-repeats=6 --dpi-desync-fake-quic=\"%BIN%quic_initial_www_google_com.bin\" --new ^\n" +
        "--filter-tcp=2053,8443 --hostlist-domains=discord.media --dpi-desync=multisplit --dpi-desync-split-seqovl=681 --dpi-desync-split-pos=1 --dpi-desync-split-seqovl-pattern=\"%BIN%tls_clienthello_www_google_com.bin\" --new ^\n" +
        "--filter-tcp=%GameFilterTCP% --ipset=\"%LISTS%ipset-all.txt\" --dpi-desync=multisplit --dpi-desync-any-protocol=1 --dpi-desync-cutoff=n3 --dpi-desync-fake-tls=^! --ip-id=zero";

    [Fact]
    public void Real_strategy_passes_with_and_without_games()
    {
        foreach (var games in new[] { false, true })
            Assert.True(ZapretTool.SafeArgs(ZapretTool.ParseArgs(Bat, Bin, Lists, games)!, Bin, Lists));
    }

    [Fact]
    public void Installed_strategies_pass_if_zapret_is_installed()
    {
        // На машине разработчика проверяются все стратегии из установленной сборки zapret
        var dir = @"C:\ProgramData\DNEX\zapret";
        if (!Directory.Exists(dir)) return;
        var files = Directory.GetFiles(dir, "general*.bat");
        foreach (var f in files)
            foreach (var games in new[] { false, true })
            {
                // Сборка 2.x: скрипты Lua из установленной папки lua (у 1.x ее нет, и ключей Lua в стратегиях тоже)
                var lua = Path.Combine(dir, "lua") + Path.DirectorySeparatorChar;
                var args = ZapretTool.ParseArgs(File.ReadAllText(f), Bin, Lists, games, lua);
                Assert.True(args != null && ZapretTool.SafeArgs(args, Bin, Lists, lua), Path.GetFileName(f) + (games ? " (игры)" : ""));
            }
    }

    [Theory]
    [InlineData(@"--debug=@C:\Windows\System32\evil.txt")]           // запись журнала в любой файл
    [InlineData(@"--wf-save=C:\Windows\System32\x.dll")]              // запись фильтра в файл
    [InlineData(@"--pidfile=C:\Windows\win.ini")]
    [InlineData(@"@C:\Users\Public\opts.txt")]                         // ключи из файла
    [InlineData(@"--hostlist=C:\Windows\System32\config\SAM")]       // чтение чужого файла
    [InlineData(@"--hostlist=C:\ProgramData\DNEX\zapret\lists\..\..\..\x.txt")] // выход через «..»
    [InlineData(@"--hostlist=@C:\x.txt")]
    [InlineData(@"--dpi-desync-fake-tls=\\server\share\a.bin")]      // сетевая папка
    [InlineData("plain-word")]
    public void Dangerous_or_unknown_parameters_are_refused(string extra)
    {
        var args = ZapretTool.ParseArgs(Bat, Bin, Lists, false)! + " " + extra;
        Assert.False(ZapretTool.SafeArgs(args, Bin, Lists));
    }

    [Fact]
    public void Quoted_paths_with_spaces_stay_one_word()
    {
        var words = ZapretTool.SplitArgs(@"--hostlist=""C:\Program Files\a b.txt"" --new");
        Assert.Equal(new[] { @"--hostlist=C:\Program Files\a b.txt", "--new" }, words);
        Assert.False(ZapretTool.SafeArgs("", Bin, Lists));
    }

    [Fact]
    public void Task_xml_is_inside_the_elevated_script_not_in_user_folder()
    {
        // Аудит T-03: XML задания больше не лежит в папке пользователя, пока на экране окно прав
        const string sid = "S-1-5-21-1";
        var appDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"chimerion-t03-{Guid.NewGuid():N}")).FullName;
        File.WriteAllText(Path.Combine(appDir, "CHIMERION.exe"), "");
        string script;
        try { script = ZapretTask.CreateScript(Path.Combine(appDir, "CHIMERION.exe"), sid); }
        finally { Directory.Delete(appDir, true); }
        Assert.DoesNotContain(Path.Combine(Dnex.Services.Storage.Dir, "tasks"), script, StringComparison.OrdinalIgnoreCase);
        var xmlPaths = System.Text.RegularExpressions.Regex.Matches(script, @"/XML '([^']+)'").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(2, xmlPaths.Count);
        Assert.All(xmlPaths, x => Assert.StartsWith(ZapretTask.HelperDir, x, StringComparison.OrdinalIgnoreCase));
        var blobs = System.Text.RegularExpressions.Regex.Matches(script, @"FromBase64String\('([^']+)'\)")
            .Select(m => Convert.FromBase64String(m.Groups[1].Value)).ToList();
        Assert.Equal(2, blobs.Count);
        static byte[] Utf16(string s) => System.Text.Encoding.Unicode.GetPreamble().Concat(System.Text.Encoding.Unicode.GetBytes(s)).ToArray();
        Assert.Equal(Utf16(ZapretTask.Xml(ZapretTask.HelperExe, "start", sid)), blobs[0]);
        Assert.Equal(Utf16(ZapretTask.Xml(ZapretTask.HelperExe, "stop", sid)), blobs[1]);
        Assert.True(script.IndexOf("WriteAllBytes", StringComparison.Ordinal) < script.IndexOf("/Create", StringComparison.Ordinal));
    }

    [Fact]
    public void Remove_script_deletes_both_tasks_and_helper_and_data_only_on_request()
    {
        // Аудит T-08: убрать то, что программа ставила в Windows
        var keep = ZapretTask.RemoveScript(withData: false);
        Assert.Contains($"/Delete /TN '{ZapretTask.StartName}' /F", keep);
        Assert.Contains($"/Delete /TN '{ZapretTask.StopName}' /F", keep);
        Assert.Contains($"Remove-Item -LiteralPath '{ZapretTask.HelperDir}' -Recurse", keep);
        Assert.DoesNotContain(ZapretTool.Dir, keep);
        var all = ZapretTask.RemoveScript(withData: true);
        Assert.Contains($"Remove-Item -LiteralPath '{ZapretTool.Dir}' -Recurse", all);
        // Родительские папки удаляются, только если пустые
        Assert.Contains("-not (Get-ChildItem -LiteralPath $p -Force)", all);
    }
}
