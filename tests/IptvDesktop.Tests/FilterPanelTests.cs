using System.Reflection;
using System.Windows.Forms;
using IptvDesktop.Controls;
using IptvDesktop.Models;
using IptvDesktop.UI;

namespace IptvDesktop.Tests;

public class FilterPanelTests
{
    [Fact]
    public void SetOptions_PinsCountriesThenUsesPinyinAndPreservesChecks()
    {
        using var panel = new FilterPanel();
        string[] expected = ["中国大陆地区", "中国香港", "中国澳门", "中国台湾", "美国", "日本",
            "韩国", "英国", "法国", "俄罗斯", "阿根廷", "澳大利亚", "巴西", "德国", "加拿大", "新加坡", "意大利"];
        panel.SetOptions(expected.Reverse().Append("日本"), [], []);
        var list = Assert.IsType<CheckedListBox>(typeof(FilterPanel)
            .GetField("_countries", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(panel));
        Assert.Equal(expected, list.Items.Cast<string>());
        panel.ApplyStatisticsFilter("country", "中国澳门");
        panel.SetOptions(["新加坡", "德国", "中国澳门", "中国大陆地区", "英国"], [], []);
        Assert.Equal(new[] { "中国大陆地区", "中国澳门", "英国", "德国", "新加坡" }, list.Items.Cast<string>());
        Assert.Equal("中国澳门", Assert.Single(panel.GetCriteria().Countries));
    }

    [Fact]
    public void SummaryCard_ClickFiltersByMostFrequentCategoryAndResetsLatency()
    {
        using var panel = new FilterPanel();
        panel.SetOptions(["中国大陆地区"], ["Movies", "News"], ["中文"]);
        var latency = Assert.IsType<ComboBox>(typeof(FilterPanel)
            .GetField("_latency", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(panel));
        latency.SelectedIndex = 1;
        panel.SetStatusFilter("在线", notify: false);
        var catalog = new Catalog { Summary = new CatalogSummary { ByCategory = { ["电影"] = 1, ["新闻"] = 2 } } };
        using var dialog = new SummaryDialog(catalog, "", panel.ApplyStatisticsFilter);
        var root = Assert.IsType<TableLayoutPanel>(dialog.Controls[0]);
        var cards = Assert.IsType<TableLayoutPanel>(root.GetControlFromPosition(0, 0));
        var category = Assert.IsType<Panel>(cards.GetControlFromPosition(2, 0));
        typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(category.Controls[0], [EventArgs.Empty]);

        var criteria = panel.GetCriteria();
        Assert.Equal("新闻", Assert.Single(criteria.Categories));
        Assert.Empty(criteria.Countries);
        Assert.Null(criteria.LatencyMax);
        Assert.False(criteria.OnlyOnline);
    }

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
    public void SetOptions_SelectsMainlandChinaByDefault()
    {
        var panel = new FilterPanel();
        panel.SetOptions(
            new[] { "中国大陆地区", "中国香港", "美国" },
            Array.Empty<string>(),
            Array.Empty<string>());

        var field = typeof(FilterPanel).GetField("_countries", BindingFlags.NonPublic | BindingFlags.Instance);
        var list = Assert.IsType<CheckedListBox>(field!.GetValue(panel));
        var mainland = list.Items.IndexOf("中国大陆地区");

        Assert.True(mainland >= 0);
        Assert.True(list.GetItemChecked(mainland));
        Assert.False(list.GetItemChecked(list.Items.IndexOf("中国香港")));
        Assert.Equal("全部", panel.GetCriteria().StatusFilter);
        Assert.False(panel.GetCriteria().OnlyOnline);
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

    [Fact]
    public void LatencyCombo_UsesRequestedOptionsAndDefaultsToAll()
    {
        var panel = new FilterPanel();
        var field = typeof(FilterPanel).GetField("_latency", BindingFlags.NonPublic | BindingFlags.Instance);
        var combo = Assert.IsType<ComboBox>(field!.GetValue(panel));

        Assert.Equal(
            new[] { "全部", "100ms以内", "300ms以内", "500ms以内", "1000ms以内", "2000ms以内", "2000ms以上" },
            combo.Items.Cast<object>().Select(i => i.ToString()).ToArray());
        Assert.Equal(0, combo.SelectedIndex);
        Assert.Null(panel.GetCriteria().LatencyMin);
        Assert.Null(panel.GetCriteria().LatencyMax);

        combo.SelectedIndex = 3; // 500ms以内
        var c500 = panel.GetCriteria();
        Assert.Equal(0, c500.LatencyMin);
        Assert.Equal(500, c500.LatencyMax);

        combo.SelectedIndex = 6; // 2000ms以上
        var cOver = panel.GetCriteria();
        Assert.Equal(2001, cOver.LatencyMin);
        Assert.Null(cOver.LatencyMax);
    }
}
