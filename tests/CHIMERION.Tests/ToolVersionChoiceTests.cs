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
    public void Menu_marks_installed_version()
    {
        var m = ToolsWindow.VersionMenu(new[] { "2.0.0", "1.10.4" }, new Version(1, 10, 4), "2.0.0");
        Assert.Equal(new[] { "2.0.0", "1.10.4" }, m.Select(i => i.Tag));
        Assert.Equal("1.10.4 — установлена", m[1].Title);
        Assert.True(m[1].Current);
        Assert.Equal("2.0.0", m[0].Title);
        Assert.False(m[0].Current);
    }

    [Fact]
    public void Unverified_latest_is_offered_first_and_says_so()
    {
        var m = ToolsWindow.VersionMenu(new[] { "2.0.0", "1.10.4" }, new Version(2, 0, 0), "2.1.0");
        Assert.Equal(new[] { "2.1.0", "2.0.0", "1.10.4" }, m.Select(i => i.Tag));
        Assert.Equal("2.1.0 — еще не проверена", m[0].Title);
        Assert.Equal("2.0.0 — установлена", m[1].Title);
    }

    [Fact]
    public void Tag_with_v_prefix_matches_installed_version()
    {
        var m = ToolsWindow.VersionMenu(new[] { "v1.12.0" }, new Version(1, 12, 0), "v1.12.0");
        Assert.Single(m);
        Assert.True(m[0].Current);
        Assert.Equal("1.12.0 — установлена", m[0].Title);
    }
}
