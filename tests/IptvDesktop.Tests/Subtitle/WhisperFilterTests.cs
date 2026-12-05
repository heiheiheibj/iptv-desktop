using IptvDesktop.Speech;

namespace IptvDesktop.Tests.Subtitle;

public class WhisperFilterTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    [InlineData("-")]
    [InlineData("a")]
    [InlineData("[BLANK_AUDIO]")]
    [InlineData("(music)")]
    [InlineData("[Applause]")]
    public void FilterEnglishText_DropsInvalidOrNoise(string input)
    {
        Assert.Equal(string.Empty, WhisperService.FilterEnglishText(input, null));
    }

    [Theory]
    [InlineData("Yes.")]
    [InlineData("No.")]
    [InlineData("Go!")]
    [InlineData("Stop!")]
    [InlineData("OK")]
    public void FilterEnglishText_PreservesValidShortUtterances(string input)
    {
        Assert.Equal(input, WhisperService.FilterEnglishText(input, null));
    }

    [Fact]
    public void FilterEnglishText_DropsImmediateDuplicateOnly()
    {
        Assert.Equal(string.Empty, WhisperService.FilterEnglishText("  Hello world. ", "Hello world."));
        Assert.Equal("New line.", WhisperService.FilterEnglishText("New line.", "Hello world."));
    }
}
