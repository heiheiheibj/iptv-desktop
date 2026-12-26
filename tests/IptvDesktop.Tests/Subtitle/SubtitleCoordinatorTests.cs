using System.Reflection;
using System.Windows.Forms;
using IptvDesktop.Audio;
using IptvDesktop.Config;
using IptvDesktop.Subtitle;

namespace IptvDesktop.Tests.Subtitle;

public class SubtitleCoordinatorTests
{
    [Fact]
    public void Coordinator_IncrementsGenerationId_OnChannelSwitchAndStop()
    {
        using var audio = new VlcAudioOutput(new SubtitleOptions.AudioOptions());
        using var form = new SubtitleForm(new SubtitleOptions.SubtitleDisplayOptions());
        using var coord = new SubtitleCoordinator(new SubtitleOptions(), audio, form);

        long g0 = coord.CurrentGenerationId;
        coord.OnChannelSwitching();
        long g1 = coord.CurrentGenerationId;
        coord.OnStopped();
        long g2 = coord.CurrentGenerationId;

        Assert.True(g1 > g0);
        Assert.True(g2 > g1);
    }

    [Fact]
    public void SubtitleForm_SupportsClickThroughToggle_AndClearHidesText()
    {
        using var form = new SubtitleForm(new SubtitleOptions.SubtitleDisplayOptions
        {
            FontSize = 24,
            ClickThrough = true,
            MinDisplayMs = 2500,
            MaxDisplayMs = 6000
        });

        Assert.True(form.ClickThrough);
        form.SetClickThrough(false);
        Assert.False(form.ClickThrough);

        form.ShowSubtitle("今天天气晴朗。");
        var label = GetPrivateField<Label>(form, "_label");
        Assert.Equal("今天天气晴朗。", label.Text);

        form.ClearSubtitle();
        Assert.Equal(string.Empty, label.Text);
        Assert.False(form.Visible);
    }

    [Fact]
    public void SubtitleForm_CalledFromBackgroundThread_MarshalsToUiMessagePump()
    {
        Exception? uiEx = null;
        string? observedText = null;
        bool? observedVisible = null;

        var sta = new Thread(() =>
        {
            try
            {
                using var ctx = new WindowsFormsSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(ctx);
                using var form = new SubtitleForm(new SubtitleOptions.SubtitleDisplayOptions
                {
                    FontSize = 24,
                    ClickThrough = true
                });
                Assert.True(form.IsHandleCreated);

                using var timer = new System.Windows.Forms.Timer { Interval = 100 };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    _ = Task.Run(() => form.ShowSubtitle("今天天气晴朗温暖。"));
                };
                using var closeTimer = new System.Windows.Forms.Timer { Interval = 500 };
                closeTimer.Tick += (_, _) =>
                {
                    closeTimer.Stop();
                    var label = GetPrivateField<Label>(form, "_label");
                    observedText = label.Text;
                    observedVisible = form.Visible;
                    Application.ExitThread();
                };
                timer.Start();
                closeTimer.Start();
                Application.Run();
            }
            catch (Exception ex)
            {
                uiEx = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(5000));
        Assert.Null(uiEx);
        Assert.Equal("今天天气晴朗温暖。", observedText);
        Assert.True(observedVisible);
    }

    [Fact]
    public void SubtitleForm_SavingSettingsWithSameFont_KeepsAnchorTimerAndRenderingUsable()
    {
        var options = new SubtitleOptions.SubtitleDisplayOptions { FontSize = 24 };
        using var form = new SubtitleForm(options);
        var label = GetPrivateField<Label>(form, "_label");
        foreach (var width in new[] { 1280, 720, 720, 1920, 1280 })
        {
            var bounds = new System.Drawing.Rectangle(0, 0, width, 720);
            form.UpdateAnchorBounds(bounds);
            options.ShowBilingual = !options.ShowBilingual;
            form.ApplyOptions(options);
            form.UpdateAnchorBounds(bounds);
            form.UpdateAnchorBounds(bounds);
            Assert.True(label.Font.GetHeight() > 0);
            Assert.Equal(SubtitleForm.ComputeEffectiveFontSize(options.FontSize, width), label.Font.Size);
        }
    }

    [Fact]
    public void SubtitleForm_ScalesFontDownInWindowedMode_AndUsesFullSizeInFullscreen()
    {
        Assert.Equal(24, SubtitleForm.ComputeEffectiveFontSize(24, 1280));
        Assert.Equal(24, SubtitleForm.ComputeEffectiveFontSize(24, 1920));
        int windowed = SubtitleForm.ComputeEffectiveFontSize(24, 720);
        Assert.InRange(windowed, 15, 18);
    }

    [Fact]
    public void SubtitleOptions_RoutesEnglishToBaseEn_AndJapaneseKoreanToSmall()
    {
        var speech = new SubtitleOptions.SpeechOptions();
        speech.Language = "en";
        Assert.Equal("Models/ggml-base.en.bin", speech.GetEffectiveModelPath());

        speech.Language = "ja";
        Assert.Equal("Models/ggml-small.bin", speech.GetEffectiveModelPath());

        speech.Language = "ko";
        Assert.Equal("Models/ggml-small.bin", speech.GetEffectiveModelPath());
    }

    [Fact]
    public void SubtitleOptions_DetectsMissingModelsForLiteMode()
    {
        var opts = new SubtitleOptions();
        opts.Speech.ModelPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.bin");
        opts.Speech.MultilingualModelPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.bin");
        opts.Speech.CantoneseModelPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.bin");

        Assert.False(SubtitleOptions.IsSubtitleFeatureAvailable(opts));
        Assert.False(SubtitleOptions.HasModelForLanguage(opts, "en"));
        Assert.False(SubtitleOptions.HasModelForLanguage(opts, "ja"));

        using var panel = new IptvDesktop.Controls.PlayerPanel();
        panel.SetCaptionButtonVisible(false);
        var btn = GetPrivateField<Button>(panel, "_btnCaption");
        Assert.False(btn.Visible);
    }

    [Fact]
    public void HttpTranslator_BuildsLanguageSpecificSystemPrompts()
    {
        Assert.Contains("日文", IptvDesktop.Translation.HttpTranslator.BuildSystemPrompt("ja"));
        Assert.Contains("韩文", IptvDesktop.Translation.HttpTranslator.BuildSystemPrompt("ko"));
        Assert.Contains("英文", IptvDesktop.Translation.HttpTranslator.BuildSystemPrompt("en"));
    }

    [IntegrationFact("ggml-small.bin")]
    [Trait("Category", "Integration")]
    public async Task WhisperService_LoadsSmallMultilingualModel_WhenLanguageIsJapanese()
    {
        var smallPath = Path.Combine(IntegrationFactAttribute.Root, "Models", "ggml-small.bin");
        var speech = new SubtitleOptions.SpeechOptions
        {
            Language = "ja",
            MultilingualModelPath = smallPath,
            WhisperThreads = 4
        };
        using var whisper = new IptvDesktop.Speech.WhisperService(speech);
        await whisper.EnsureLoadedAsync();
        Assert.True(whisper.IsLoaded);
    }

    private static T GetPrivateField<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        return Assert.IsType<T>(field!.GetValue(target));
    }
}
