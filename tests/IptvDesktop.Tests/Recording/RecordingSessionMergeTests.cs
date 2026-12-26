using System.Reflection;
using IptvDesktop.Controls;
using IptvDesktop.Controllers;
using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Tests.Recording;

/// <summary>不依赖 VLC 的会话合并闭环测试：直接构造会话目录 + 假 TS/SRT 数据。</summary>
public class RecordingSessionMergeTests
{
    private static byte[] TsPacket(byte marker)
    {
        var p = new byte[TsSegmentMerger.TsPacketSize];
        Array.Fill(p, (byte)0x47);
        p[1] = marker;
        return p;
    }

    [Fact]
    public void SealRecoveredSegment_TrimsAndUpdatesLedger()
    {
        var root = Path.Combine(Path.GetTempPath(), "iptv-seal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var channel = new Channel { Name = "BBC", Url = "http://x" };
            var dir = RecordingSessionStore.CreateSession(root, channel, "k", Path.Combine(root, "out.ts"), DateTime.Now,
                ScheduledPostAction.ShutdownPc, "t1");
            var state = RecordingSessionStore.Load(dir)!;
            state.Segments.Add(new RecordingSegmentInfo { File = "seg-001.ts", Srt = "seg-001.srt", Bytes = 188 * 3 + 7, WallDurationMs = 60_000 });
            var ts = Path.Combine(dir, "seg-001.ts");
            File.WriteAllBytes(ts, TsPacket(1).Concat(TsPacket(2)).Concat(TsPacket(3)).Concat(new byte[7]).ToArray());
            RecordingSessionStore.TrySave(dir, state);

            RecordingService.SealRecoveredSegment(dir, state);

            Assert.Equal(188 * 3, new FileInfo(ts).Length);
            Assert.Equal(188 * 3, state.Segments[0].Bytes);
            Assert.Equal(ScheduledPostAction.ShutdownPc, state.OriginalPostAction);
            Assert.Equal(RecordingSessionStatus.Interrupted, state.Status);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DiscardRecoveredSession_RemovesSessionDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "iptv-discard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dir = RecordingSessionStore.CreateSession(root, new Channel { Name = "x", Url = "http://x" }, "k",
                Path.Combine(root, "out.ts"), DateTime.Now, ScheduledPostAction.None, null);
            var state = RecordingSessionStore.Load(dir)!;
            Assert.True(Directory.Exists(dir));

            var service = new RecordingService();
            service.SetRecordingRoot(root);
            service.DiscardRecoveredSession(state.SessionId);
            service.Dispose();
            Assert.False(Directory.Exists(dir));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void TryRemuxToMp4_WithMp4Input_ReturnsNullAndKeepsFile()
    {
        // 修复 P0-2：输入输出同名会损坏/删掉成品 MP4
        var dir = Path.Combine(Path.GetTempPath(), "iptv-mp4-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var mp4 = Path.Combine(dir, "out.mp4");
            File.WriteAllBytes(mp4, new byte[] { 1, 2, 3 });
            Assert.Null(RecordingService.TryRemuxToMp4(mp4));
            Assert.True(File.Exists(mp4));
            Assert.Equal(3, new FileInfo(mp4).Length);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void SaveRecoveredSession_WithMissingSegment_KeepsSessionAndThrows()
    {
        // 修复 P1：分段缺失不能静默产出空文件、不能删会话现场
        var root = Path.Combine(Path.GetTempPath(), "iptv-missing-seg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var channel = new Channel { Name = "x", Url = "http://x" };
            var dir = RecordingSessionStore.CreateSession(root, channel, "k", Path.Combine(root, "out.ts"), DateTime.Now,
                ScheduledPostAction.None, null);
            var state = RecordingSessionStore.Load(dir)!;
            state.Segments.Add(new RecordingSegmentInfo { File = "seg-001.ts", Srt = "seg-001.srt", Bytes = 188, WallDurationMs = 1000 });
            File.WriteAllBytes(Path.Combine(dir, "seg-001.ts"), new byte[188]);
            state.Segments.Add(new RecordingSegmentInfo { File = "seg-002.ts", Srt = "seg-002.srt", Bytes = 188, WallDurationMs = 1000 });
            // seg-002.ts 故意不落盘
            RecordingSessionStore.TrySave(dir, state);

            var service = new RecordingService();
            service.SetRecordingRoot(root);
            Assert.Throws<FileNotFoundException>(() => service.SaveRecoveredSession(state.SessionId));
            service.Dispose();

            Assert.True(Directory.Exists(dir), "合并失败必须保留会话现场");
            Assert.Empty(Directory.GetFiles(root, "out.ts"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void SaveRecoveredSession_ConvertToMp4MultiSegments_ProducesOnePlayableFileAndCombinedSrt()
    {
        // 修复 P0-2：多段 + ConvertToMp4 时直接产出单一 .mp4（或 FFmpeg 不可用时回退 .ts），
        // 不允许二次 remux 把成品删掉，也不能留下空文件。
        var root = Path.Combine(Path.GetTempPath(), "iptv-mp4-merge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dir = RecordingSessionStore.CreateSession(root,
                new Channel { Name = "BBC", Url = "http://x" }, "k", Path.Combine(root, "out.ts"), DateTime.Now,
                ScheduledPostAction.None, null);
            var state = RecordingSessionStore.Load(dir)!;
            for (var i = 1; i <= 2; i++)
            {
                var name = $"seg-{i:000}";
                state.Segments.Add(new RecordingSegmentInfo
                {
                    File = name + ".ts", Srt = name + ".srt", Bytes = 188,
                    WallDurationMs = 1000, VideoDurationMs = 1000
                });
                File.WriteAllBytes(Path.Combine(dir, name + ".ts"), TsPacket((byte)i));
                File.WriteAllText(Path.Combine(dir, name + ".srt"),
                    $"1\n00:00:00,000 --> 00:00:00,900\nseg{i}\n\n");
            }
            RecordingSessionStore.TrySave(dir, state);

            var service = new RecordingService { ConvertToMp4 = true };
            service.SetRecordingRoot(root);
            var result = service.SaveRecoveredSession(state.SessionId);
            service.Dispose();

            Assert.NotNull(result);
            Assert.True(File.Exists(result!.VideoFilePath), "成品文件必须存在");
            Assert.True(new FileInfo(result.VideoFilePath).Length > 0, "成品文件不能为空");
            Assert.True(result.VideoFilePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
                        result.VideoFilePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(result.SubtitleFilePath);
            Assert.True(File.Exists(result.SubtitleFilePath!), "合并字幕必须存在");
            var srt = File.ReadAllText(result.SubtitleFilePath!);
            Assert.Contains("seg1", srt);
            Assert.Contains("seg2", srt);
            Assert.False(Directory.Exists(dir), "成功合并后应清理会话目录");
            Assert.Empty(Directory.GetFiles(root, "*.merging.tmp"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void GetSessionRecordedBytes_SumsActualFiles_IgnoresStaleLedgerBytes()
    {
        // 修复 P1：续录前磁盘检查必须计入之前所有分段的真实大小
        var root = Path.Combine(Path.GetTempPath(), "iptv-resume-bytes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dir = RecordingSessionStore.CreateSession(root,
                new Channel { Name = "x", Url = "http://x" }, "k", Path.Combine(root, "out.ts"), DateTime.Now,
                ScheduledPostAction.None, null);
            var state = RecordingSessionStore.Load(dir)!;
            state.Segments.Add(new RecordingSegmentInfo { File = "seg-001.ts", Bytes = 188 });
            state.Segments.Add(new RecordingSegmentInfo { File = "seg-002.ts", Bytes = 188 });
            File.WriteAllBytes(Path.Combine(dir, "seg-001.ts"), new byte[188 * 2]);
            File.WriteAllBytes(Path.Combine(dir, "seg-002.ts"), new byte[188 * 3]);
            RecordingSessionStore.TrySave(dir, state);

            var service = new RecordingService();
            service.SetRecordingRoot(root);
            Assert.Equal(188L * 5, service.GetSessionRecordedBytes(state.SessionId));
            service.Dispose();
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void TryRemuxToMp4_WhenNoFfmpeg_ReturnsNullAndKeepsTs()
    {
        var root = Path.Combine(Path.GetTempPath(), "iptv-remux-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var ts = Path.Combine(root, "out.ts");
            File.WriteAllBytes(ts, TsPacket(1));
            // 不假设本机是否装了 FFmpeg：只验证失败或未安装时原 .ts 不被删除
            var result = RecordingService.TryRemuxToMp4(ts);
            if (result is null)
                Assert.True(File.Exists(ts));
            else
                Assert.False(File.Exists(ts));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Controller_SaveRecoveredSession_WithMissingSegment_ReturnsNullInsteadOfThrowing()
    {
        var root = Path.Combine(Path.GetTempPath(), "iptv-ctrl-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dir = RecordingSessionStore.CreateSession(
                root,
                new Channel { Name = "BBC", Url = "http://x" },
                "k",
                Path.Combine(root, "out.ts"),
                DateTime.Now,
                ScheduledPostAction.None,
                null);
            var state = RecordingSessionStore.Load(dir)!;
            state.Segments.Add(new RecordingSegmentInfo { File = "seg-001.ts", Bytes = 188, WallDurationMs = 1000 });
            // seg-001.ts 已被删除/不存在
            RecordingSessionStore.TrySave(dir, state);

            using var owner = new System.Windows.Forms.Form();
            using var panel = new IptvDesktop.Controls.PlayerPanel();
            string? status = null;
            using var controller = new IptvDesktop.Controllers.RecordingController(
                owner,
                panel,
                (msg, _, _) => status = msg);
            controller.SetDirectory(root);

            var result = controller.SaveRecoveredSession(state.SessionId);

            Assert.Null(result);
            Assert.NotNull(status);
            Assert.Contains("保存中断录像失败", status);
            Assert.True(Directory.Exists(dir));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void AppendSubtitle_FlushWritesSrtBeforeStop()
    {
        // P2-5：崩溃前字幕必须已落盘，不能等 Stop() 才写
        var root = Path.Combine(Path.GetTempPath(), "iptv-srt-flush-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var srtPath = Path.Combine(root, "seg-001.srt");
            using var service = new RecordingService();
            SetPrivate(service, "_segmentSrtPath", srtPath);
            SetPrivate(service, "_isRecording", true);

            service.AppendSubtitle("崩溃前字幕");
            service.FlushSubtitlesIfNeeded(force: true);

            Assert.True(File.Exists(srtPath));
            Assert.Contains("崩溃前字幕", File.ReadAllText(srtPath));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void RollbackSegmentOnPlayFailure_RemovesPhantomSegmentAndMarksInterrupted()
    {
        // P1-2：Play 失败后账本不能留下未落地的分段
        var root = Path.Combine(Path.GetTempPath(), "iptv-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dir = RecordingSessionStore.CreateSession(root,
                new Channel { Name = "x", Url = "http://x" }, "k", Path.Combine(root, "out.ts"), DateTime.Now,
                ScheduledPostAction.None, null);
            var state = RecordingSessionStore.Load(dir)!;
            state.Segments.Add(new RecordingSegmentInfo { File = "seg-001.ts", Bytes = 188 });
            state.Segments.Add(new RecordingSegmentInfo { File = "seg-002.ts", Bytes = 0 });
            File.WriteAllBytes(Path.Combine(dir, "seg-001.ts"), TsPacket(1));
            File.WriteAllBytes(Path.Combine(dir, "seg-002.ts"), Array.Empty<byte>());
            RecordingSessionStore.TrySave(dir, state);

            RecordingService.RollbackSegmentOnPlayFailure(dir, "seg-002.ts", state);

            Assert.Single(state.Segments);
            Assert.Equal("seg-001.ts", state.Segments[0].File);
            Assert.Equal(RecordingSessionStatus.Interrupted, state.Status);
            Assert.False(File.Exists(Path.Combine(dir, "seg-002.ts")));
            Assert.Equal(RecordingSessionStatus.Interrupted, RecordingSessionStore.Load(dir)!.Status);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void SaveRecoveredSession_ConvertToMp4Fallback_AvoidsExistingTs()
    {
        // P2-4：concat 失败回退 .ts 时，同名 .ts 已存在不能让 Move 抛异常
        var root = Path.Combine(Path.GetTempPath(), "iptv-ts-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var occupiedTs = Path.Combine(root, "out.ts");
            File.WriteAllText(occupiedTs, "occupied");
            var dir = RecordingSessionStore.CreateSession(root,
                new Channel { Name = "fb", Url = "http://x" }, "k", occupiedTs, DateTime.Now,
                ScheduledPostAction.None, null);
            var state = RecordingSessionStore.Load(dir)!;
            for (var i = 1; i <= 2; i++)
            {
                state.Segments.Add(new RecordingSegmentInfo
                {
                    File = $"seg-{i:000}.ts", Bytes = 188, WallDurationMs = 1000, VideoDurationMs = 1000
                });
                File.WriteAllBytes(Path.Combine(dir, $"seg-{i:000}.ts"), TsPacket((byte)i));
            }
            RecordingSessionStore.TrySave(dir, state);

            using var service = new RecordingService { ConvertToMp4 = true };
            service.SetRecordingRoot(root);
            var result = service.SaveRecoveredSession(state.SessionId);

            Assert.NotNull(result);
            Assert.True(File.Exists(result!.VideoFilePath));
            Assert.NotEqual(occupiedTs, result.VideoFilePath, StringComparer.OrdinalIgnoreCase);
            Assert.Equal("occupied", File.ReadAllText(occupiedTs));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Stop_ClearsTimedStopState()
    {
        // P1-1：定时/续录结束后不能把倒计时遗留到下一场手动录像
        using var owner = new Form();
        using var panel = new PlayerPanel();
        using var controller = new RecordingController(owner, panel, (_, _, _) => { });
        controller.SetTimedStopMinutes(18);
        var timer = Assert.IsType<RecordingStopTimer>(GetPrivate<RecordingStopTimer>(controller, "_stopTimer"));
        Assert.Equal(18, timer.PresetMinutes);

        var result = controller.Stop(silentIfIdle: true);

        Assert.Null(result);
        Assert.Equal(0, timer.PresetMinutes);
        Assert.Null(timer.Duration);
        Assert.Null(timer.PlannedEndUtc);
        Assert.Null(GetPrivate<object>(controller, "_scheduledCompletionCallback"));
        Assert.Null(GetPrivate<object>(controller, "_resumeCompletionCallback"));
    }

    private static void SetPrivate(object target, string field, object? value)
        => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);

    private static T? GetPrivate<T>(object target, string field)
        => (T?)target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(target);
}
