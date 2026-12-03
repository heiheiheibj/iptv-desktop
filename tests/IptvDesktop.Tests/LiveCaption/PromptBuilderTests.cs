using IptvDesktop.LiveCaption.Translation;
using Xunit;

namespace IptvDesktop.Tests.LiveCaption;

public class PromptBuilderTests
{
    [Fact]
    public void Build_UsesOfficialInstructionAndFullTargetName()
    {
        string prompt = PromptBuilder.Build("Hello");
        Assert.Equal("将以下文本翻译为简体中文，注意只需要输出翻译后的结果，不要额外解释：\n\nHello", prompt);
    }

    [Fact]
    public void Build_DoesNotAddSystemPrompt()
    {
        string prompt = PromptBuilder.Build("こんにちは");
        Assert.DoesNotContain("system", prompt, StringComparison.OrdinalIgnoreCase);
    }
}
