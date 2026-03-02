using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using NAudio.Wave;
using TERMinator.Windows.Models;

namespace TERMinator.Windows.Services;

/// <summary>
/// Handles audio playback: bell sounds, MP3/WAV via NAudio, MOD/tracker via native libxmp.
/// Full OSC 800 Terminal Audio Protocol (TAP) support including remote downloading,
/// caching, pause, resume, fade, and cache management.
/// Supports 4 audio channels (0-3). Channel 0 supports all formats and feeds the visualizer.
/// Channels 1-3 support streaming formats only (MP3/WAV/OGG).
/// </summary>
public class AudioService : IDisposable
{
    private const string CacheDirName = "soundtracks";
    private const int MaxUrlLength = 2048;
    private const int MaxFilenameLength = 128;
    private const long MaxFileSize = 50L * 1024 * 1024; // 50MB per file (video/image support)
    private const int DefaultCacheLimitMb = 100;
    private const int DownloadTimeoutMs = 15000;
    private const float MasterGain = 0.85f;
    private const int ChannelCount = 4;

    private static readonly HashSet<string> AllowedExtensions =
        [".mp3", ".wav", ".ogg", ".mod", ".s3m", ".xm", ".it", ".mp4", ".m4v", ".webm", ".jpg", ".jpeg", ".png", ".gif", ".webp"];
    private static readonly HashSet<string> TrackerExtensions =
        [".mod", ".s3m", ".xm", ".it"];
    private static readonly HashSet<string> AudioExtensions =
        [".mp3", ".wav", ".ogg"];
    private static readonly HashSet<string> VideoExtensions =
        [".mp4", ".m4v", ".webm"];
    private static readonly HashSet<string> ImageExtensions =
        [".jpg", ".jpeg", ".png", ".gif", ".webp"];
    private static readonly Regex FilenameRegex = new(@"^[a-zA-Z0-9._\- ]+$");

    private readonly string _cacheDir;
    private readonly HttpClient _httpClient;
    private readonly SettingsService _settingsService;
    private readonly AudioChannel[] _channels = new AudioChannel[ChannelCount];
    private bool _disposed;

    // Maps TAP display names to actual cached filenames (e.g. "Axel F" -> "AxelF.mod")
    private readonly Dictionary<string, string> _displayNameMap = new(StringComparer.OrdinalIgnoreCase);

    public AudioAnalyzer AudioAnalyzer { get; } = new();

    public float Volume
    {
        get => _channels[0].Volume;
        set => ApplyVolume(Math.Clamp(value, 0f, 1f), 0);
    }

    public bool IsPlaying => _channels[0].Playing;

    public AudioService(SettingsService settingsService)
    {
        _settingsService = settingsService;
        float initialVolume = settingsService.Settings.ModPlayerVolume;

        _cacheDir = Path.Combine(AppSettings.GetAppDataDir(), CacheDirName);
        Directory.CreateDirectory(_cacheDir);

        _httpClient = new HttpClient { Timeout = TimeSpan.FromMilliseconds(DownloadTimeoutMs) };

        for (int i = 0; i < ChannelCount; i++)
            _channels[i] = new AudioChannel { Volume = initialVolume };
    }

    public void PlayBell()
    {
        if (!_settingsService.Settings.PlayBellSound) return;
        var settings = _settingsService.Settings;
        float volume = Math.Clamp(settings.BellVolume / 10f, 0f, 1f);
        App.BellService.PlayBell(settings.BellSoundIndex, volume);
    }

