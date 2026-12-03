namespace IptvDesktop.LiveCaption.Translation;

/// <summary>Official Hy-MT3 translation instruction. Target language must use its full Chinese name.</summary>
public static class PromptBuilder
{
    public static string Build(string sourceText, string targetLanguage = "简体中文") =>
        $"将以下文本翻译为{targetLanguage}，注意只需要输出翻译后的结果，不要额外解释：\n\n{sourceText}";
}
