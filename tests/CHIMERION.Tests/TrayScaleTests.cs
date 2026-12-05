using Xunit;

namespace Dnex.Tests;

/// <summary>Аудит UI-14: меню трея растет вместе с масштабом экрана, а на 100% остается точно прежним.</summary>
public class TrayScaleTests
{
    [Theory]
    [InlineData(96u, 1f)]
    [InlineData(120u, 1.25f)]
    [InlineData(144u, 1.5f)]
    [InlineData(192u, 2f)]
    [InlineData(72u, 1f)]   // меньше 100% не уменьшаем
    [InlineData(0u, 1f)]    // мусор от системы: как раньше
    [InlineData(5000u, 1f)]
    public void Factor_follows_system_scale(uint dpi, float factor) => Assert.Equal(factor, TrayScale.Factor(dpi));

    [Fact]
    public void Sizes_grow_with_scale_and_stay_put_at_100_percent()
    {
        Assert.Equal(268, TrayScale.Scale(268, 1f));
        Assert.Equal(402, TrayScale.Scale(268, 1.5f));
        Assert.Equal(335, TrayScale.Scale(268, 1.25f));
        Assert.Equal(24, TrayScale.Scale(16, 1.5f));
        Assert.Equal(5, TrayScale.Scale(4, 1.25f)); // 5,0
        Assert.Equal(4, TrayScale.Scale(3, 1.25f)); // 3,75 → 4
    }

    [Fact]
    public void Menu_layout_matches_the_current_scale()
    {
        // На машине с масштабом 100% (как у раннера GitHub) все размеры точно прежние
        var f = TrayScale.F;
        Assert.Equal(TrayScale.Scale(268, f), TrayWidth.Menu);
        Assert.Equal(TrayWidth.Menu - TrayScale.Scale(8, f), TrayWidth.Inner);
        Assert.Equal(TrayScale.Scale(14, f), TrayLayout.IconX);
        Assert.Equal(TrayScale.Scale(16, f), TrayIcons.Size);
        Assert.Equal(TrayLayout.IconX + TrayIcons.Size + TrayScale.Scale(10, f), TrayLayout.TextX);
        if (f == 1f) Assert.Equal((268, 260, 14, 40, 16), (TrayWidth.Menu, TrayWidth.Inner, TrayLayout.IconX, TrayLayout.TextX, TrayIcons.Size));
    }
}
