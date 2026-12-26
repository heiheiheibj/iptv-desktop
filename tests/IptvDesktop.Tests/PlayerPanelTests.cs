using System.Reflection;
using System.Windows.Forms;
using IptvDesktop.Controls;
using IptvDesktop.UI;

namespace IptvDesktop.Tests;

public class PlayerPanelTests
{
    [Fact]
    public void SetPlaybackFault_ShowsInOsdOnlyWhenFullscreen_AndRestoresAfterVolumeOsd()
    {
        using var panel = new PlayerPanel();
        var osd = GetPrivateField<Label>(panel, "_osd");
        var osdTimer = GetPrivateField<System.Windows.Forms.Timer>(panel, "_osdTimer");

        // 非全屏时不占用底部 OSD
        panel.SetPlaybackFault("网络接收中断，画面已停滞", isFatal: false);
        Assert.False(osd.Visible);

        // 进入全屏时立即在音量 OSD 位置显示故障信息
        panel.SetFullscreenMode(true);
        Assert.True(osd.Visible);
        Assert.Contains("网络接收中断", osd.Text);

        // 调节音量时临时显示音量，计时器到期后自动恢复故障提示
        panel.ShowOsd("音量：80%");
        Assert.True(osd.Visible);
        Assert.Equal("音量：80%", osd.Text);
        Assert.True(osdTimer.Enabled);

        InvokeTimerTick(osdTimer);
        Assert.True(osd.Visible);
        Assert.Contains("网络接收中断", osd.Text);

        // 网络恢复后切换为短暂恢复提示
        panel.SetPlaybackFault(null, isFatal: false, notifyRecovery: true);
        Assert.True(osd.Visible);
        Assert.Contains("恢复", osd.Text);

        // 退出全屏隐藏 OSD
        panel.SetFullscreenMode(false);
        Assert.False(osd.Visible);
    }

    [Fact]
    public void ApplyTheme_KeepsFullscreenButtonColorsAcrossThemeSwitches()
    {
        using var panel = new PlayerPanel();
        var full = GetPrivateField<Button>(panel, "_btnFullscreen");
        var original = Theme.Current;
        try
        {
            foreach (var id in new[] { "dark", "black", "light", "dark" })
            {
                var previous = Theme.Current;
                Theme.Apply(Theme.BuiltIn.First(p => p.Id == id));
                Theme.ApplyToTree(panel, previous);

                Assert.Equal(Theme.PlayerControl, full.BackColor);
                Assert.Equal(Theme.PlayerText, full.ForeColor);
                Assert.Equal(Theme.PlayerBorder, full.FlatAppearance.BorderColor);
                Assert.Equal(Theme.PlayerControlHover, full.FlatAppearance.MouseOverBackColor);
            }
        }
        finally
        {
            var previous = Theme.Current;
            Theme.Apply(original);
            Theme.ApplyToTree(panel, previous);
        }
    }

