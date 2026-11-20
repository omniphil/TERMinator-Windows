using System.IO;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace TERMinator.Windows.Services;

/// <summary>
/// A decoded audio file that can report and change its position, whichever decoder opened it.
/// </summary>
internal interface ITrackReader : ISampleProvider, IDisposable
{
    TimeSpan CurrentTime { get; set; }
    TimeSpan TotalTime { get; }
}

/// <summary>NAudio's AudioFileReader (WAV reader / Media Foundation) as a track: the decoder TAP+ has always used.</summary>
internal sealed class MediaTrackReader(string path) : ITrackReader
{
    private readonly AudioFileReader _reader = new(path);

    public WaveFormat WaveFormat => _reader.WaveFormat;
    public int Read(float[] buffer, int offset, int count) => _reader.Read(buffer, offset, count);
    public TimeSpan CurrentTime { get => _reader.CurrentTime; set => _reader.CurrentTime = value; }
    public TimeSpan TotalTime => _reader.TotalTime;
    public void Dispose() => _reader.Dispose();
}

/// <summary>
/// Decodes a file through libsndfile (sndfile.dll, official 1.2.2 win64 build with Vorbis, FLAC, Opus and MPEG
/// built in). Output is 32-bit float at the file's own rate and channel count.
/// </summary>
internal sealed class SndFileReader : ITrackReader
{
    private const string Lib = "sndfile";
    private const int SFM_READ = 0x10;
    private const int SEEK_SET = 0;
    private const int SEEK_CUR = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct SF_INFO
    {
        public long frames;
        public int samplerate;
        public int channels;
        public int format;
        public int sections;
        public int seekable;
    }

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern IntPtr sf_wchar_open(string path, int mode, ref SF_INFO info);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern long sf_readf_float(IntPtr sndfile, float[] ptr, long frames);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern long sf_seek(IntPtr sndfile, long frames, int whence);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sf_close(IntPtr sndfile);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sf_strerror(IntPtr sndfile);

    private static readonly Lazy<bool> Available = new(() =>
        NativeLibrary.TryLoad(Lib, typeof(SndFileReader).Assembly, null, out _));

    /// <summary>False when sndfile.dll is missing or won't load; callers then skip libsndfile entirely.</summary>
    public static bool IsAvailable => Available.Value;

    private readonly SF_INFO _info;
    private readonly bool _seekable;
    private IntPtr _handle;
    private float[] _buffer = [];

    public SndFileReader(string path)
    {
        if (!IsAvailable)
            throw new DllNotFoundException("sndfile.dll not available");

        var info = new SF_INFO();
        _handle = sf_wchar_open(path, SFM_READ, ref info);
        if (_handle == IntPtr.Zero)
            throw new InvalidDataException($"libsndfile: {Marshal.PtrToStringAnsi(sf_strerror(IntPtr.Zero))}");
        if (info.channels <= 0 || info.samplerate <= 0)
        {
            sf_close(_handle);
            _handle = IntPtr.Zero;
            throw new InvalidDataException("libsndfile: no audio stream");
        }

        _info = info;
        _seekable = info.seekable != 0;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(info.samplerate, info.channels);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        if (_handle == IntPtr.Zero) return 0;
        int frames = count / _info.channels;
        if (frames <= 0) return 0;
        int samples = frames * _info.channels;
        if (_buffer.Length < samples)
            _buffer = new float[samples];

        long read = sf_readf_float(_handle, _buffer, frames);
        if (read <= 0) return 0;
        int n = (int)read * _info.channels;
        Array.Copy(_buffer, 0, buffer, offset, n);
        return n;
    }

    public TimeSpan CurrentTime
    {
        get
        {
            if (_handle == IntPtr.Zero || !_seekable) return TimeSpan.Zero;
            long frame = sf_seek(_handle, 0, SEEK_CUR);
            return frame < 0 ? TimeSpan.Zero : TimeSpan.FromSeconds((double)frame / _info.samplerate);
        }
        set
        {
            if (_handle == IntPtr.Zero || !_seekable) return;
            long frame = (long)(value.TotalSeconds * _info.samplerate);
            sf_seek(_handle, Math.Clamp(frame, 0, Math.Max(_info.frames, 0)), SEEK_SET);
        }
    }

    public TimeSpan TotalTime => TimeSpan.FromSeconds((double)Math.Max(_info.frames, 0) / _info.samplerate);

    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;
        sf_close(_handle);
        _handle = IntPtr.Zero;
    }
}
