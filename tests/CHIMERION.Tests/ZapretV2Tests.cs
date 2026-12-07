using Dnex.Services.Tools;
using Xunit;

namespace Dnex.Tests;

/// <summary>
/// zapret-discord-youtube 2.0.0 (03.12.2026) перешел на ядро zapret2: winws2.exe и скрипты Lua вместо winws.exe.
/// Программа работает с той сборкой, что установлена: 1.x как раньше, 2.x через winws2.
/// </summary>
[Collection("scenarios")]
public class ZapretV2Tests
{
    private const string Bin = @"C:\Program Files\CHIMERION\helper\zapret-bin\";
    private const string Lists = @"C:\ProgramData\DNEX\zapret\lists\";

    // Начало general.bat из сборки 2.0.0 (сокращено): пустые строки между частями, %LUA%, режим YouTube WS
    private const string Bat2 = "@echo off\r\ncall service.bat load_youtube_ws\r\n" +
        "set \"BIN=%~dp0bin\\\"\r\nset \"LUA=%~dp0lua\\\"\r\ncd /d %BIN%\r\n\r\n" +
        "start \"zapret: %~n0\" /min \"%BIN%winws2.exe\" --wf-tcp-out=80,443,%GameFilterTCP% --wf-udp-out=443,%GameFilterUDP% %YoutubeWSOptions% ^\r\n" +
        "\r\n" +
        "--lua-init=@\"%LUA%zapret-lib.lua\" ^\r\n" +
        "--lua-init=@\"%LUA%zapret-antidpi.lua\" ^\r\n" +
        "\r\n" +
        "--template=i ^\r\n--ipset-exclude=\"%LISTS%ipset-exclude.txt\" ^\r\n--new ^\r\n" +
        "\r\n" +
        "%YoutubeWSProfile% ^\r\n" +
        "--name=\"Domain Quic\" ^\r\n--filter-udp=443 ^\r\n--hostlist=\"%LISTS%list-general.txt\" ^\r\n--import=i ^\r\n" +
        "--payload=quic_initial ^\r\n--lua-desync=fake:blob=quic_google:repeats=6 ^\r\n--new ^\r\n" +
        "\r\n" +
        "--filter-tcp=%GameFilterTCP% ^\r\n--out-range=-n3 ^\r\n--lua-desync=multisplit:pos=1:seqovl=568:seqovl_pattern=tls_4pda:payload=all\r\n";

