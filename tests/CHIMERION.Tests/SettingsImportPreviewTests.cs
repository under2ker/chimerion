using Dnex.Models;
using Dnex.Services;
using Xunit;

namespace Dnex.Tests;

/// <summary>Аудит P-07: перед импортом видно, какие серверы добавятся и какие защиты файл выключит.</summary>
public class SettingsImportPreviewTests
{
    [Fact]
    public void Lists_only_what_weakens_current_protection()
    {
        var cur = new AppSettings { AccountSafetyGuard = true, CheckUpdates = true, PrivacyMode = true, EgressCountry = "NL" };
        var w = SettingsTransfer.Weakens(new PortableSettings { AccountSafetyGuard = false, CheckUpdates = false, PrivacyMode = false, EgressCountry = "US" }, cur);
        Assert.Equal(new[]
        {
            "Файл выключит защиту аккаунтов", "Файл выключит проверку обновлений",
            "Файл выключит скрытие личных данных", "Файл сменит страну выхода на US",
        }, w);

        // Включение защиты и те же значения не предупреждают
        Assert.Empty(SettingsTransfer.Weakens(new PortableSettings { AccountSafetyGuard = true, EgressCountry = "nl" }, cur));
        Assert.Empty(SettingsTransfer.Weakens(new PortableSettings { AccountSafetyGuard = false }, new AppSettings { AccountSafetyGuard = false }));
    }

    [Fact]
    public void Server_is_shown_with_address_and_without_doh_path()
    {
        Assert.Equal("Мой DNS (203.0.113.5, 203.0.113.6)",
            SettingsTransfer.Describe(new PortableServer { Name = "Мой DNS", Primary = "203.0.113.5", Secondary = "203.0.113.6" }));
        // В пути DoH бывает личный ключ: показываем только хост
        Assert.Equal("Личный (dns.example)",
            SettingsTransfer.Describe(new PortableServer { Name = "Личный", DohUrl = "https://dns.example/dns-query/secret-key" }));
        Assert.Equal("203.0.113.7", SettingsTransfer.Describe(new PortableServer { Name = "", Primary = "203.0.113.7" }));
    }
}
