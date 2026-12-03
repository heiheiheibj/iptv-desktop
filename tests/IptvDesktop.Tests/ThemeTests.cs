using System.Drawing;
using IptvDesktop.UI;

namespace IptvDesktop.Tests;

public class ThemeTests
{
    [Fact]
    public void MapColor_MapsThemeRolesBetweenPalettes()
    {
        var light = Theme.BuiltIn.First(p => p.Id == "light");
        var dark = Theme.BuiltIn.First(p => p.Id == "dark");

        Assert.Equal(dark.Surface, Theme.MapColor(light.Surface, light, dark));
        Assert.Equal(dark.SurfaceMuted, Theme.MapColor(light.SurfaceMuted, light, dark));
        Assert.Equal(dark.Text, Theme.MapColor(light.Text, light, dark));
        Assert.Equal(dark.Border, Theme.MapColor(light.Border, light, dark));
    }

    [Fact]
    public void MapColor_LeavesNonThemeColorsUntouched()
    {
        var light = Theme.BuiltIn.First(p => p.Id == "light");
        var dark = Theme.BuiltIn.First(p => p.Id == "dark");

        var unrelated = Color.FromArgb(1, 2, 3);
        Assert.Equal(unrelated, Theme.MapColor(unrelated, light, dark));
        Assert.Equal(Color.Transparent, Theme.MapColor(Color.Transparent, light, dark));
    }
}
