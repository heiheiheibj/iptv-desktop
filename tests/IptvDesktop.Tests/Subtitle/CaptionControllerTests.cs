using System.Drawing;
using System.Windows.Forms;
using IptvDesktop.Config;
using IptvDesktop.Controllers;
using IptvDesktop.Controls;
using IptvDesktop.Services;

namespace IptvDesktop.Tests.Subtitle;

public class CaptionControllerTests
{
    [Fact]
    public async Task ToggleAsync_WhenPlayerMissing_ReportsWarningStatus()
    {
        using var owner = new Form();
        using var panel = new PlayerPanel();
        string? lastMsg = null;
        AppStatusSeverity? lastSeverity = null;

        using var controller = new CaptionController(owner, panel, (msg, sev, _) =>
        {
            lastMsg = msg;
            lastSeverity = sev;
        });

        await controller.ToggleAsync(player: null);

        Assert.NotNull(lastMsg);
        Assert.Contains("音频回调未就绪", lastMsg);
        Assert.Equal(AppStatusSeverity.Warning, lastSeverity);
    }

    [Fact]
    public void LifecycleMethods_AreSafeNoOpsWhenDisabled_AndContextMenuPopulatesItems()
    {
        using var owner = new Form();
        using var panel = new PlayerPanel();
        using var controller = new CaptionController(owner, panel, (_, _, _) => { });

        controller.OnPaused(true);
        controller.OnPaused(false);
        controller.OnChannelSwitching();
        controller.OnStopped();
        controller.OnAudioFallback();

        var menuField = typeof(CaptionController).GetField("_menu", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(menuField);
        var menu = Assert.IsType<ContextMenuStrip>(menuField!.GetValue(controller));

        // Build menu items without blocking on modal Show by populating at off-screen point then closing immediately
        menu.Opened += (_, _) => menu.Close();
        controller.ShowContextMenu(null, new Point(-10000, -10000));

        var labels = menu.Items.OfType<ToolStripMenuItem>().Select(i => i.Text ?? string.Empty).ToList();
        Assert.Contains(labels, l => l.Contains("英文"));
        Assert.Contains(labels, l => l.Contains("日语"));
        Assert.Contains(labels, l => l.Contains("韩语"));
        Assert.Contains(labels, l => l.Contains("粤语"));
        Assert.Contains(labels, l => l.Contains("双语对照"));
        Assert.Contains(labels, l => l.Contains("字幕与翻译设置"));
    }

    [Fact]
    public void SubtitleOptions_MigrateFromTemplate_UpgradesStaleDefaultsWhilePreservingUserChoices()
    {
        const string legacyJson = """
        {
          "Audio": {
            "TargetBufferMs": 100,
            "MaxBufferMs": 500,
            "AudioSyncOffsetMs": -150
          },
          "Speech": {
            "Language": "ja",
            "StreamingPreview": true
          },
          "Translation": {
            "Endpoint": "https://custom.api/v1/chat/completions",
            "ApiKey": "sk-user",
            "Model": "custom-model"
          },
          "Subtitle": {
            "FontSize": 32
          }
        }
        """;

        var cached = System.Text.Json.JsonSerializer.Deserialize<SubtitleOptions>(legacyJson)!;
        Assert.Equal(0, cached.SchemaVersion);

        var template = new SubtitleOptions();
        template.Normalize();

        bool migrated = SubtitleOptions.MigrateFromTemplate(cached, template);

        Assert.True(migrated);
        Assert.Equal(SubtitleOptions.CurrentSchemaVersion, cached.SchemaVersion);
        Assert.Equal(180, cached.Audio.TargetBufferMs);
        Assert.Equal(900, cached.Audio.MaxBufferMs);
        // User-customized fields must remain intact
        Assert.Equal(-150, cached.Audio.AudioSyncOffsetMs);
        Assert.Equal("ja", cached.Speech.Language);
        Assert.True(cached.Speech.StreamingPreview);
        Assert.Equal("https://custom.api/v1/chat/completions", cached.Translation.Endpoint);
        Assert.Equal("sk-user", cached.Translation.ApiKey);
        Assert.Equal("custom-model", cached.Translation.Model);
        Assert.Equal(32, cached.Subtitle.FontSize);

        // Once at CurrentSchemaVersion, subsequent runs must NOT overwrite intentional user buffer tweaks
        cached.Audio.MaxBufferMs = 600;
        Assert.False(SubtitleOptions.MigrateFromTemplate(cached, template));
        Assert.Equal(600, cached.Audio.MaxBufferMs);
    }

    [Fact]
    public void SubtitleOptionsStore_EncryptsApiKeyAtRestWithDpapi_AndMigratesLegacyPlaintext()
    {
        var fileName = $"test-subtitle-{Guid.NewGuid():N}.json";
        var fullPath = CacheStore.PathFor(fileName);
        try
        {
            // 1. Save plaintext key in memory -> disk file must contain dpapi: ciphertext, memory remains plaintext
            var options = new SubtitleOptions();
            options.Translation.ApiKey = "sk-secret-token-123";
            SubtitleOptionsStore.Save(options, fileName);

            Assert.Equal("sk-secret-token-123", options.Translation.ApiKey);
            var rawJson = File.ReadAllText(fullPath);
            Assert.DoesNotContain("sk-secret-token-123", rawJson, StringComparison.Ordinal);
            Assert.Contains("dpapi:", rawJson, StringComparison.Ordinal);

            var loaded = SubtitleOptionsStore.Load(fileName);
            Assert.Equal("sk-secret-token-123", loaded.Translation.ApiKey);

            // 2. Simulate legacy plaintext file on disk -> Load returns plaintext and re-encrypts disk file
            var legacyJson = """
                {
                  "SchemaVersion": 2,
                  "Translation": {
                    "ApiKey": "sk-legacy-plain"
                  }
                }
                """;
            File.WriteAllText(fullPath, legacyJson);

            var migrated = SubtitleOptionsStore.Load(fileName);
            Assert.Equal("sk-legacy-plain", migrated.Translation.ApiKey);
            var migratedDisk = File.ReadAllText(fullPath);
            Assert.DoesNotContain("sk-legacy-plain", migratedDisk, StringComparison.Ordinal);
            Assert.Contains("dpapi:", migratedDisk, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(fullPath))
                File.Delete(fullPath);
        }
    }
}
