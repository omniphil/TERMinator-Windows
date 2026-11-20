using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace TERMinator.Windows.Services;

/// <summary>
/// One always-open output device with a mixer in front of it. Sounds are added to and removed from the mixer while it
/// runs, so nothing opens or closes the device per sound. WASAPI shared mode on the Windows default render device:
/// follows default-device changes (headphones plugged in, USB DAC selected) and reopens after a device error, keeping
/// whatever is playing in the mixer. Falls back to WaveOutEvent if WASAPI can't open.
/// <para><see cref="Music"/> carries TAP+ channels, tracker tunes and the About music; <see cref="Effects"/> carries
/// the bell and key clicks at a lower latency.</para>
/// </summary>
public sealed class AudioOutput : IDisposable
{
    public const int SampleRate = 44100;

    /// <summary>Every mixer input must be in this format; <see cref="Conform"/> gets a source there.</summary>
    public static readonly WaveFormat Format = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);

    private const int ReopenDelayMs = 500;     // default-device changes arrive once per role; open once after they settle
    private const int RetryIntervalMs = 2000;  // after a failed open, retry on Add no more often than this

    private static readonly Lazy<AudioOutput> MusicOutput = new(() => new AudioOutput("music", 100));
    private static readonly Lazy<AudioOutput> EffectsOutput = new(() => new AudioOutput("effects", 30));

    public static AudioOutput Music => MusicOutput.Value;
    public static AudioOutput Effects => EffectsOutput.Value;

    public static void DisposeAll()
    {
        if (MusicOutput.IsValueCreated) MusicOutput.Value.Dispose();
        if (EffectsOutput.IsValueCreated) EffectsOutput.Value.Dispose();
    }

    private readonly string _name;
    private readonly int _latencyMs;
    private readonly MixingSampleProvider _mixer;
    private readonly object _gate = new();
    private MMDeviceEnumerator? _enumerator;
    private DeviceNotifier? _notifier;
    private IWavePlayer? _player;
    private Timer? _reopenTimer;
    private long _lastFailTicks;
    private bool _disposed;

    private AudioOutput(string name, int latencyMs)
    {
        _name = name;
        _latencyMs = latencyMs;
        _mixer = new MixingSampleProvider(Format) { ReadFully = true };

        OnMta(() =>
        {
            try
            {
                _enumerator = new MMDeviceEnumerator();
                _notifier = new DeviceNotifier(this);
                _enumerator.RegisterEndpointNotificationCallback(_notifier);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"AudioOutput[{_name}]: device notifications unavailable: {ex.Message}");
            }
        });
        lock (_gate) Open();
    }

    public void Add(ISampleProvider source)
    {
        _mixer.AddMixerInput(source);
        lock (_gate)
        {
            if (_player == null && Environment.TickCount64 - _lastFailTicks >= RetryIntervalMs)
                Open();
        }
    }

    public void Remove(ISampleProvider source) => _mixer.RemoveMixerInput(source);

    /// <summary>Converts a source to the mixer format: first two channels (or mono doubled), resampled to 44.1 kHz.</summary>
    public static ISampleProvider Conform(ISampleProvider source)
    {
        var fmt = source.WaveFormat;
        if (fmt.Channels == 1)
            source = new MonoToStereoSampleProvider(source);
        else if (fmt.Channels > 2)
            source = new FirstTwoChannels(source);
        if (source.WaveFormat.SampleRate != SampleRate)
            source = new WdlResamplingSampleProvider(source, SampleRate);
        return source;
    }

    // Caller holds _gate. COM objects are created on an MTA thread so the MTA playback thread can use them.
    private void Open()
    {
        if (_disposed || _player != null) return;
        IWavePlayer? player = null;
        OnMta(() =>
        {
            WasapiOut? wasapi = null;
            try
            {
                wasapi = new WasapiOut(AudioClientShareMode.Shared, true, _latencyMs);
                wasapi.Init(_mixer);
                player = wasapi;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"AudioOutput[{_name}]: WASAPI open failed, trying WaveOut: {ex.Message}");
                try { wasapi?.Dispose(); } catch { /* ignore */ }
                WaveOutEvent? waveOut = null;
                try
                {
                    waveOut = new WaveOutEvent { DesiredLatency = Math.Max(_latencyMs, 100) };
                    waveOut.Init(_mixer);
                    player = waveOut;
                }
                catch (Exception ex2)
                {
                    Debug.WriteLine($"AudioOutput[{_name}]: WaveOut open failed: {ex2.Message}");
                    try { waveOut?.Dispose(); } catch { /* ignore */ }
                }
            }
            if (player == null) return;
            player.PlaybackStopped += OnPlaybackStopped;
            player.Play();
        });

        if (player == null)
        {
            _lastFailTicks = Environment.TickCount64;
            return;
        }
        _player = player;
        Debug.WriteLine($"AudioOutput[{_name}]: opened {player.GetType().Name}");
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        // Only an unrequested stop lands here (Reopen/Dispose unhook first): the device errored or went away
        Debug.WriteLine($"AudioOutput[{_name}]: playback stopped: {e.Exception?.Message ?? "no error"}");
        ScheduleReopen();
    }

    private void ScheduleReopen()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _reopenTimer?.Dispose();
            _reopenTimer = new Timer(_ => Reopen(), null, ReopenDelayMs, Timeout.Infinite);
        }
    }

    private void Reopen()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Close();
            Open();
        }
    }

    // Caller holds _gate
    private void Close()
    {
        var old = _player;
        _player = null;
        if (old == null) return;
        old.PlaybackStopped -= OnPlaybackStopped;
        OnMta(() =>
        {
            try { old.Stop(); } catch { /* ignore */ }
            try { old.Dispose(); } catch { /* ignore */ }
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _reopenTimer?.Dispose();
            _reopenTimer = null;
            Close();
        }
        OnMta(() =>
        {
            try
            {
                if (_enumerator != null && _notifier != null)
                    _enumerator.UnregisterEndpointNotificationCallback(_notifier);
                _enumerator?.Dispose();
            }
            catch { /* ignore */ }
        });
    }

    private static void OnMta(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
            action();
        else
            Task.Run(action).Wait();
    }

    /// <summary>Default-device changes come in on a COM thread that must not block, so they only schedule a reopen.</summary>
    private sealed class DeviceNotifier(AudioOutput owner) : IMMNotificationClient
    {
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render)
                owner.ScheduleReopen();
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    /// <summary>Keeps the front left/right pair of a surround source.</summary>
    private sealed class FirstTwoChannels(ISampleProvider source) : ISampleProvider
    {
        private readonly int _channels = source.WaveFormat.Channels;
        private float[] _buffer = [];

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / 2;
            int needed = frames * _channels;
            if (_buffer.Length < needed)
                _buffer = new float[needed];
            int read = source.Read(_buffer, 0, needed) / _channels;
            for (int f = 0; f < read; f++)
            {
                buffer[offset + f * 2] = _buffer[f * _channels];
                buffer[offset + f * 2 + 1] = _buffer[f * _channels + 1];
            }
            return read * 2;
        }
    }
}
