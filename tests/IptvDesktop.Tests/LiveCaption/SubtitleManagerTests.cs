using System.Diagnostics;
using IptvDesktop.LiveCaption.Caption;
using IptvDesktop.LiveCaption.Recognition;
using Xunit;

namespace IptvDesktop.Tests.LiveCaption;

public class SubtitleManagerTests
{
    [Fact]
    public void OldGenerationIsDiscardedAfterChannelSwitch()
    {
        var manager = new SubtitleManager(displayMilliseconds: 0, delayMilliseconds: 0);
        manager.SetGeneration(1);
        manager.Enqueue(new CaptionSegment { GenerationId = 1, SourceText = "旧频道" });
        manager.SetGeneration(2);
        CaptionSegment? shown = null;
        manager.SubtitleReady += s => shown = s;
        manager.Pump();
        Assert.Null(shown);

        manager.Enqueue(new CaptionSegment { GenerationId = 2, SourceText = "新频道" });
        Thread.Sleep(20);
        manager.Pump();
        Assert.NotNull(shown);
        Assert.Equal("新频道", shown!.SourceText);
    }

    [Fact]
    public void Buffer_EmitsOnPunctuation()
    {
        var buffer = new CaptionSentenceBuffer(maxWaitMilliseconds: 10000, maxCharacters: 300);
        var result = new RecognitionResult { Language = "ja", Text = "今日は晴天です。", StartTimestamp = 0, EndTimestamp = 1000 };
        var segment = buffer.Append("今日は晴天です。", result, 1, Stopwatch.GetTimestamp());
        Assert.NotNull(segment);
        Assert.Equal("今日は晴天です。", segment!.SourceText);
    }
}
