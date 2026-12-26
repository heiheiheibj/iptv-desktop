using System.Diagnostics;
using IptvDesktop.Models;
using IptvDesktop.Services;
using IptvDesktop.Tests.Subtitle;

namespace IptvDesktop.Tests.Recording;

public sealed class LocalRecordingTests
{
    [IntegrationFact(recording: true)]
    [Trait("Category", "Integration")]
    public async Task LocalTransportStream_WritesPlayablePacketsForTwoSuccessiveSchedules()
    {
        var root = Directory.CreateTempSubdirectory("iptv-record-test-");
        try
        {
            var source = Path.Combine(root.FullName, "test.ts");
            var generate = new ProcessStartInfo(RecordingService.FindFfmpegExecutable()!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25",
                    "-t", "12", "-c:v", "mpeg2video", "-f", "mpegts", source }
            };
            using (var process = Process.Start(generate)!)
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Equal(0, process.ExitCode);
            }

            using var service = new RecordingService();
            for (int n = 0; n < 2; n++)
            {
                var end = DateTimeOffset.UtcNow.AddMinutes(1);
                var channel = new Channel { Name = $"test-{n}", Url = new Uri(source).AbsoluteUri };
                var finished = new TaskCompletionSource<RecordingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Ended(RecordingResult value) => finished.TrySetResult(value);
                service.RecordingEnded += Ended;
                service.Start(channel, root.FullName, scheduledTaskId: $"schedule-{n}", plannedDurationMinutes: 1,
                    plannedEndUtc: end);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
                while (service.IsRecording && service.CurrentFileBytes < 188 * 100)
                    await Task.Delay(100, deadline.Token);
                if (service.CurrentSessionDirectory is { } dir)
                {
                    var state = RecordingSessionStore.Load(dir);
                    Assert.Equal(end, state?.PlannedEndUtc);
                    Assert.Equal($"schedule-{n}", state?.ScheduledTaskId);
                }
                var result = service.Stop() ?? await finished.Task.WaitAsync(deadline.Token);
                service.RecordingEnded -= Ended;
                Assert.True(result.FileBytes > 0);
                Assert.Equal(0, result.FileBytes % 188);
                Assert.Equal(channel.Name, result.ChannelName);
                Assert.NotNull(TsPtsProbe.ReadRange(result.VideoFilePath));
            }
        }
        finally { root.Delete(recursive: true); }
    }
}
