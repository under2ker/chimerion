using System.Security.Cryptography;
using System.Text.Json;
using Dnex.Services;
using Dnex.Services.Tools;
using Xunit;

namespace Dnex.Tests;

/// <summary>Сторонние программы ставятся только проверенных версий или с согласия человека (аудит T-13).</summary>
[Collection("scenarios")]
public class ToolPinTests
{
    private const string Sha = "291AF673BD0238506F9548E0E94CA0ABF244000F4C9A06960544FB01C5F97B34";
    private static readonly Release R = new("1.10.4", new Version(1, 10, 4),
        new[] { new ReleaseAsset("zapret-discord-youtube-1.10.4.zip", "https://github.com/x/y.zip", Sha) }, "https://github.com/x");

    private static BypassCatalog.Data Pins(string version, string sha) => new()
    {
        Tools = { new BypassCatalog.ToolPin { Repo = "Flowseal/zapret-discord-youtube", Version = version, Asset = "zapret-discord-youtube-1.10.4.zip", Sha256 = sha } },
    };

    private static async Task<Exception?> Vet(BypassCatalog.Data? catalog, Func<Tool, Release, Task<bool>>? ask)
    {
        var (load, confirm) = (Tool.LoadPins, Tool.ConfirmUnverified);
        Tool.LoadPins = _ => Task.FromResult(catalog);
        Tool.ConfirmUnverified = ask;
        try { await new ZapretTool().EnsureVettedAsync(R, R.Assets[0], default); return null; }
        catch (Exception e) { return e; }
        finally { (Tool.LoadPins, Tool.ConfirmUnverified) = (load, confirm); }
    }

    [Fact]
    public async Task Pinned_version_with_same_sum_installs_without_question()
    {
        bool asked = false;
        Assert.Null(await Vet(Pins("1.10.4", Sha.ToLowerInvariant()), (_, _) => { asked = true; return Task.FromResult(false); }));
        Assert.False(asked);
    }

    [Fact]
    public async Task Same_version_with_other_sum_is_refused()
    {
        var e = await Vet(Pins("1.10.4", new string('0', 64)), (_, _) => Task.FromResult(true));
        Assert.Contains("отличается от проверенного", Assert.IsType<ToolException>(e).Message);
    }

    [Fact]
    public async Task Unknown_version_needs_consent()
    {
        Assert.IsType<ToolException>(await Vet(Pins("1.10.3", Sha), null));                       // спросить некого
        Assert.IsType<ToolException>(await Vet(Pins("1.10.3", Sha), (_, _) => Task.FromResult(false))); // «Не сейчас»
        Assert.Null(await Vet(Pins("1.10.3", Sha), (_, _) => Task.FromResult(true)));            // «Поставить»
        Assert.Null(await Vet(null, (_, _) => Task.FromResult(true)));                            // каталога нет
    }

    [Fact]
    public void Signed_catalog_carries_tool_pins()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var json = """{"updated":"2026-12-01","source":"s","groups":[],"tools":[{"repo":"Flowseal/tg-ws-proxy","version":"v1.12.0","asset":"TgWsProxy_windows.exe","sha256":"aa"}]}""";
        var sig = Convert.ToBase64String(key.SignData(System.Text.Encoding.UTF8.GetBytes(json), HashAlgorithmName.SHA256));
        var d = BypassCatalog.Parse(json, sig, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()))!;
        Assert.Equal(("Flowseal/tg-ws-proxy", "v1.12.0"), (d.Tools[0].Repo, d.Tools[0].Version));
    }

    private static string CatalogDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "CHIMERION.csproj"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "catalog");
    }

    [Fact]
    public void Shipped_catalog_is_signed_and_carries_the_pins()
    {
        var dir = CatalogDir();
        var d = BypassCatalog.Parse(File.ReadAllText(Path.Combine(dir, "bypass.json")), File.ReadAllText(Path.Combine(dir, "bypass.json.sig")));
        Assert.NotNull(d);   // подпись настоящим ключом программы
        using var pins = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "tool-pins.json")));
        var want = pins.RootElement.GetProperty("tools").EnumerateArray()
            .Select(t => (t.GetProperty("repo").GetString(), t.GetProperty("version").GetString(), t.GetProperty("asset").GetString(), t.GetProperty("sha256").GetString())).ToList();
        Assert.Equal(want, d!.Tools.Select(t => ((string?)t.Repo, (string?)t.Version, (string?)t.Asset, (string?)t.Sha256)).ToList());
    }

    [Fact]
    public void Pins_file_is_well_formed()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(CatalogDir(), "tool-pins.json")));
        foreach (var t in doc.RootElement.GetProperty("tools").EnumerateArray())
        {
            Assert.Matches("^[0-9a-f]{64}$", t.GetProperty("sha256").GetString()!);
            Assert.False(string.IsNullOrEmpty(t.GetProperty("version").GetString()));
            Assert.False(string.IsNullOrEmpty(t.GetProperty("asset").GetString()));
        }
    }
}
