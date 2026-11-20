using System.Windows;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace TERMinator.Windows.Services;

/// <summary>
/// IBM Model M key clicks while typing into a board or the command line. The clips are real buckling-spring
/// recordings cut into single presses: "Typing - Model M 1986.ogg" by Raymangold22 (CC0) and "Modelm.ogg" by
/// Cpuwhiz13 (public domain), both from Wikimedia Commons. One output device stays open with a mixer in front of it,
/// so fast typing overlaps the clicks instead of cutting each one off.
/// </summary>
public sealed class KeyClickService : IDisposable
{
    private const int SampleRate = 44100;
    private const int KeyClipCount = 8;
    private const int SpaceClipCount = 2;

    private readonly SettingsService _settings;
    private readonly List<float[]> _keys = [];
    private readonly List<float[]> _spaces = [];
    private MixingSampleProvider? _mixer;
    private ISampleProvider? _input; // _mixer as it goes into AudioOutput.Effects
    private bool _loaded;
    private int _lastKey = -1;

    public KeyClickService(SettingsService settings) => _settings = settings;

    /// <summary>Loads the clips and opens the output ahead of the first keystroke, so the first click isn't late.</summary>
    public void WarmUp() => EnsureReady();

    /// <summary>One keystroke, if key clicks are on. <paramref name="space"/> uses the deeper spacebar sound.</summary>
    public void Play(bool space = false)
    {
        var settings = _settings.Settings;
        if (settings.KeyClicksEnabled)
            PlayAt(settings.KeyClickVolume, space);
    }

    /// <summary>The settings screen's test button: plays at the given volume even while key clicks are off.</summary>
    public void PlayPreview(int volume) => PlayAt(volume, space: false);

    private void PlayAt(int volume, bool space)
    {
        if (volume <= 0 || !EnsureReady())
            return;

        float[] clip;
        if (space && _spaces.Count > 0)
        {
            clip = _spaces[Random.Shared.Next(_spaces.Count)];
        }
        else
        {
            // Never the same clip twice running, so a held-down rhythm doesn't sound like a loop
            int index = Random.Shared.Next(_keys.Count);
            if (index == _lastKey && _keys.Count > 1)
                index = (index + 1) % _keys.Count;
            _lastKey = index;
            clip = _keys[index];
        }

        float gain = Math.Clamp(volume / 10f, 0f, 1f) * (0.85f + 0.15f * (float)Random.Shared.NextDouble());
        try
        {
            _mixer!.AddMixerInput(new ClipProvider(clip, gain, _mixer.WaveFormat));
        }
        catch
        {
            // The mixer refused the clip; rebuild it on the next keystroke
            CloseOutput();
        }
    }

    private bool EnsureReady()
    {
        if (!_loaded)
        {
            _loaded = true;
            for (int i = 1; i <= KeyClipCount; i++)
                TryLoad($"modelm_key{i}", _keys);
            for (int i = 1; i <= SpaceClipCount; i++)
                TryLoad($"modelm_space{i}", _spaces);
        }
        if (_keys.Count == 0)
            return false;
        if (_input != null)
            return true;

        try
        {
            _mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1)) { ReadFully = true };
            _input = AudioOutput.Conform(_mixer);
            AudioOutput.Effects.Add(_input);
            return true;
        }
        catch
        {
            CloseOutput();
            return false;
        }
    }

    private static void TryLoad(string name, List<float[]> into)
    {
        try
        {
            var resource = Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/Sounds/{name}.wav"));
            if (resource == null)
                return;
            using var stream = resource.Stream;
            using var reader = new WaveFileReader(stream);
            if (reader.WaveFormat.SampleRate != SampleRate || reader.WaveFormat.Channels != 1)
                return;

            var samples = reader.ToSampleProvider();
            var clip = new List<float>((int)reader.SampleCount);
            var buffer = new float[4096];
            int read;
            while ((read = samples.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                    clip.Add(buffer[i]);
            }
            if (clip.Count > 0)
                into.Add(clip.ToArray());
        }
        catch
        {
            // A missing or unreadable clip just isn't used
        }
    }

    private void CloseOutput()
    {
        if (_input != null)
            AudioOutput.Effects.Remove(_input);
        _input = null;
        _mixer = null;
    }

    public void Dispose() => CloseOutput();

    /// <summary>Plays one clip once at a fixed gain; the mixer drops it when it runs out.</summary>
    private sealed class ClipProvider(float[] clip, float gain, WaveFormat format) : ISampleProvider
    {
        private int _position;

        public WaveFormat WaveFormat { get; } = format;

        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, clip.Length - _position);
            for (int i = 0; i < n; i++)
                buffer[offset + i] = clip[_position + i] * gain;
            _position += n;
            return n;
        }
    }
}
