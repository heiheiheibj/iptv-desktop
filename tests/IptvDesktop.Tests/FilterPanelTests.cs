using System.Reflection;
using System.Windows.Forms;
using IptvDesktop.Controls;

namespace IptvDesktop.Tests;

public class FilterPanelTests
{
    [Fact]
    public void SetOptions_TranslatesCategoriesToChinese()
    {
        var panel = new FilterPanel();
        panel.SetOptions(
            new[] { "美国" },
            new[] { "Movies", "News", "Family", "Business" },
            new[] { "中文" });

        var field = typeof(FilterPanel).GetField("_categories", BindingFlags.NonPublic | BindingFlags.Instance);
        var list = Assert.IsType<CheckedListBox>(field!.GetValue(panel));
        var items = list.Items.Cast<object>().Select(i => i.ToString()).ToArray();

        Assert.Contains("电影", items);
        Assert.Contains("新闻", items);
        Assert.Contains("家庭", items);
        Assert.Contains("财经", items);
        Assert.DoesNotContain("Movies", items);
    }

    [Fact]
    public void SetStatusFilter_UpdatesCriteriaAndOnlyOnline()
    {
        var panel = new FilterPanel();
        panel.SetStatusFilter("全部", notify: false);
        var allCriteria = panel.GetCriteria();
        Assert.Equal("全部", allCriteria.StatusFilter);
        Assert.False(allCriteria.OnlyOnline);

        panel.SetStatusFilter("在线", notify: false);
        var onlineCriteria = panel.GetCriteria();
        Assert.Equal("在线", onlineCriteria.StatusFilter);
        Assert.True(onlineCriteria.OnlyOnline);
    }
}
