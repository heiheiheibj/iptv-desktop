using System.Diagnostics;
using System.Text.Json;
using IptvDesktop.LiveCaption.Audio;
using IptvDesktop.LiveCaption.UI;

namespace LiveCaptionP1Probe;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            Application.Run(new ProbeForm(args.Contains("--auto")));
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(ProbeForm.EvidenceDir(), "probe_error.txt"), ex.ToString());
            throw;
        }
    }
}

internal sealed class ProbeForm : Form
{
    private readonly bool _auto;
    private readonly Panel _stage = new() { Dock = DockStyle.Top, Height = 280, BackColor = Color.FromArgb(12, 16, 28) };
    private readonly TextBox _captionBox = new() { Dock = DockStyle.Top, Text = "这是 P1 Overlay 测试字幕" };
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoSize = false, TextAlign = ContentAlignment.TopLeft };
    private readonly SubtitleOverlay _overlay = new();
    private readonly AudioPipeline _pipeline = new();
    private readonly System.Windows.Forms.Timer _followTimer = new() { Interval = 50 };
    private AudioCaptureService? _capture;
    private int _chunks;
    private long _samples;
    private readonly List<string> _errors = new();

    public ProbeForm(bool auto)
    {
        _auto = auto;
        Text = "LiveCaption P1 Probe";
        Width = 900;
        Height = 620;
        var bottom = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10) };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.LeftToRight, Height = 42 };
        var start = new Button { Text = "开始采集", AutoSize = true };
        var stop = new Button { Text = "停止采集", AutoSize = true };
        start.Click += async (_, _) => await StartAsync();
        stop.Click += async (_, _) => await StopAsync();
        buttons.Controls.Add(start);
        buttons.Controls.Add(stop);
        bottom.Controls.Add(_status);
        bottom.Controls.Add(_captionBox);
        bottom.Controls.Add(buttons);
        Controls.Add(bottom);
        Controls.Add(_stage);

        _captionBox.TextChanged += (_, _) => _overlay.SetCaption(_captionBox.Text);
        _followTimer.Tick += (_, _) =>
        {
            _overlay.UpdateBounds(_stage.RectangleToScreen(_stage.ClientRectangle));
            _overlay.SetCaption(_captionBox.Text);
        };
        Load += async (_, _) =>
        {
            _overlay.Show();
            _followTimer.Start();
            if (_auto)
            {
                try { await StartAsync(); }
                catch (Exception ex) { _errors.Add(ex.ToString()); _status.Text = ex.Message; }
                var shotTimer = new System.Windows.Forms.Timer { Interval = 2000 };
                shotTimer.Tick += (_, _) =>
                {
                    shotTimer.Stop();
                    try { CaptureScreen(); } catch { }
                };
                shotTimer.Start();
                var timer = new System.Windows.Forms.Timer { Interval = 8000 };
                timer.Tick += async (_, _) =>
                {
                    timer.Stop();
                    await StopAsync();
                    WriteReport();
                    Application.Exit();
                };
                timer.Start();
            }
        };
        FormClosing += async (_, _) => await StopAsync();
    }

    private async Task StartAsync()
    {
        if (_capture != null) return;
        string evidence = EvidenceDir();
        _pipeline.StartWavRecording(Path.Combine(evidence, "capture.wav"));
        _pipeline.AudioReceived += OnAudio;
        _capture = AudioCaptureFactory.Create(AudioCaptureMode.EndpointLoopback, _pipeline);
        _capture.Error += msg => { _errors.Add(msg); _status.Text = msg; };
        await _capture.StartAsync();
        _status.Text = $"采集中：{_capture.DeviceName}";
    }

    private async Task StopAsync()
    {
        if (_capture == null) return;
        await _capture.StopAsync();
        _capture.Dispose();
        _pipeline.AudioReceived -= OnAudio;
        _pipeline.Dispose();
        _capture = null;
        _status.Text = "采集已停止";
    }

    private void OnAudio(AudioChunk chunk)
    {
        _chunks++;
        _samples += chunk.SampleCount;
    }

    private void WriteReport()
    {
        var report = new
        {
            LastSourceFormat = _pipeline.LastSourceFormat,
            Device = _capture?.DeviceName ?? "default playback device",
            Chunks = _chunks,
            Samples16K = _samples,
            Seconds16K = _samples / 16000.0,
            Errors = _errors,
        };
        string path = Path.Combine(EvidenceDir(), "audio_capture.json");
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Debug.WriteLine($"P1 report: {path}");
    }

    private static void CaptureScreen()
    {
        var bounds = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
        using var bmp = new Bitmap(bounds.Width, bounds.Height);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        bmp.Save(Path.Combine(EvidenceDir(), "overlay.png"), System.Drawing.Imaging.ImageFormat.Png);
    }

    internal static string EvidenceDir()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "evidence");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null)
        {
            string candidate = Path.Combine(root.FullName, "docs", "LiveCaption", "evidence", "P1");
            if (File.Exists(Path.Combine(root.FullName, "iptv.sln")))
            {
                dir = candidate;
                break;
            }
            root = root.Parent;
        }
        Directory.CreateDirectory(dir);
        return dir;
    }
}