    private static string TempZapret(bool v2)
    {
        var root = Path.Combine(Path.GetTempPath(), "chimerion-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        File.WriteAllText(Path.Combine(root, "bin", v2 ? "winws2.exe" : "winws.exe"), "x");
        if (v2)
        {
            Directory.CreateDirectory(Path.Combine(root, "lua"));
            File.WriteAllText(Path.Combine(root, "lua", "zapret-antidpi.lua"),
                "function fake(ctx, desync)\nend\n  function multisplit(ctx, desync)\nend\nlocal function hidden(x)\nend\n");
            File.WriteAllText(Path.Combine(root, "lua", "wssize-retry.lua"), "function wssize_first_retry(ctx, desync) end\n");
            File.WriteAllText(Path.Combine(root, "lua", "wssize-compensate.lua"), "function wssize_compensate(ctx, desync) end\nfunction wssize(c, d) end\nfunction multidisorder(c, d) end\n");
        }
        return root;
    }

    [Fact]
    public void V2_strategy_is_parsed_across_blank_lines_with_lua_and_youtube_ws()
    {
        var lua = @"C:\Program Files\CHIMERION\helper\zapret-lua\";
        var a = ZapretTool.ParseArgs(Bat2, Bin, Lists, games: false, lua)!;
        Assert.StartsWith("--wf-tcp-out=80,443,12 --wf-udp-out=443,12 --wf-tcp-empty=1 --ipcache-hostname=1 ", a);
        Assert.Contains("--lua-init=@\"" + lua + "zapret-lib.lua\"", a);
        Assert.Contains("--lua-init=@\"" + lua + "wssize-retry.lua\"", a);
        Assert.Contains("--name=GooglevideoWS", a);
        Assert.Contains("--lua-desync=multidisorder:pos=1,midsld-1:ip_id=zero --new", a);
        Assert.EndsWith("--lua-desync=multisplit:pos=1:seqovl=568:seqovl_pattern=tls_4pda:payload=all", a);
        Assert.DoesNotContain("%", a);
        Assert.DoesNotContain("\n", a);
    }

    [Fact]
    public void V2_lua_folder_defaults_to_the_one_next_to_bin()
    {
        var a = ZapretTool.ParseArgs(Bat2, @"C:\Z\bin\", @"C:\Z\lists\", games: true)!;
        Assert.Contains(@"--lua-init=@""C:\Z\lua\zapret-lib.lua""", a);
        Assert.StartsWith("--wf-tcp-out=80,443,1024-65535", a);
    }

    [Fact]
    public void V2_strategy_passes_the_safety_check_only_with_protected_lua()
    {
        var root = TempZapret(v2: true);
        try
        {
            var bin = Path.Combine(root, "bin") + Path.DirectorySeparatorChar;
            var lua = Path.Combine(root, "lua") + Path.DirectorySeparatorChar;
            var a = ZapretTool.ParseArgs(Bat2, bin, Lists, games: true, lua)!;
            Assert.True(ZapretTool.SafeArgs(a, bin, Lists, lua));
            Assert.False(ZapretTool.SafeArgs(a, bin, Lists)); // без папки lua скрипты не проверить: отказ
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(@"--lua-init=os.execute('calc')")]                         // свой код Lua в строке
    [InlineData(@"--lua-init=@C:\Users\Public\evil.lua")]                  // скрипт не из защищенной папки
    [InlineData(@"--lua-init=@{lua}..\..\evil.lua")]                       // выход из папки через «..»
    [InlineData(@"--lua-init=@{lua}notes.txt")]                            // не скрипт
    [InlineData("--lua-desync=dofile:x")]                                  // функция Lua, которой нет в скриптах
    [InlineData("--lua-desync=hidden")]                                    // local function не зовется
    [InlineData(@"--lua-desync=fake:blob=@C:\x.bin")]                      // чтение файла
    [InlineData(@"--blob=gz:@C:\Windows\win.ini")]
    [InlineData(@"--blob=gz:C:\x")]
    public void V2_dangerous_lua_options_are_refused(string token)
    {
        var root = TempZapret(v2: true);
        try
        {
            var bin = Path.Combine(root, "bin") + Path.DirectorySeparatorChar;
            var lua = Path.Combine(root, "lua") + Path.DirectorySeparatorChar;
            Assert.False(ZapretTool.SafeArgs("--new " + token.Replace("{lua}", lua), bin, Lists, lua));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Known_inline_lua_and_declared_functions_are_allowed()
    {
        var root = TempZapret(v2: true);
        try
        {
            var bin = Path.Combine(root, "bin") + Path.DirectorySeparatorChar;
            var lua = Path.Combine(root, "lua") + Path.DirectorySeparatorChar;
            Assert.True(ZapretTool.SafeArgs("--lua-init=\"zero256=string.rep(string.char(0),256)\" --blob=zero4:0x0F --lua-desync=fake:blob=zero4:repeats=6", bin, Lists, lua));
            Assert.Equal(new[] { "fake", "multidisorder", "multisplit", "wssize", "wssize_compensate", "wssize_first_retry" },
                ZapretTool.LuaFunctions(lua).OrderBy(f => f, StringComparer.Ordinal));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Installed_build_decides_which_winws_to_run()
    {
        var v1 = TempZapret(v2: false);
        var v2 = TempZapret(v2: true);
        try
        {
            Assert.Equal("winws.exe", ZapretTool.ExeIn(Path.Combine(v1, "bin") + Path.DirectorySeparatorChar));
            Assert.Equal("winws2.exe", ZapretTool.ExeIn(Path.Combine(v2, "bin") + Path.DirectorySeparatorChar));
            // Антивирус удалил winws2.exe: по папке lua видно, что это сборка 2.x, и в сообщении будет winws2.exe
            File.Delete(Path.Combine(v2, "bin", "winws2.exe"));
            Assert.Equal("winws2.exe", ZapretTool.ExeIn(Path.Combine(v2, "bin")));
            Assert.Contains("winws2.exe", ZapretTool.MissingCore(Path.Combine(v2, "bin")));
            Assert.DoesNotContain("winws.exe", ZapretTool.MissingCore(Path.Combine(v2, "bin")));
        }
        finally { Directory.Delete(v1, true); Directory.Delete(v2, true); }
    }

    [Fact]
    public void Protected_lua_copy_must_match_the_installed_one()
    {
        var root = TempZapret(v2: true);
        var copy = Path.Combine(Path.GetTempPath(), "chimerion-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var lua = Path.Combine(root, "lua");
            Assert.True(ZapretTask.SameLua(Path.Combine(root, "нет-такой"), copy)); // сборка 1.x: копия не нужна
            Assert.False(ZapretTask.SameLua(lua, copy));                           // копии еще нет
            Directory.CreateDirectory(copy);
            foreach (var f in Directory.GetFiles(lua)) File.Copy(f, Path.Combine(copy, Path.GetFileName(f)));
            Assert.True(ZapretTask.SameLua(lua, copy));
            File.AppendAllText(Path.Combine(copy, "wssize-retry.lua"), "-- подмена");
            Assert.False(ZapretTask.SameLua(lua, copy));                           // скрипт изменился
        }
        finally { Directory.Delete(root, true); if (Directory.Exists(copy)) Directory.Delete(copy, true); }
    }

    [Theory]
    [InlineData("@echo off\r\nset \"LOCAL_VERSION=1.10.4\"\r\n", "1.10.4")]
    [InlineData("@echo off\nset \"LOCAL_VERSION=2.0.0\"\n:: menu\n", "2.0.0")]
    [InlineData("set LOCAL_VERSION=1.9\r\n", "1.9")]
    public void Version_is_read_from_service_bat(string bat, string expected) =>
        Assert.Equal(Version.Parse(expected), ZapretTool.LocalVersion(bat));

    [Theory]
    [InlineData("@echo off\r\necho LOCAL_VERSION=1.0\r\n")]   // не присваивание
    [InlineData("set \"LOCAL_VERSION=latest\"\r\n")]          // не номер
    [InlineData("")]
    public void Missing_or_odd_version_line_gives_null(string bat) => Assert.Null(ZapretTool.LocalVersion(bat));

    [Fact]
    public void Real_service_bat_files_have_a_version()
    {
        foreach (var dir in new[] { @"C:\ProgramData\DNEX\zapret", Environment.GetEnvironmentVariable("CHIMERION_ZAPRET2_DIR") ?? "" })
        {
            var f = Path.Combine(dir, "service.bat");
            if (dir.Length > 0 && File.Exists(f)) Assert.NotNull(ZapretTool.LocalVersion(File.ReadAllText(f)));
        }
    }

    [Fact]
    public void Real_v2_build_strategies_all_parse_and_pass()
    {
        // Папка распакованной сборки 2.x (с bin, lists, lua и general*.bat): CHIMERION_ZAPRET2_DIR. Без нее пропуск
        var dir = Environment.GetEnvironmentVariable("CHIMERION_ZAPRET2_DIR");
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        var bin = Path.Combine(dir, "bin") + Path.DirectorySeparatorChar;
        var lists = Path.Combine(dir, "lists") + Path.DirectorySeparatorChar;
        var lua = Path.Combine(dir, "lua") + Path.DirectorySeparatorChar;
        Assert.Equal("winws2.exe", ZapretTool.ExeIn(bin));
        var files = Directory.GetFiles(dir, "general*.bat");
        Assert.NotEmpty(files);
        foreach (var f in files)
            foreach (var games in new[] { false, true })
            {
                var args = ZapretTool.ParseArgs(File.ReadAllText(f), bin, lists, games, lua);
                Assert.True(args != null && !args.Contains('%') && ZapretTool.SafeArgs(args, bin, lists, lua), Path.GetFileName(f) + (games ? " (игры)" : ""));
            }
    }
}
