using Dnex.Services;
using Dnex.Services.Tools;
using Xunit;

namespace Dnex.Tests;

/// <summary>Выбор версии zapret человеком: «Сменить версию» и проверенная версия при первой установке.</summary>
public class ToolVersionChoiceTests
{
    private static BypassCatalog.Data Catalog(params (string Repo, string Version)[] pins) => new()
    {
        Tools = pins.Select(p => new BypassCatalog.ToolPin { Repo = p.Repo, Version = p.Version, Asset = "a.zip", Sha256 = new string('0', 64) }).ToList(),
    };

    private const string Zapret = "Flowseal/zapret-discord-youtube";

    [Fact]
    public void Verified_versions_are_newest_first_and_only_for_this_program()
    {
        var c = Catalog((Zapret, "1.10.4"), ("Flowseal/tg-ws-proxy", "v1.12.0"), (Zapret, "2.0.0"), (Zapret, "1.9.7"), (Zapret, "2.0.0"));
        Assert.Equal(new[] { "2.0.0", "1.10.4", "1.9.7" }, Tool.VerifiedTags(c, Zapret));
        Assert.Equal(new[] { "v1.12.0" }, Tool.VerifiedTags(c, "Flowseal/tg-ws-proxy"));
    }

    [Fact]
    public void No_catalog_means_no_verified_versions()
    {
        Assert.Empty(Tool.VerifiedTags(null, Zapret));
        Assert.Empty(Tool.VerifiedTags(Catalog((Zapret, "latest")), Zapret)); // не номер — не предлагаем
    }

    [Fact]
    public void Menu_lists_all_stable_newest_first_and_marks_installed_and_verified()
    {
        var stable = new[] { "2.0.0", "1.10.4", "1.10.3", "1.9.9d", "1.9.9c", "1.9.9" };
        var m = ToolsWindow.VersionMenu(stable, new[] { "2.0.0", "1.10.4" }, "1.10.3");
        Assert.Equal(stable, m.Select(i => i.Tag));
        Assert.Equal("2.0.0 — проверена", m[0].Title);
        Assert.Equal("1.10.4 — проверена", m[1].Title);
        Assert.Equal("1.10.3 — установлена", m[2].Title);
        Assert.True(m[2].Current);
        Assert.Equal("1.9.9d", m[3].Title);
        Assert.Single(m, i => i.Current);
    }

    [Fact]
    public void Lettered_releases_are_told_apart()
    {
        var m = ToolsWindow.VersionMenu(new[] { "1.9.9b", "1.9.9d", "1.9.9", "1.9.9c" }, Array.Empty<string>(), "1.9.9c");
        Assert.Equal(new[] { "1.9.9d", "1.9.9c", "1.9.9b", "1.9.9" }, m.Select(i => i.Tag));
        Assert.Equal("1.9.9c — установлена", m[1].Title);
        Assert.Single(m, i => i.Current);
    }

    [Fact]
    public void Verified_version_missing_from_github_list_is_still_offered()
    {
        // Список с GitHub не загрузился: остаются проверенные
        var m = ToolsWindow.VersionMenu(Array.Empty<string>(), new[] { "2.0.0", "1.10.4" }, "2.0.0");
        Assert.Equal(new[] { "2.0.0", "1.10.4" }, m.Select(i => i.Tag));
        Assert.Equal("2.0.0 — установлена", m[0].Title);
    }

    [Fact]
    public void Tag_with_v_prefix_matches_installed_version()
    {
        var m = ToolsWindow.VersionMenu(new[] { "v1.12.0", "v1.11.0" }, new[] { "v1.12.0" }, "1.12.0");
        Assert.Equal(2, m.Count);
        Assert.True(m[0].Current);
        Assert.Equal("1.12.0 — установлена", m[0].Title);
        Assert.Equal("1.11.0", m[1].Title);
    }

    [Fact]
    public void Github_list_skips_drafts_prereleases_and_odd_tags()
    {
        const string json = """
        [
          {"tag_name":"2.0.0","draft":false,"prerelease":false,"assets":[{"name":"z-2.0.0.zip","browser_download_url":"u","digest":"sha256:ab"}]},
          {"tag_name":"2.0.0-rc3","draft":false,"prerelease":true,"assets":[]},
          {"tag_name":"2.1.0","draft":true,"prerelease":false,"assets":[]},
          {"tag_name":"nightly","draft":false,"prerelease":false,"assets":[]},
          {"tag_name":"1.9.9c","draft":false,"prerelease":false,"assets":[]},
          {"tag_name":"1.9.9d","draft":false,"prerelease":false,"assets":[]}
        ]
        """;
        var list = GitHubRelease.ParseList(Zapret, json);
        Assert.Equal(new[] { "2.0.0", "1.9.9d", "1.9.9c" }, list.Select(r => r.Tag));
        Assert.Equal("AB", list[0].Assets[0].Sha256);
    }

    [Fact]
    public void Old_builds_ttl_options_are_allowed_for_the_helper()
    {
        // Сборки 1.8–1.9 (их теперь можно выбрать) задают время жизни пакетов: только числа, без файлов
        Assert.True(ZapretTool.SafeArgs("--filter-tcp=443 --dpi-desync=fake --dpi-desync-autottl=2 --dpi-desync-autottl --dpi-desync-ttl=5",
            @"C:\Program Files\CHIMERION\helper\zapret-bin\", @"C:\ProgramData\DNEX\zapret\lists\"));
        Assert.False(ZapretTool.SafeArgs(@"--dpi-desync-ttl=@C:\x.txt", @"C:\B\", @"C:\L\"));
    }

    [Theory]
    [InlineData("set \"LOCAL_VERSION=1.9.9d\"\r\n", "1.9.9d", "1.9.9")]
    [InlineData("set \"LOCAL_VERSION=2.0.0\"\r\n", "2.0.0", "2.0.0")]
    public void Exact_release_is_read_from_service_bat(string bat, string tag, string version)
    {
        Assert.Equal(tag, ZapretTool.LocalTag(bat));
        Assert.Equal(Version.Parse(version), ZapretTool.LocalVersion(bat));
    }
}
