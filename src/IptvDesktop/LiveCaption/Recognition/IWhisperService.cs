namespace IptvDesktop.LiveCaption.Recognition;

public interface IWhisperService : IDisposable
{
    bool IsLoaded { get; }
    void LoadModel();
    Task<RecognitionResult> RecognizeAsync(float[] audio16KMono, string? language, CancellationToken cancellationToken);
}
