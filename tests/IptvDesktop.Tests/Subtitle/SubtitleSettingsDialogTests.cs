using System.Windows.Forms;
using IptvDesktop.Config;
using IptvDesktop.Subtitle;

namespace IptvDesktop.Tests.Subtitle;

public class SubtitleSettingsDialogTests
{
    private static IEnumerable<Control> Descendants(Control parent) =>
        parent.Controls.Cast<Control>().SelectMany(c => Descendants(c).Prepend(c));

    private static Task OnUiThread(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); done.SetResult(); }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    // 避免启动真实播放器、联网或保存主窗口用户配置。
    private sealed class LayoutOnlyMainForm : MainForm
    {
        protected override void OnLoad(EventArgs e) { }
        protected override void OnFormClosing(FormClosingEventArgs e) { }
    }

    [Fact]
    public Task Header_KeepsMenusAndTranslationButtonInViewAtMinimumWidth() => OnUiThread(() =>
    {
        using var form = new LayoutOnlyMainForm { Opacity = 0 };
        form.Size = form.MinimumSize;
        form.Show();
        var controls = Descendants(form).ToList();
        foreach (var moved in new[] { "测活全部", "测活列表", "导出", "性能检查", "检查更新" })
            Assert.DoesNotContain(controls, c => c.Visible && c.AccessibleName == moved);
        ContextMenuStrip Menu(string name) => (ContextMenuStrip)typeof(MainForm)
            .GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(form)!;
        Assert.Equal(new[] { "测活全部", "测活列表" }, Menu("_checkMenu").Items.Cast<ToolStripItem>().Select(i => i.Text));
        Assert.Equal(new[] { "检查更新", "性能检查" }, Menu("_otherMenu").Items.Cast<ToolStripItem>().Select(i => i.Text));
        var import = controls.Single(c => c.AccessibleName == "片源管理");
        import.GetType().GetMethod("OnKeyDown",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(import, [new KeyEventArgs(Keys.Enter)]);
        var sources = Menu("_importMenu");
        Assert.True(sources.Visible);
        Assert.True(Assert.Single(sources.Items.Cast<ToolStripItem>(), i => i.Text == "导出").Enabled);
        sources.Close();
        Application.DoEvents();
        foreach (var title in new[] { "翻译设置", "测活", "停止", "片源管理", "其它" })
        {
            var button = controls.Single(c => c.AccessibleName == title);
            var bounds = form.RectangleToClient(button.RectangleToScreen(button.ClientRectangle));
            var header = button.Parent!.Parent!.Parent!;
            Assert.True(button.Visible && header.RectangleToScreen(header.ClientRectangle)
                .Contains(button.RectangleToScreen(button.ClientRectangle)) && form.ClientRectangle.Contains(bounds),
                $"{title} {bounds} in {header.Bounds}, flow {button.Parent.Bounds}");
        }
        var status = controls.OfType<Label>().First(c => c.Text == "准备中…");
        Assert.True(status.Width >= 80, $"Status only {status.Width}px wide");
        form.Width = 1600;
        Application.DoEvents();
        var translation = controls.Single(c => c.AccessibleName == "翻译设置");
        var pos = form.PointToClient(translation.PointToScreen(System.Drawing.Point.Empty));
        Assert.True(pos.Y < 40, $"Wide window button location {pos}");
    });

    [Fact]
    public Task Pages_ScrollToLastControl_AndKeepActionsVisible() => OnUiThread(() =>
    {
        using var font = new System.Drawing.Font("Microsoft YaHei UI", 9F);
        using var dialog = new SubtitleSettingsDialog(new SubtitleOptions()) { Opacity = 0, Font = font };
        dialog.Show();
        var tabs = dialog.Controls.OfType<TabControl>().Single();
        Assert.Equal(3, tabs.TabCount);
        foreach (var size in new[] { dialog.Size, dialog.MinimumSize })
        {
            dialog.Size = size;
            foreach (TabPage page in tabs.TabPages)
            {
                tabs.SelectedTab = page;
                Application.DoEvents();
                var table = Assert.IsType<TableLayoutPanel>(page.Controls[0]);
                var last = table.GetControlFromPosition(1, table.RowCount - 1)!;
                if (page == tabs.TabPages[0])
                {
                    var combo = Descendants(page).OfType<ComboBox>().Single(c => c.AccessibleName == "翻译模型");
                    Assert.True(combo.Width > 140, $"Model field too narrow {combo.Width} at {size}");
                }
                Assert.False(page.HorizontalScroll.Visible, $"{page.Text} horizontal overflow at {size}");
                if (size == dialog.MinimumSize)
                {
                    Assert.True(page.VerticalScroll.Visible, $"{page.Text} should scroll at {size}");
                    page.ScrollControlIntoView(last);
                }
                var bounds = page.RectangleToClient(last.RectangleToScreen(last.ClientRectangle));
                Assert.True(page.ClientRectangle.Contains(bounds), $"{page.Text} last control {bounds}, page {page.ClientRectangle} at {size}");
                foreach (var button in new[] { (Button)dialog.AcceptButton!, (Button)dialog.CancelButton! })
                {
                    var rect = dialog.RectangleToClient(button.RectangleToScreen(button.ClientRectangle));
                    Assert.True(rect.Top >= tabs.Bottom && dialog.ClientRectangle.Contains(rect));
                }
            }
        }
    });

    [Fact]
    public Task ModelSelection_UsesDraftCredentials_AndPersistsOnApplyOnly() => OnUiThread(() =>
    {
        var original = new SubtitleOptions
        {
            Translation = new() { Endpoint = "http://127.0.0.1:11434", Model = "old", ApiKey = "old-key" }
        };
        using var handler = new TranslationProtocolTests.Handler(request =>
        {
            Assert.Equal("https://gateway.example/v1/models", request.RequestUri!.AbsoluteUri);
            Assert.Equal("new-key", request.Headers.GetValues("x-api-key").Single());
            return TranslationProtocolTests.Reply("""{"data":[{"id":"a"},{"id":"b"}]}""");
        });
        using var dialog = new SubtitleSettingsDialog(original, true, handler) { Opacity = 0 };
        dialog.Show();
        var controls = Descendants(dialog).ToList();
        var protocol = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "翻译协议");
        var model = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "翻译模型");
        var endpoint = controls.OfType<TextBox>().Single(c => c.AccessibleName == "服务地址 (URL)");
        var key = controls.OfType<TextBox>().Single(c => c.AccessibleName == "API Key" && c.UseSystemPasswordChar);
        protocol.SelectedIndex = protocol.FindString("Claude");
        Assert.Equal("https://api.anthropic.com/v1", endpoint.Text);
        Assert.Empty(key.Text);
        endpoint.Text = "https://gateway.example/v1";
        key.Text = "new-key";
        var refresh = controls.OfType<Button>().Single(b => b.Text == "刷新模型");
        refresh.PerformClick();
        while (!refresh.Enabled) Application.DoEvents();
        Assert.Equal(2, model.Items.Count);
        model.DroppedDown = false;
        model.SelectedIndex = 1;
        Assert.Equal("old", original.Translation.Model);
        dialog.ApplyTo(original);
        Assert.Equal("b", original.Translation.Model);
        Assert.Equal(TranslationProtocol.Claude, original.Translation.Protocol);
        Assert.Equal("new-key", original.Translation.ApiKey);
        key.Text = "replaced";
        Assert.Empty(model.Items);
        model.Text = "manually-typed";
        dialog.ApplyTo(original);
        Assert.Equal("manually-typed", original.Translation.Model);
    });

    [Fact]
    public Task OllamaProtocol_FillsFriendlyDefaults() => OnUiThread(() =>
    {
        var options = new SubtitleOptions
        {
            Translation = new()
            {
                Protocol = TranslationProtocol.Ollama,
                Endpoint = string.Empty,
                Model = string.Empty
            }
        };

        using var dialog = new SubtitleSettingsDialog(options) { Opacity = 0 };
        dialog.Show();
        var controls = Descendants(dialog).ToList();
        var endpoint = controls.OfType<TextBox>().Single(c => c.AccessibleName == "服务地址 (URL)");
        var model = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "翻译模型");

        Assert.Equal("http://127.0.0.1:11434", endpoint.Text);
        Assert.Equal("hy-mt3:latest", model.Text);

        var protocol = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "翻译协议");
        protocol.SelectedIndex = protocol.FindString("OpenAI · Chat");
        Assert.Equal("https://api.openai.com/v1", endpoint.Text);
        protocol.SelectedIndex = protocol.FindString("Ollama");
        Assert.Equal("http://127.0.0.1:11434", endpoint.Text);
        Assert.Equal("hy-mt3:latest", model.Text);
    });
}
