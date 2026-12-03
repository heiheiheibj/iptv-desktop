namespace IptvDesktop.LiveCaption.Infrastructure;

/// <summary>Lightweight counters for audio, ASR, translation and subtitle queues.</summary>
public sealed class CaptionDiagnostics
{
    private long _audioBlocks;
    private long _windows;
    private long _asrMilliseconds;
    private long _translationMilliseconds;
    private long _droppedWindows;
    private long _droppedTranslations;

    public void AudioBlock() => Interlocked.Increment(ref _audioBlocks);
    public void Window() => Interlocked.Increment(ref _windows);
    public void Asr(long milliseconds) => Interlocked.Add(ref _asrMilliseconds, milliseconds);
    public void Translation(long milliseconds) => Interlocked.Add(ref _translationMilliseconds, milliseconds);
    public void DroppedWindow() => Interlocked.Increment(ref _droppedWindows);
    public void DroppedTranslation() => Interlocked.Increment(ref _droppedTranslations);

    public object Snapshot() => new
    {
        AudioBlocks = Interlocked.Read(ref _audioBlocks),
        Windows = Interlocked.Read(ref _windows),
        AsrMilliseconds = Interlocked.Read(ref _asrMilliseconds),
        TranslationMilliseconds = Interlocked.Read(ref _translationMilliseconds),
        DroppedWindows = Interlocked.Read(ref _droppedWindows),
        DroppedTranslations = Interlocked.Read(ref _droppedTranslations),
    };
}
