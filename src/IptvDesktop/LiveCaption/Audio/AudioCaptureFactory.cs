using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace IptvDesktop.LiveCaption.Audio;

public enum AudioCaptureMode { Auto, EndpointLoopback, ProcessLoopback }

/// <summary>Selects an audio capture implementation without assuming Process Loopback support.</summary>
public static class AudioCaptureFactory
{
    public static AudioCaptureService Create(AudioCaptureMode mode, AudioPipeline pipeline, MMDevice? device = null)
    {
        switch (mode)
        {
            case AudioCaptureMode.ProcessLoopback:
                if (!IsWindows11OrLater())
                    return CreateWithNotice(AudioCaptureMode.EndpointLoopback, pipeline, device,
                        "Windows 10 2004 不保证支持 Process Loopback，已回退 Endpoint Loopback");
                return CreateWithNotice(AudioCaptureMode.EndpointLoopback, pipeline, device,
                    "Process Loopback 尚未查证并实现，已回退 Endpoint Loopback");
            case AudioCaptureMode.Auto:
            case AudioCaptureMode.EndpointLoopback:
                return new AudioCaptureService(pipeline, device);
            default:
                throw new ArgumentOutOfRangeException(nameof(mode));
        }
    }

    private static AudioCaptureService CreateWithNotice(AudioCaptureMode _, AudioPipeline pipeline, MMDevice? device, string message)
    {
        var service = new AudioCaptureService(pipeline, device);
        service.RaiseError(message);
        return service;
    }

    private static bool IsWindows11OrLater()
    {
        var v = Environment.OSVersion.Version;
        return v.Major > 10 || (v.Major == 10 && v.Build >= 22000);
    }
}
