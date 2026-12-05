using Dnex.Models;
using Xunit;

namespace Dnex.Tests;

/// <summary>Аудит CR-14: фоновый пинг не гоняет мертвые серверы каждый раз.</summary>
public class PingTargetsTests
{
    private static DnsServer S(string name, ServerStatus st, bool fav = false, bool promo = false) =>
        new() { Name = name, Primary = "1.1.1.1", Status = st, IsFavorite = fav, IsPromo = promo };

    private static readonly DnsServer Ok = S("ok", ServerStatus.Ok), Part = S("part", ServerStatus.Partial),
        Dead = S("dead", ServerStatus.Fail), New = S("new", ServerStatus.Unknown), Busy = S("busy", ServerStatus.Checking),
        DeadFav = S("deadfav", ServerStatus.Fail, fav: true), Promo = S("promo", ServerStatus.Ok, promo: true),
        DeadActive = S("active", ServerStatus.Fail);

    private static readonly DnsServer[] All = { Ok, Part, Dead, New, Busy, DeadFav, Promo, DeadActive };

    private static string[] Names(int round) =>
        MainWindow.PingTargets(All, DeadActive.Id, round).Select(s => s.Name).OrderBy(n => n).ToArray();

    [Fact]
    public void Usual_round_pings_working_favorite_and_connected_only()
    {
        Assert.Equal(new[] { "active", "deadfav", "ok", "part" }, Names(1));
        Assert.Equal(Names(1), Names(MainWindow.RarePingEvery - 1));
    }

    [Fact]
    public void Every_sixth_round_including_first_pings_dead_and_unchecked_too()
    {
        foreach (var round in new[] { 0, MainWindow.RarePingEvery, MainWindow.RarePingEvery * 2 })
            Assert.Equal(new[] { "active", "dead", "deadfav", "new", "ok", "part" }, Names(round));
    }

    [Fact]
    public void Promo_and_servers_under_check_are_never_pinged()
    {
        for (int round = 0; round < MainWindow.RarePingEvery * 2; round++)
        {
            var names = Names(round);
            Assert.DoesNotContain("promo", names);
            Assert.DoesNotContain("busy", names);
        }
    }
}