    private static T GetPrivateField<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        return Assert.IsType<T>(field!.GetValue(target));
    }

    private static void InvokeTimerTick(System.Windows.Forms.Timer timer)
    {
        var method = typeof(System.Windows.Forms.Timer).GetMethod("OnTick", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        method!.Invoke(timer, new object[] { EventArgs.Empty });
    }

    [Fact]
    public void PlayerPanel_DefaultNetworkCaching_IsThreeSecondsAndClamped()
    {
        Assert.Equal(3000, IptvDesktop.Services.PlayerService.DefaultNetworkCachingMs);
        using var panel = new PlayerPanel();
        var cacheBtn = GetPrivateField<Button>(panel, "_btnCache");
        Assert.Equal("缓冲 3s", cacheBtn.Text);

        panel.SetNetworkCachingMs(5000);
        Assert.Equal("缓冲 5s", cacheBtn.Text);

        var settings = new IptvDesktop.Models.AppSettings();
        Assert.Equal(3000, settings.NetworkCachingMs);
    }

    [Fact]
    public void PlayerPanel_SetRecordingState_UpdatesButtonAndNowPlayingPrefix()
    {
        using var panel = new PlayerPanel();
        var recordBtn = GetPrivateField<Button>(panel, "_btnRecord");
        var nowPlaying = GetPrivateField<Label>(panel, "_nowPlaying");
        panel.SetNowPlaying(new IptvDesktop.Models.Channel
        {
            Id = "cctv1",
            Name = "CCTV-1 综合",
            CountryCode = "CN",
            Url = "https://example.com/live.m3u8"
        });

        Assert.Equal("录像", recordBtn.Text);
        Assert.DoesNotContain("[● 正在录像]", nowPlaying.Text);

        panel.SetRecordingState(true, TimeSpan.FromSeconds(65));
        Assert.Equal("● 01:05", recordBtn.Text);
        Assert.StartsWith("[● 正在录像] ", nowPlaying.Text);

        panel.SetRecordingState(false, TimeSpan.Zero);
        Assert.Equal("录像", recordBtn.Text);
        Assert.DoesNotContain("[● 正在录像]", nowPlaying.Text);
    }

    [Fact]
    public void RecordingService_ResolveDirectoryAndBuildOutputFilePath_SanitizesAndAvoidsCollisions()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"iptv-rec-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.Equal(tempDir, IptvDesktop.Services.RecordingService.ResolveSaveDirectory($"  {tempDir}  "));
            Assert.False(string.IsNullOrWhiteSpace(IptvDesktop.Services.RecordingService.ResolveSaveDirectory(null)));

            var stamp = new DateTime(2026, 12, 5, 19, 30, 0);
            var first = IptvDesktop.Services.RecordingService.BuildOutputFilePath(tempDir, "BBC:News/HD*?", stamp);
            Assert.EndsWith("BBC_News_HD___20261205-193000.ts", first);

            File.WriteAllText(first, "dummy");
            var second = IptvDesktop.Services.RecordingService.BuildOutputFilePath(tempDir, "BBC:News/HD*?", stamp);
            Assert.EndsWith("BBC_News_HD___20261205-193000_2.ts", second);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RecordingBadgeForm_UpdatesPillTextAndHandlesEmptyBounds()
    {
        using var owner = new Form { Width = 400, Height = 300, ShowInTaskbar = false };
        using var badge = new RecordingBadgeForm();

        badge.UpdateStatus(TimeSpan.FromSeconds(129), System.Drawing.Rectangle.Empty, owner);
        Assert.False(badge.Visible);

        owner.Show();
        try
        {
            badge.UpdateStatus(
                TimeSpan.FromSeconds(129),
                new System.Drawing.Rectangle(100, 100, 320, 180),
                owner);
            var text = GetPrivateField<string>(badge, "_text");
            Assert.Equal("正在录像 02:09", text);
            Assert.True(badge.Visible);

            badge.HideBadge();
            Assert.False(badge.Visible);
        }
        finally
        {
            owner.Close();
        }
    }

    [Fact]
    public void RecordingService_TrimLeadingAudioOnlyPrefix_AlignsFirstVideoFrame()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"iptv-trim-{Guid.NewGuid():N}.ts");
        try
        {
            static byte[] MakePacket(int pid, bool pusi, Action<byte[]>? fillPayload = null)
            {
                var pkt = new byte[188];
                Array.Fill(pkt, (byte)0xFF);
                pkt[0] = 0x47;
                pkt[1] = (byte)((pusi ? 0x40 : 0x00) | ((pid >> 8) & 0x1F));
                pkt[2] = (byte)(pid & 0xFF);
                pkt[3] = 0x10;
                fillPayload?.Invoke(pkt);
                return pkt;
            }

            var pat = MakePacket(0x0000, pusi: true, p =>
            {
                p[4] = 0x00; // pointer_field
                p[5] = 0x00; // table_id PAT
                p[6] = 0xB0;
                p[7] = 0x0D; // section_length = 13
                p[13] = 0x00; p[14] = 0x01; // program 1
                p[15] = 0xE0; p[16] = 0x20; // PMT PID = 0x0020 (32)
            });

            var pmt = MakePacket(0x0020, pusi: true, p =>
            {
                p[4] = 0x00; // pointer_field
                p[5] = 0x02; // table_id PMT
                p[6] = 0xB0;
                p[7] = 0x17; // section_length = 23 (ends at index 5+3+23-4 = 27)
                p[15] = 0xF0; p[16] = 0x00; // program_info_length = 0
                // ES 1: AAC audio PID 0x00C8
                p[17] = 0x0F; p[18] = 0xE0; p[19] = 0xC8; p[20] = 0xF0; p[21] = 0x00;
                // ES 2: H.264 video PID 0x0064
                p[22] = 0x1B; p[23] = 0xE0; p[24] = 0x64; p[25] = 0xF0; p[26] = 0x00;
            });

            using (var fs = File.Create(tempFile))
            {
                fs.Write(pat);
                fs.Write(pmt);
                for (int i = 0; i < 20; i++)
                    fs.Write(MakePacket(0x00C8, pusi: i == 0));
                fs.Write(MakePacket(0x0064, pusi: true));
                fs.Write(MakePacket(0x00C8, pusi: false));
            }

            long trimmed = IptvDesktop.Services.RecordingService.TrimLeadingAudioOnlyPrefix(tempFile);
            Assert.Equal(20 * 188, trimmed);

            var result = File.ReadAllBytes(tempFile);
            Assert.Equal(4 * 188, result.Length);
            Assert.Equal(0x0000, ((result[1] & 0x1F) << 8) | result[2]);
            Assert.Equal(0x0020, ((result[188 + 1] & 0x1F) << 8) | result[188 + 2]);
            Assert.Equal(0x0064, ((result[376 + 1] & 0x1F) << 8) | result[376 + 2]);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void OllamaLauncher_HasOfficialDownloadUrl()
    {
        Assert.Equal("https://ollama.com/download", IptvDesktop.Services.OllamaLauncher.DownloadUrl);
    }

    [Fact]
    public void RecordingService_BuildExplorerLocateArguments_SelectsFileWhenPresent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"iptv-exp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var videoFile = Path.Combine(tempDir, "demo.ts");
        try
        {
            Assert.Equal(
                $"\"{tempDir}\"",
                IptvDesktop.Services.RecordingService.BuildExplorerLocateArguments(videoFile, tempDir));

            File.WriteAllText(videoFile, "ts");
            Assert.Equal(
                $"/select,\"{videoFile}\"",
                IptvDesktop.Services.RecordingService.BuildExplorerLocateArguments(videoFile, tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void OllamaLauncher_HasConfiguredModel_MatchesWithOrWithoutLatestTag()
    {
        var models = new[] { "hy-mt3:latest", "qwen2.5:3b" };
        Assert.True(IptvDesktop.Services.OllamaLauncher.HasConfiguredModel(models, "hy-mt3"));
        Assert.True(IptvDesktop.Services.OllamaLauncher.HasConfiguredModel(models, "HY-MT3:LATEST"));
        Assert.True(IptvDesktop.Services.OllamaLauncher.HasConfiguredModel(models, "qwen2.5:3b"));
        Assert.False(IptvDesktop.Services.OllamaLauncher.HasConfiguredModel(models, "llama3:8b"));
    }

    [Fact]
    public void CatalogService_FindAlternateSource_PrefersOnlineAndSkipsTriedUrls()
    {
        var primary = new IptvDesktop.Models.Channel { Id = "nhk1", Name = "NHK World-Japan (1080p)", Url = "https://a.example/1.m3u8" };
        var offlineBackup = new IptvDesktop.Models.Channel { Id = "nhk2", Name = "NHK World-Japan HD", Url = "https://b.example/2.m3u8" };
        var onlineBackup = new IptvDesktop.Models.Channel { Id = "nhk3", Name = "NHK World-Japan (720p)", Url = "https://c.example/3.m3u8" };
        var other = new IptvDesktop.Models.Channel { Id = "bbc", Name = "BBC News", Url = "https://d.example/4.m3u8" };

        var all = new[] { primary, offlineBackup, onlineBackup, other };
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primary.Url };

        var pick = IptvDesktop.Services.CatalogService.FindAlternateSource(all, primary, tried, ch =>
            ch == offlineBackup
                ? new IptvDesktop.Models.CheckResult { Status = IptvDesktop.Models.CheckStatus.HttpError, HttpCode = 502 }
                : ch == onlineBackup
                    ? new IptvDesktop.Models.CheckResult { Status = IptvDesktop.Models.CheckStatus.Online, LatencyMs = 120 }
                    : null);

        Assert.NotNull(pick);
        Assert.Equal(onlineBackup.Url, pick!.Url);
    }

    [Fact]
    public void RecordingBadgeForm_DisplaysLiveWrittenBytesWhenPositive()
    {
        using var owner = new Form { Width = 400, Height = 300, ShowInTaskbar = false };
        using var badge = new RecordingBadgeForm();
        owner.Show();
        try
        {
            badge.UpdateStatus(
                TimeSpan.FromSeconds(65),
                1_572_864,
                new System.Drawing.Rectangle(100, 100, 320, 180),
                owner);
            var text = GetPrivateField<string>(badge, "_text");
            Assert.Equal("正在录像 01:05 · 1.5 MB", text);
        }
        finally
        {
            owner.Close();
        }
    }

    [Fact]
    public void SubtitleOptions_AudioBurstWatermarkAndBilingualDefaults()
    {
        var opts = new IptvDesktop.Config.SubtitleOptions();
        opts.Normalize();
        Assert.Equal(900, opts.Audio.MaxBufferMs);
        Assert.False(opts.Subtitle.ShowBilingual);
    }

    [Fact]
    public void ChannelListFilter_OnlyCustomImported_IgnoresCountryFilter()
    {
        var builtin = new IptvDesktop.Models.Channel { Id = "b1", Name = "CCTV-1", Country = "中国大陆地区", Url = "https://a/1.m3u8" };
        var custom = new IptvDesktop.Models.Channel { Id = "c1", Name = "My Tokyo TV", Country = "日本", Url = "https://a/2.m3u8", IsCustomImported = true };
        var criteria = new FilterCriteria { OnlyCustomImported = true };
        criteria.Countries.Add("中国大陆地区");

        var list = IptvDesktop.Services.ChannelListFilter.FilterAndSort(
            new[] { builtin, custom },
            new Dictionary<string, IptvDesktop.Models.CheckResult>(),
            criteria,
            null,
            true,
            CancellationToken.None);

        var single = Assert.Single(list);
        Assert.Equal("c1", single.Id);
    }

    [Fact]
    public void RecordingBadgeForm_DisplaysTimedStopTargetWhenConfigured()
    {
        using var owner = new Form { Width = 400, Height = 300, ShowInTaskbar = false };
        using var badge = new RecordingBadgeForm();
        owner.Show();
        try
        {
            badge.UpdateStatus(
                TimeSpan.FromSeconds(65),
                1_572_864,
                new System.Drawing.Rectangle(100, 100, 320, 180),
                owner,
                TimeSpan.FromMinutes(30));
            var text = GetPrivateField<string>(badge, "_text");
            Assert.Equal("正在录像 01:05/30:00 · 1.5 MB", text);
        }
        finally
        {
            owner.Close();
        }
    }

    [Fact]
    public void ScheduledRecordStore_ValidatesFutureStartTime_AndPopsDueTasksInOrder()
    {
        var now = new DateTime(2026, 12, 5, 22, 0, 0);
        Assert.False(IptvDesktop.Services.ScheduledRecordStore.TryValidateStartTime(now, now, out _));
        Assert.False(IptvDesktop.Services.ScheduledRecordStore.TryValidateStartTime(now.AddSeconds(-1), now, out _));
        Assert.True(IptvDesktop.Services.ScheduledRecordStore.TryValidateStartTime(now.AddSeconds(1), now, out _));

        var schedFile = $"test-sched-{Guid.NewGuid():N}.json";
        var schedPath = IptvDesktop.Services.CacheStore.PathFor(schedFile);
        try
        {
            var store = new IptvDesktop.Services.ScheduledRecordStore(schedFile);
            var laterTask = new IptvDesktop.Models.ScheduledRecordTask
            {
                Id = "t2",
                Channel = new IptvDesktop.Models.Channel { Id = "c2", Name = "Ch2", Url = "https://a/2.m3u8" },
                StartAtLocal = now.AddMinutes(10),
                DurationMinutes = 20,
                PostAction = IptvDesktop.Models.ScheduledPostAction.CloseApp
            };
            var earlierTask = new IptvDesktop.Models.ScheduledRecordTask
            {
                Id = "t1",
                Channel = new IptvDesktop.Models.Channel { Id = "c1", Name = "Ch1", Url = "https://a/1.m3u8" },
                StartAtLocal = now.AddMinutes(2),
                DurationMinutes = 8, // ends at +10, non-overlapping boundary with t2
                PostAction = IptvDesktop.Models.ScheduledPostAction.ShutdownPc
            };

            Assert.True(store.TryAddOrUpdate(laterTask, out _));
            Assert.True(store.TryAddOrUpdate(earlierTask, out _));
            Assert.Equal(2, store.Count);

            // Overlapping interval must be rejected with conflicting task reported
            var conflicting = new IptvDesktop.Models.ScheduledRecordTask
            {
                Id = "t3",
                Channel = new IptvDesktop.Models.Channel { Id = "c3", Name = "Ch3", Url = "https://a/3.m3u8" },
                StartAtLocal = now.AddMinutes(15),
                DurationMinutes = 10
            };
            Assert.False(store.TryAddOrUpdate(conflicting, out var conflict));
            Assert.Equal("t2", conflict?.Id);
            Assert.Equal(2, store.Count);

            // Updating an existing task against itself should succeed
            earlierTask.DurationMinutes = 7;
            Assert.True(store.TryAddOrUpdate(earlierTask, out _));

            Assert.Null(store.PopNextDue(now.AddMinutes(1)));
            var due = store.PopNextDue(now.AddMinutes(3));
            Assert.NotNull(due);
            Assert.Equal("t1", due!.Id);
            Assert.True(store.CompleteStarted(due));
            Assert.Equal(1, store.Count);

            Assert.True(store.Remove("t2"));
            Assert.Equal(0, store.Count);
        }
        finally
        {
            if (File.Exists(schedPath))
                File.Delete(schedPath);
        }
    }
}