    /// <summary>
    /// Handle an OSC 800 audio command from the BBS.
    /// Format: "command;param1;param2;..."
    /// Returns true if handled, false if the command should be routed elsewhere (e.g. video/image).
    /// </summary>
    public bool HandleAudioCommand(string command)
    {
        if (!_settingsService.Settings.SoundtrackEnabled) return true;

        var parts = command.Split(';');
        if (parts.Length == 0) return true;

        try
        {
            switch (parts[0].ToLowerInvariant())
            {
                case "cache":
                    if (parts.Length >= 3)
                        CacheFile(parts[1], parts[2]);
                    break;
                case "play":
                    // play;filename[;loop][;channel]
                    if (parts.Length >= 2)
                    {
                        bool loop = parts.Length >= 3 && parts[2] == "1";
                        int ch = 0;
                        if (parts.Length >= 4 && int.TryParse(parts[3], out int parsedCh))
                            ch = Math.Clamp(parsedCh, 0, ChannelCount - 1);
                        // Explicit play clears any existing queue
                        var playChan = _channels[ch];
                        playChan.Queue.Clear();
                        playChan.QueueIndex = 0;
                        playChan.QueueDelayCts?.Cancel();
                        playChan.QueueDelayCts = null;
                        Play(parts[1], loop, ch);
                    }
                    break;
                case "queue":
                    // queue;filename;channel;delay_seconds
                    if (parts.Length >= 4)
                    {
                        int qCh = 0;
                        if (int.TryParse(parts[2], out int parsedQCh))
                            qCh = Math.Clamp(parsedQCh, 0, ChannelCount - 1);
                        int delay = 3;
                        if (int.TryParse(parts[3], out int parsedDelay))
                            delay = Math.Max(0, parsedDelay);
                        _channels[qCh].Queue.Add((parts[1], delay));
                        Debug.WriteLine($"AudioService: Queued '{parts[1]}' on ch{qCh} (delay={delay}s, queue={_channels[qCh].Queue.Count})");
                    }
                    break;
                case "stop":
                    // stop[;channel] — no channel = stop all
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int stopCh))
                        StopChannel(Math.Clamp(stopCh, 0, ChannelCount - 1));
                    else
                        StopAll();
                    break;
                case "pause":
                    // pause[;channel] — no channel = pause all
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int pauseCh))
                        Pause(Math.Clamp(pauseCh, 0, ChannelCount - 1));
                    else
                        for (int i = 0; i < ChannelCount; i++) Pause(i);
                    break;
                case "resume":
                    // resume[;channel] — no channel = resume all
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int resumeCh))
                        Resume(Math.Clamp(resumeCh, 0, ChannelCount - 1));
                    else
                        for (int i = 0; i < ChannelCount; i++) Resume(i);
                    break;
                case "volume":
                    // volume;pct[;channel] — no channel = set all
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int vol))
                    {
                        if (parts.Length >= 3 && int.TryParse(parts[2], out int volCh))
                            SetVolume(vol, Math.Clamp(volCh, 0, ChannelCount - 1));
                        else
                            for (int i = 0; i < ChannelCount; i++) SetVolume(vol, i);
                    }
                    break;
                case "fade":
                    // fade;target;duration[;channel] — no channel = fade all
                    if (parts.Length >= 3 &&
                        int.TryParse(parts[1], out int targetVol) &&
                        long.TryParse(parts[2], out long durationMs))
                    {
                        if (parts.Length >= 4 && int.TryParse(parts[3], out int fadeCh))
                            Fade(targetVol, durationMs, Math.Clamp(fadeCh, 0, ChannelCount - 1));
                        else
                            for (int i = 0; i < ChannelCount; i++) Fade(targetVol, durationMs, i);
                    }
                    break;
                case "seek":
                    // seek;ms[;channel]
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int seekMs))
                    {
                        int seekCh = 0;
                        if (parts.Length >= 3 && int.TryParse(parts[2], out int parsedSeekCh))
                            seekCh = Math.Clamp(parsedSeekCh, 0, ChannelCount - 1);
                        Seek(seekMs, seekCh);
                    }
                    break;
                default:
                    return false; // Not an audio command
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioService: Error handling command '{command}': {ex.Message}");
        }
        return true;
    }

    /// <summary>
    /// Download a file from URL and save to cache.
    /// The display name from TAP is used as a key; the actual filename from the URL is used for storage.
    /// </summary>
    private void CacheFile(string url, string displayName)
    {
        if (!IsValidUrl(url))
        {
            Debug.WriteLine($"AudioService: Invalid URL rejected: {url}");
            return;
        }

        // Extract the real filename from the URL (e.g. "AxelF.mod" from ".../AxelF.mod")
        string realFilename;
        try
        {
            realFilename = Path.GetFileName(new Uri(url).AbsolutePath);
        }
        catch
        {
            Debug.WriteLine($"AudioService: Could not extract filename from URL: {url}");
            return;
        }

        var safeFilename = SanitizeFilename(realFilename);
        if (safeFilename == null)
        {
            Debug.WriteLine($"AudioService: Invalid filename from URL rejected: {realFilename}");
            return;
        }

        // Map the display name to the real cached filename
        if (!string.IsNullOrEmpty(displayName))
            _displayNameMap[displayName] = safeFilename;

        // Check if already cached
        var targetFile = Path.Combine(_cacheDir, safeFilename);
        if (File.Exists(targetFile))
        {
            Debug.WriteLine($"AudioService: File already cached: {safeFilename}");
            return;
        }

        // Download in background
        _ = Task.Run(async () =>
        {
            try
            {
                Debug.WriteLine($"AudioService: Downloading: {url} -> {safeFilename}");

                using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                {
                    Debug.WriteLine($"AudioService: Download failed: HTTP {response.StatusCode} for {url}");
                    return;
                }

                var contentLength = response.Content.Headers.ContentLength;
                if (contentLength > MaxFileSize)
                {
                    Debug.WriteLine($"AudioService: File too large: {contentLength} bytes (max: {MaxFileSize})");
                    return;
                }

                var tempFile = Path.Combine(_cacheDir, safeFilename + ".tmp");
                long totalBytes = 0;

                await using (var stream = await response.Content.ReadAsStreamAsync())
                await using (var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write))
                {
                    var buffer = new byte[8192];
                    int bytesRead;
                    while ((bytesRead = await stream.ReadAsync(buffer)) > 0)
                    {
                        totalBytes += bytesRead;
                        if (totalBytes > MaxFileSize)
                        {
                            Debug.WriteLine("AudioService: Download exceeded size limit, aborting");
                            fileStream.Close();
                            File.Delete(tempFile);
                            return;
                        }
                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead));
                    }
                }

                File.Move(tempFile, targetFile, overwrite: true);
                Debug.WriteLine($"AudioService: Cached: {safeFilename} ({totalBytes} bytes)");
                PruneCache();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"AudioService: Download error for {url}: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Play a cached audio file by filename on the specified channel.
    /// If the file isn't cached yet (download still in progress), waits briefly.
    /// </summary>
    private void Play(string filename, bool loop, int channel = 0)
    {
        // First try the display name map (TAP sends display names like "Axel F")
        if (_displayNameMap.TryGetValue(filename, out var mapped))
        {
            Debug.WriteLine($"AudioService: Resolved display name '{filename}' -> '{mapped}'");
            filename = mapped;
        }

        var safeFilename = SanitizeFilename(filename);
        if (safeFilename == null)
        {
            // Last resort -- search cache for a matching file
            safeFilename = FindCachedFile(filename);
            if (safeFilename == null)
            {
                Debug.WriteLine($"AudioService: No cached file found for: {filename}");
                return;
            }
        }

        var file = Path.Combine(_cacheDir, safeFilename);

        // If file doesn't exist yet, it may still be downloading - wait briefly
        if (!File.Exists(file))
        {
            Debug.WriteLine($"AudioService: File not cached yet, waiting: {safeFilename}");
            _ = WaitAndPlay(file, safeFilename, loop, channel);
            return;
        }

        PlayInternal(file, safeFilename, loop, channel);
    }

    private async Task WaitAndPlay(string file, string safeFilename, bool loop, int channel)
    {
        // Wait up to 10 seconds for the download to finish
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(250);
            if (File.Exists(file))
            {
                Debug.WriteLine($"AudioService: File ready after {(i + 1) * 250}ms: {safeFilename}");
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(
                    () => PlayInternal(file, safeFilename, loop, channel));
                return;
            }
        }
        Debug.WriteLine($"AudioService: Timed out waiting for file: {safeFilename}");
    }

    /// <summary>
    /// Search the cache for a file matching the base name with any allowed extension.
    /// Used when the TAP protocol sends a display name without an extension.
    /// </summary>
    private string? FindCachedFile(string baseName)
    {
        if (string.IsNullOrEmpty(baseName) || baseName.Length > MaxFilenameLength) return null;
        foreach (var ext in AllowedExtensions)
        {
            var candidate = baseName + ext;
            if (SanitizeFilename(candidate) != null && File.Exists(Path.Combine(_cacheDir, candidate)))
                return candidate;
        }
        return null;
    }

    private void PlayInternal(string file, string safeFilename, bool loop, int channel)
    {
        var ch = _channels[channel];
        StopChannelInternal(channel);

        var ext = Path.GetExtension(safeFilename).ToLowerInvariant();

        // Skip video/image files -- visual media handled by TerminalView
        if (VideoExtensions.Contains(ext) || ImageExtensions.Contains(ext))
            return;

        // Tracker formats only on channel 0
        if (TrackerExtensions.Contains(ext))
        {
            if (channel != 0)
            {
                Debug.WriteLine($"AudioService: Tracker formats only supported on channel 0, ignoring on channel {channel}");
                return;
            }
            PlayMod(file, loop);
        }
        else
        {
            PlayNAudio(file, loop, channel);
        }

        ch.CurrentFilename = safeFilename;
        ch.Playing = true;
        ch.IsPaused = false;
    }

    /// <summary>
    /// Play a file directly by path (for local file playback, always channel 0).
    /// </summary>
    public void PlayFile(string filePath)
    {
        StopChannelInternal(0);

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (TrackerExtensions.Contains(ext))
            PlayMod(filePath, false);
        else if (AudioExtensions.Contains(ext))
            PlayNAudio(filePath, false, 0);

        _channels[0].CurrentFilename = Path.GetFileName(filePath);
        _channels[0].Playing = true;
        _channels[0].IsPaused = false;
    }

    private void PlayMod(string filePath, bool loop)
    {
        var ch = _channels[0];
        Debug.WriteLine($"AudioService: Playing MOD on ch0: {filePath} (volume={ch.Volume})");
        if (NativeBridge.syncterm_mod_load(filePath) != 1)
        {
            Debug.WriteLine("AudioService: syncterm_mod_load failed");
            return;
        }

        NativeBridge.syncterm_mod_set_volume(ToAmplitude(ch.Volume));

        ch.ModProvider = new ModPlayerProvider(AudioAnalyzer);
        ch.WaveOut = new WaveOutEvent
        {
            DesiredLatency = 500,   // 500ms total buffer (default 300)
            NumberOfBuffers = 3     // 3 buffers for smoother playback
        };
        ch.WaveOut.Init(ch.ModProvider);
        ch.WaveOut.Volume = Math.Clamp(ch.Volume, 0f, 1f);
        ch.WaveOut.PlaybackStopped += (sender, args) =>
        {
            ch.ModProvider = null;
            NativeBridge.syncterm_mod_stop();
            AudioAnalyzer.Reset();
            ch.Playing = false;
            ch.CurrentFilename = null;

            // Auto-advance: only if playback ended naturally
            if (ch.WaveOut == sender)
                PlayNextFromQueue(0);
        };
        ch.WaveOut.Play();
        Debug.WriteLine($"AudioService: MOD playback started, WaveOut state={ch.WaveOut.PlaybackState}, Volume={ch.WaveOut.Volume}");
    }

    private void PlayNAudio(string filePath, bool loop, int channel)
    {
        var ch = _channels[channel];
        try
        {
            Debug.WriteLine($"AudioService: Playing NAudio on ch{channel}: {filePath} (volume={ch.Volume}, loop={loop})");
            ch.AudioReader = new AudioFileReader(filePath)
            {
                Volume = ToAmplitude(ch.Volume)
            };
            ch.WaveOut = new WaveOutEvent();

            IWaveProvider source = loop ? new LoopStream(ch.AudioReader) : ch.AudioReader;

            // Only channel 0 feeds the audio analyzer for the visualizer
            if (channel == 0)
                ch.WaveOut.Init(new AnalyzingProvider(source, AudioAnalyzer));
            else
                ch.WaveOut.Init(source);

            // Set WaveOutEvent.Volume AFTER Init() -- device handle must exist first
            ch.WaveOut.Volume = Math.Clamp(ch.Volume, 0f, 1f);

            ch.WaveOut.PlaybackStopped += (sender, args) =>
            {
                if (args.Exception != null)
                    Debug.WriteLine($"AudioService: ch{channel} playback error: {args.Exception.Message}");
                ch.AudioReader?.Dispose();
                ch.AudioReader = null;
                ch.Playing = false;
                ch.CurrentFilename = null;

                // Auto-advance: only if playback ended naturally (WaveOut still points to us)
                if (ch.WaveOut == sender)
                    PlayNextFromQueue(channel);
            };
            ch.WaveOut.Play();
            Debug.WriteLine($"AudioService: NAudio ch{channel} playback started, WaveOut state={ch.WaveOut.PlaybackState}, Volume={ch.WaveOut.Volume}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioService: NAudio ch{channel} play error: {ex.Message}");
            ch.AudioReader?.Dispose();
            ch.AudioReader = null;
        }
    }

    public void Stop() => StopAll();

    public void StopAll()
    {
        for (int i = 0; i < ChannelCount; i++)
        {
            _channels[i].FadeCts?.Cancel();
            _channels[i].FadeCts = null;
            _channels[i].Queue.Clear();
            _channels[i].QueueIndex = 0;
            _channels[i].QueueDelayCts?.Cancel();
            _channels[i].QueueDelayCts = null;
            StopChannelInternal(i);
        }
    }

    public void StopChannel(int channel)
    {
        _channels[channel].FadeCts?.Cancel();
        _channels[channel].FadeCts = null;
        _channels[channel].Queue.Clear();
        _channels[channel].QueueIndex = 0;
        _channels[channel].QueueDelayCts?.Cancel();
        _channels[channel].QueueDelayCts = null;
        StopChannelInternal(channel);
    }

    private void StopChannelInternal(int channel)
    {
        var ch = _channels[channel];

        // Null WaveOut BEFORE stopping so PlaybackStopped handler
        // won't trigger auto-advance on manual stop
        var wo = ch.WaveOut;
        ch.WaveOut = null;
        try { wo?.Stop(); } catch { /* ignore */ }
        try { wo?.Dispose(); } catch { /* ignore */ }

        ch.AudioReader?.Dispose();
        ch.AudioReader = null;

        if (channel == 0)
        {
            ch.ModProvider = null;
            NativeBridge.syncterm_mod_stop();
            AudioAnalyzer.Reset();
        }

        ch.Playing = false;
        ch.IsPaused = false;
        ch.CurrentFilename = null;
    }

    /// <summary>
    /// Auto-advance to the next track in the channel's queue.
    /// Called from PlaybackStopped when playback ends naturally.
    /// </summary>
    private void PlayNextFromQueue(int channel)
    {
        var ch = _channels[channel];
        if (ch.Queue.Count == 0) return;

        var (filename, delaySec) = ch.Queue[ch.QueueIndex];
        ch.QueueIndex = (ch.QueueIndex + 1) % ch.Queue.Count;

        Debug.WriteLine($"AudioService: Auto-advance ch{channel} -> '{filename}' in {delaySec}s");

        ch.QueueDelayCts?.Cancel();
        ch.QueueDelayCts = new CancellationTokenSource();
        var token = ch.QueueDelayCts.Token;

        Task.Run(async () =>
        {
            try
            {
                if (delaySec > 0)
                    await Task.Delay(delaySec * 1000, token);

                if (!token.IsCancellationRequested)
                    Play(filename, false, channel);
            }
            catch (OperationCanceledException) { /* queue was cleared */ }
        }, token);
    }

    private void Pause(int channel)
    {
        var ch = _channels[channel];
        if (!ch.Playing || ch.IsPaused) return;
        try
        {
            ch.WaveOut?.Pause();
            ch.IsPaused = true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioService: ch{channel} pause error: {ex.Message}");
        }
    }

    private void Resume(int channel)
    {
        var ch = _channels[channel];
        if (!ch.IsPaused) return;
        try
        {
            ch.WaveOut?.Play();
            ch.IsPaused = false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioService: ch{channel} resume error: {ex.Message}");
        }
    }

    /// <summary>
    /// Seek to an absolute position in milliseconds on the specified channel.
    /// </summary>
    private void Seek(int positionMs, int channel)
    {
        var pos = Math.Max(0, positionMs);
        var ch = _channels[channel];
        try
        {
            if (ch.AudioReader != null && ch.WaveOut != null)
            {
                // Pause to flush internal buffers and avoid racing with Read()
                ch.WaveOut.Pause();
                var target = TimeSpan.FromMilliseconds(pos);
                if (target > ch.AudioReader.TotalTime)
                    target = ch.AudioReader.TotalTime;
                ch.AudioReader.CurrentTime = target;
                ch.WaveOut.Play();
                Debug.WriteLine($"AudioService: ch{channel} NAudio seek to {pos}ms");
            }
            else if (channel == 0 && NativeBridge.syncterm_mod_is_playing() != 0)
            {
                NativeBridge.syncterm_mod_seek(pos);
                Debug.WriteLine($"AudioService: ch0 MOD seek to {pos}ms");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioService: ch{channel} seek error: {ex.Message}");
        }
    }

    /// <summary>
    /// Set volume (0-100 scale) on the specified channel.
    /// </summary>
    private void SetVolume(int volumePercent, int channel)
    {
        ApplyVolume(Math.Clamp(volumePercent, 0, 100) / 100f, channel);
    }

    private void ApplyVolume(float vol, int channel)
    {
        var ch = _channels[channel];
        ch.Volume = Math.Clamp(vol, 0f, 1f);
        float amplitude = ToAmplitude(ch.Volume);
        try
        {
            if (ch.AudioReader != null)
                ch.AudioReader.Volume = amplitude;
            if (ch.WaveOut != null)
                ch.WaveOut.Volume = Math.Clamp(ch.Volume, 0f, 1f);
            if (channel == 0)
                NativeBridge.syncterm_mod_set_volume(amplitude);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioService: ch{channel} volume error: {ex.Message}");
        }
    }

    /// <summary>
    /// Convert linear 0..1 to output amplitude, applying master gain cap.
    /// </summary>
    private static float ToAmplitude(float linear)
    {
        if (linear <= 0f) return 0f;
        return Math.Min(linear * MasterGain, 1f);
    }

    /// <summary>
    /// Fade volume to target over duration on the specified channel.
    /// </summary>
    private void Fade(int targetVolPercent, long durationMs, int channel)
    {
        if (durationMs <= 0)
        {
            SetVolume(targetVolPercent, channel);
            return;
        }

        var ch = _channels[channel];
        ch.FadeCts?.Cancel();
        ch.FadeCts = new CancellationTokenSource();
        var ct = ch.FadeCts.Token;

        _ = Task.Run(async () =>
        {
            float targetVol = Math.Clamp(targetVolPercent, 0, 100) / 100f;
            float startVol = ch.Volume;
            int steps = (int)Math.Clamp(durationMs / 50, 1, 200);
            long stepDelay = durationMs / steps;
            float volStep = (targetVol - startVol) / steps;

            for (int i = 1; i <= steps; i++)
            {
                if (ct.IsCancellationRequested) return;
                ApplyVolume(startVol + volStep * i, channel);
                await Task.Delay((int)stepDelay, ct);
            }
            ApplyVolume(targetVol, channel);

            if (targetVol <= 0f)
                StopChannel(channel);
        }, ct);
    }

    // ================================================================
    // Cache management
    // ================================================================

    /// <summary>
    /// Delete oldest cached files when cache exceeds size limit.
    /// </summary>
    private void PruneCache()
    {
        int limitMb = _settingsService.Settings.SoundtrackCacheLimitMb;
        if (limitMb <= 0) limitMb = DefaultCacheLimitMb;
        long limitBytes = (long)limitMb * 1024 * 1024;

        var files = new DirectoryInfo(_cacheDir)
            .GetFiles()
            .Where(f => !f.Name.EndsWith(".tmp"))
            .ToArray();

        long totalSize = files.Sum(f => f.Length);
        if (totalSize <= limitBytes) return;

        // Collect filenames currently playing on any channel
        var playingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ChannelCount; i++)
        {
            if (_channels[i].CurrentFilename != null)
                playingFiles.Add(_channels[i].CurrentFilename!);
        }

        var sorted = files.OrderBy(f => f.LastWriteTime).ToArray();
        foreach (var file in sorted)
        {
            if (totalSize <= limitBytes) break;
            if (playingFiles.Contains(file.Name)) continue;
            try
            {
                long size = file.Length;
                file.Delete();
                totalSize -= size;
                Debug.WriteLine($"AudioService: Pruned: {file.Name} ({size} bytes)");
            }
            catch { /* ignore delete errors */ }
        }
    }

    /// <summary>
    /// Get current cache size in bytes.
    /// </summary>
    public long GetCacheSize()
    {
        if (!Directory.Exists(_cacheDir)) return 0;
        return new DirectoryInfo(_cacheDir)
            .GetFiles()
            .Where(f => !f.Name.EndsWith(".tmp"))
            .Sum(f => f.Length);
    }

    /// <summary>
    /// Delete all cached audio files.
    /// </summary>
    public void ClearCache()
    {
        StopAll();
        if (!Directory.Exists(_cacheDir)) return;
        foreach (var file in Directory.GetFiles(_cacheDir))
        {
            try { File.Delete(file); } catch { /* ignore */ }
        }
        Debug.WriteLine("AudioService: Cache cleared");
    }

    // ================================================================
    // Validation helpers
    // ================================================================

    private static string? SanitizeFilename(string filename)
    {
        if (string.IsNullOrEmpty(filename)) return null;
        if (filename.Length > MaxFilenameLength) return null;
        if (!FilenameRegex.IsMatch(filename)) return null;
        if (filename.Contains("..")) return null;
        var ext = Path.GetExtension(filename).ToLowerInvariant();
        if (!AllowedExtensions.Contains(ext)) return null;
        return filename;
    }

    private static bool IsValidUrl(string url)
    {
        if (string.IsNullOrEmpty(url) || url.Length > MaxUrlLength) return false;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               uri.Scheme is "http" or "https";
    }

    /// <summary>
    /// Resolve a TAP display name to the cached file path.
    /// Returns null if the file isn't found in the cache.
    /// </summary>
    public string? ResolveFile(string displayName)
    {
        string? filename = null;

        if (_displayNameMap.TryGetValue(displayName, out var mapped))
            filename = mapped;

        filename ??= SanitizeFilename(displayName);
        filename ??= FindCachedFile(displayName);

        if (filename == null) return null;

        var path = Path.Combine(_cacheDir, filename);
        return File.Exists(path) ? path : null;
    }

    // ================================================================
    // Disposal
    // ================================================================

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < ChannelCount; i++)
        {
            _channels[i].FadeCts?.Cancel();
            _channels[i].FadeCts?.Dispose();
            StopChannelInternal(i);
        }
        _httpClient.Dispose();
        GC.SuppressFinalize(this);
    }

    // ================================================================
    // Helper classes
    // ================================================================

    /// <summary>
    /// Per-channel audio state.
    /// </summary>
    private class AudioChannel
    {
        public WaveOutEvent? WaveOut;
        public AudioFileReader? AudioReader;
        public ModPlayerProvider? ModProvider;
        public CancellationTokenSource? FadeCts;
        public float Volume = 1.0f;
        public bool Playing;
        public bool IsPaused;
        public string? CurrentFilename;

        // Queue for auto-advance playback
        public List<(string Filename, int DelaySec)> Queue = new();
        public int QueueIndex;
        public CancellationTokenSource? QueueDelayCts;
    }

    /// <summary>
    /// NAudio wave provider that reads PCM from native libxmp.
    /// Feeds audio analyzer with PCM data for visualizer.
    /// </summary>
    private class ModPlayerProvider(AudioAnalyzer? analyzer) : IWaveProvider
    {
        public WaveFormat WaveFormat { get; } = new(44100, 16, 2);

        // 500ms buffer at 44100Hz stereo (22050 frames * 2 channels)
        private readonly short[] _pcmBuffer = new short[22050 * 2];

        public int Read(byte[] buffer, int offset, int count)
        {
            int totalBytesWritten = 0;

            while (totalBytesWritten < count)
            {
                int remaining = count - totalBytesWritten;
                int framesNeeded = remaining / 4;
                int framesToRead = Math.Min(framesNeeded, _pcmBuffer.Length / 2);

                int framesRead = NativeBridge.syncterm_mod_get_pcm(_pcmBuffer, framesToRead);
                if (framesRead <= 0)
                {
                    // Module ended or error -- fill remainder with silence and signal end
                    if (totalBytesWritten == 0)
                        return 0; // True end of stream
                    Array.Clear(buffer, offset + totalBytesWritten, remaining);
                    return count;
                }

                // Feed audio analyzer for visualizer
                analyzer?.FeedPcm(_pcmBuffer, framesRead);

                int bytesToCopy = framesRead * 4;
                Buffer.BlockCopy(_pcmBuffer, 0, buffer, offset + totalBytesWritten, bytesToCopy);
                totalBytesWritten += bytesToCopy;
            }

            return totalBytesWritten;
        }
    }

    /// <summary>
    /// Wraps an IWaveProvider to capture PCM data for the audio analyzer.
    /// Handles IEEE Float 32-bit (NAudio's AudioFileReader output format).
    /// </summary>
    private class AnalyzingProvider(IWaveProvider source, AudioAnalyzer? analyzer) : IWaveProvider
    {
        private short[] _captureBuf = new short[22050 * 2];

        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(byte[] buffer, int offset, int count)
        {
            int read = source.Read(buffer, offset, count);
            if (read > 0 && analyzer != null && source.WaveFormat.BitsPerSample == 32)
            {
                int channels = source.WaveFormat.Channels;
                int floatSamples = read / 4;
                int frames = floatSamples / Math.Max(channels, 1);
                if (frames > 0)
                {
                    int stereoSamples = frames * 2;
                    if (_captureBuf.Length < stereoSamples)
                        _captureBuf = new short[stereoSamples];

                    if (channels >= 2)
                    {
                        // Stereo or more -- take first two channels
                        for (int f = 0; f < frames; f++)
                        {
                            int srcIdx = f * channels;
                            float left = BitConverter.ToSingle(buffer, offset + srcIdx * 4);
                            float right = BitConverter.ToSingle(buffer, offset + (srcIdx + 1) * 4);
                            _captureBuf[f * 2] = (short)Math.Clamp(left * 32767f, short.MinValue, short.MaxValue);
                            _captureBuf[f * 2 + 1] = (short)Math.Clamp(right * 32767f, short.MinValue, short.MaxValue);
                        }
                    }
                    else
                    {
                        // Mono -- duplicate to stereo
                        for (int f = 0; f < frames; f++)
                        {
                            float sample = BitConverter.ToSingle(buffer, offset + f * 4);
                            short s = (short)Math.Clamp(sample * 32767f, short.MinValue, short.MaxValue);
                            _captureBuf[f * 2] = s;
                            _captureBuf[f * 2 + 1] = s;
                        }
                    }
                    analyzer.FeedPcm(_captureBuf, frames);
                }
            }
            return read;
        }
    }

    /// <summary>
    /// Wraps an AudioFileReader to loop playback indefinitely.
    /// </summary>
    private class LoopStream(AudioFileReader source) : WaveStream
    {
        public override WaveFormat WaveFormat => source.WaveFormat;
        public override long Length => source.Length;
        public override long Position
        {
            get => source.Position;
            set => source.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = source.Read(buffer, offset + totalRead, count - totalRead);
                if (read == 0)
                {
                    source.Position = 0; // Loop back to start
                }
                totalRead += read;
            }
            return totalRead;
        }
    }
}
