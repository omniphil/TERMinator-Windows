using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using NAudio.Wave;
using TERMinator.Windows.Models;

namespace TERMinator.Windows.Services;

/// <summary>
/// Handles audio playback: bell sounds, MP3/WAV via NAudio (Media Foundation), OGG via libsndfile, MOD/tracker via
/// native libxmp, all mixed into one WASAPI output (<see cref="AudioOutput.Music"/>).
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
    private const int DefaultCacheLimitMb = 250;
    private const int DownloadTimeoutMs = 15000;
    private const float MasterGain = 0.85f;
    private const int ChannelCount = 4;
    private const int MaxConcurrentDownloads = 4;
    private const int PendingPlayWaitMs = 60000;  // a play waits this long for a file that is queued or downloading
    private const int UnknownPlayWaitMs = 10000;  // ...and this long for one no download is known for
    // A missing file whose download fails (stall, dropped connection, 5xx) is tried again after these delays
    private static readonly int[] RetryDelaysSec = [30, 60, 120];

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
    // Decoded by libsndfile first and Media Foundation second; other audio extensions are the other way round
    private static readonly HashSet<string> SndFileFirstExtensions = [".ogg"];
    private static readonly Regex FilenameRegex = new(@"^[a-zA-Z0-9._\- ]+$");

    private readonly string _cacheDir;
    private readonly HttpClient _httpClient;
    private readonly SettingsService _settingsService;
    private readonly AudioChannel[] _channels = new AudioChannel[ChannelCount];
    private bool _disposed;

    // Download queue (CacheFile / PumpDownloads), all under _dlLock
    private readonly object _dlLock = new();
    private readonly LinkedList<DownloadJob> _missingQueue = new();    // not cached yet: first
    private readonly LinkedList<DownloadJob> _freshnessQueue = new();  // cached: check for a newer copy
    private readonly HashSet<string> _queuedDownloads = new(StringComparer.OrdinalIgnoreCase); // queued or running
    private readonly Dictionary<string, string> _urlByFilename = new(StringComparer.OrdinalIgnoreCase);
    private int _activeDownloads;
    private readonly Dictionary<string, DownloadJob> _retryWaiting = new(StringComparer.OrdinalIgnoreCase); // failed, retry timer running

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

        _httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // DownloadAsync runs its own stall timeout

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
        Debug.WriteLine($"CMD  {command}");
        if (!_settingsService.Settings.SoundtrackEnabled)
        {
            Debug.WriteLine("AudioService: ignored -- TAP+ (SoundtrackEnabled) is off in settings");
            return true;
        }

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
    /// Queue a file from a URL for the cache.
    /// The display name from TAP is used as a key; the actual filename from the URL is used for storage.
    /// Downloads go through a small queue (<see cref="MaxConcurrentDownloads"/> at a time): a door can send a hundred
    /// cache commands in one burst (Skyraiders sends ~127), and starting them all at once made most time out.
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

        var targetFile = Path.Combine(_cacheDir, safeFilename);
        bool cached = File.Exists(targetFile);
        lock (_dlLock)
        {
            _urlByFilename[safeFilename] = url; // lets Play retry a download that failed
            if (!_queuedDownloads.Add(safeFilename))
                return; // already queued or downloading
            var job = new DownloadJob(url, safeFilename, targetFile, freshnessOnly: cached);
            // Missing files go before freshness checks of files we already have
            (cached ? _freshnessQueue : _missingQueue).AddLast(job);
        }
        PumpDownloads();
    }

    /// <summary>Starts queued downloads while there are free slots; missing files first.</summary>
    private void PumpDownloads()
    {
        lock (_dlLock)
        {
            while (!_disposed && _activeDownloads < MaxConcurrentDownloads)
            {
                var queue = _missingQueue.Count > 0 ? _missingQueue : _freshnessQueue;
                if (queue.Count == 0) break;
                var job = queue.First!.Value;
                queue.RemoveFirst();
                _activeDownloads++;
                _ = Task.Run(() => RunDownload(job));
            }
        }
    }

    private async Task RunDownload(DownloadJob job)
    {
        bool retryable = false;
        try
        {
            retryable = await DownloadAsync(job) == DownloadResult.RetryableFailure;
        }
        catch (OperationCanceledException)
        {
            Debug.WriteLine($"AudioService: Download stalled (no data for {DownloadTimeoutMs / 1000}s): {job.SafeFilename}");
            retryable = true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioService: Download error for {job.Url}: {ex.Message}");
            retryable = true;
        }
        finally
        {
            // Only files we don't have are retried; a failed freshness check just leaves the cached copy in place
            bool retry = retryable && !job.FreshnessOnly && job.Attempt < RetryDelaysSec.Length && !_disposed;
            lock (_dlLock)
            {
                _activeDownloads--;
                if (retry)
                    _retryWaiting[job.SafeFilename] = job; // stays in _queuedDownloads: still pending
                else
                    _queuedDownloads.Remove(job.SafeFilename);
            }
            if (retry)
                _ = RetryLater(job);
            PumpDownloads();
        }
    }

    /// <summary>Puts a failed download back in the queue after its back-off delay, unless a play already did.</summary>
    private async Task RetryLater(DownloadJob job)
    {
        int delaySec = RetryDelaysSec[job.Attempt];
        job.Attempt++;
        int attempt = job.Attempt; // a later failure schedules its own timer; this one must not act for it
        Debug.WriteLine($"AudioService: Will retry {job.SafeFilename} in {delaySec}s (retry {job.Attempt} of {RetryDelaysSec.Length})");
        await Task.Delay(TimeSpan.FromSeconds(delaySec)).ConfigureAwait(false);
        lock (_dlLock)
        {
            if (_disposed || job.Attempt != attempt || !_retryWaiting.Remove(job.SafeFilename))
                return; // a play pulled it forward already (and it may have failed again since)
            _missingQueue.AddLast(job);
        }
        PumpDownloads();
    }

    /// <summary>True while a file is waiting in the download queue or downloading.</summary>
    private bool IsDownloadPending(string safeFilename)
    {
        lock (_dlLock) return _queuedDownloads.Contains(safeFilename);
    }

    /// <summary>
    /// A play wants a file that isn't cached: move it to the front of the download queue, or queue it again if an
    /// earlier download of it failed. Returns true if it is now queued or downloading.
    /// </summary>
    private bool RequestDownloadNow(string safeFilename)
    {
        lock (_dlLock)
        {
            for (var node = _missingQueue.First; node != null; node = node.Next)
            {
                if (!string.Equals(node.Value.SafeFilename, safeFilename, StringComparison.OrdinalIgnoreCase)) continue;
                _missingQueue.Remove(node);
                _missingQueue.AddFirst(node);
                Debug.WriteLine($"AudioService: Moved {safeFilename} to the front of the download queue");
                return true;
            }
            if (_retryWaiting.Remove(safeFilename, out var waiting))
            {
                _missingQueue.AddFirst(waiting); // a play wants it now: skip the rest of its back-off
                Debug.WriteLine($"AudioService: Retrying {safeFilename} now (a play wants it)");
            }
            else if (_queuedDownloads.Contains(safeFilename))
                return true; // downloading right now
            else
            {
                if (!_urlByFilename.TryGetValue(safeFilename, out var url))
                    return false; // never cached by the board
                _queuedDownloads.Add(safeFilename);
                _missingQueue.AddFirst(new DownloadJob(url, safeFilename, Path.Combine(_cacheDir, safeFilename), freshnessOnly: false));
                Debug.WriteLine($"AudioService: Re-queued failed download at the front: {safeFilename}");
            }
        }
        PumpDownloads();
        return true;
    }

    /// <summary>
    /// Downloads one file to the cache (or, for a file already cached, fetches it only if the server has a newer
    /// copy, via If-Modified-Since). The timeout is a stall timeout: it restarts with every block received, so a big
    /// file on a slow line still finishes.
    /// </summary>
    private async Task<DownloadResult> DownloadAsync(DownloadJob job)
    {
        using var stall = new CancellationTokenSource(DownloadTimeoutMs);
        using var request = new HttpRequestMessage(HttpMethod.Get, job.Url);
        if (job.FreshnessOnly)
            request.Headers.IfModifiedSince = new DateTimeOffset(File.GetLastWriteTimeUtc(job.TargetFile));

        Debug.WriteLine($"AudioService: {(job.FreshnessOnly ? "Checking for newer" : "Downloading")}: {job.Url}");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);

        if (job.FreshnessOnly && response.StatusCode == System.Net.HttpStatusCode.NotModified)
        {
            Debug.WriteLine($"AudioService: Cache up-to-date: {job.SafeFilename}");
            return DownloadResult.Done;
        }
        if (!response.IsSuccessStatusCode)
        {
            Debug.WriteLine($"AudioService: Download failed: HTTP {(int)response.StatusCode} {response.StatusCode} for {job.Url}");
            // Server trouble or throttling may pass; a 404 and the like won't
            int code = (int)response.StatusCode;
            return code >= 500 || code == 408 || code == 429 ? DownloadResult.RetryableFailure : DownloadResult.PermanentFailure;
        }
        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength > MaxFileSize)
        {
            Debug.WriteLine($"AudioService: File too large: {contentLength} bytes (max: {MaxFileSize})");
            return DownloadResult.PermanentFailure;
        }

        var tempFile = Path.Combine(_cacheDir, job.SafeFilename + ".tmp");
        long totalBytes = 0;
        bool complete = false;
        try
        {
            await using (var stream = await response.Content.ReadAsStreamAsync(stall.Token))
            await using (var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write))
            {
                var buffer = new byte[65536];
                while (true)
                {
                    stall.CancelAfter(DownloadTimeoutMs);
                    int bytesRead = await stream.ReadAsync(buffer, stall.Token);
                    if (bytesRead == 0) break;
                    totalBytes += bytesRead;
                    if (totalBytes > MaxFileSize)
                    {
                        Debug.WriteLine($"AudioService: Download exceeded size limit, aborting: {job.SafeFilename}");
                        return DownloadResult.PermanentFailure;
                    }
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), stall.Token);
                }
            }

            File.Move(tempFile, job.TargetFile, overwrite: true);
            complete = true;
            // Stamp the file with the server's Last-Modified: the next visit's If-Modified-Since sends it back, and
            // nginx (if_modified_since exact, its default) answers 304 only to that exact date. With the download
            // time instead, every cached file was downloaded again on every visit.
            if (response.Content.Headers.LastModified is { } serverModified)
            {
                try { File.SetLastWriteTimeUtc(job.TargetFile, serverModified.UtcDateTime); }
                catch { /* the file still works, it's just re-checked in full next time */ }
            }
            Debug.WriteLine($"AudioService: {(job.FreshnessOnly ? "Updated" : "Cached")}: {job.SafeFilename} ({totalBytes} bytes)");
        }
        finally
        {
            if (!complete)
            {
                try { File.Delete(tempFile); } catch { /* best effort */ }
            }
        }
        if (!job.FreshnessOnly)
            PruneCache();
        return DownloadResult.Done;
    }

    private enum DownloadResult { Done, RetryableFailure, PermanentFailure }

    private sealed class DownloadJob(string url, string safeFilename, string targetFile, bool freshnessOnly)
    {
        public string Url { get; } = url;
        public string SafeFilename { get; } = safeFilename;
        public string TargetFile { get; } = targetFile;
        public bool FreshnessOnly { get; } = freshnessOnly; // already cached: only replace it if the server's is newer
        public int Attempt;                                  // retries used so far (see RetryDelaysSec)
    }

    /// <summary>
    /// Play a cached audio file by filename on the specified channel.
    /// If the file isn't cached yet (still queued or downloading), it waits for it.
    /// </summary>
    private void Play(string filename, bool loop, int channel = 0)
    {
        // Any wait for an earlier play on this channel is now stale
        int generation = ++_channels[channel].PlayGeneration;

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

        // Not cached yet: pull it to the front of the download queue and wait for it
        if (!File.Exists(file))
        {
            bool pending = RequestDownloadNow(safeFilename);
            int waitMs = pending ? PendingPlayWaitMs : UnknownPlayWaitMs;
            Debug.WriteLine($"AudioService: File not cached yet, waiting up to {waitMs / 1000}s: {safeFilename}" +
                              (pending ? "" : " (no download known for it)"));
            _ = WaitAndPlay(file, safeFilename, loop, channel, generation, waitMs);
            return;
        }

        PlayInternal(file, safeFilename, loop, channel);
    }

    private async Task WaitAndPlay(string file, string safeFilename, bool loop, int channel, int generation, int waitMs)
    {
        var started = Environment.TickCount64;
        while (Environment.TickCount64 - started < waitMs)
        {
            await Task.Delay(250);
            if (_disposed) return;
            if (_channels[channel].PlayGeneration != generation)
            {
                Debug.WriteLine($"AudioService: Dropped wait for {safeFilename}: ch{channel} got a newer play/stop");
                return;
            }
            if (File.Exists(file))
            {
                Debug.WriteLine($"AudioService: File ready after {Environment.TickCount64 - started}ms: {safeFilename}");
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (_channels[channel].PlayGeneration == generation)
                        PlayInternal(file, safeFilename, loop, channel);
                });
                return;
            }
            // Its download failed while we waited: there is nothing left to wait for
            if (!IsDownloadPending(safeFilename) && waitMs == PendingPlayWaitMs)
            {
                Debug.WriteLine($"AudioService: Gave up on {safeFilename}: its download failed");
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
        {
            Debug.WriteLine($"AudioService: '{safeFilename}' is video/image, left to TerminalView (ch{channel})");
            return;
        }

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
        StopAboutMusic(); // one native libxmp player: a BBS tune takes it over from the About box
        var ch = _channels[0];
        Debug.WriteLine($"AudioService: Playing MOD on ch0: {filePath} (volume={ch.Volume})");
        if (NativeBridge.syncterm_mod_load(filePath) != 1)
        {
            Debug.WriteLine("AudioService: syncterm_mod_load failed");
            return;
        }

        NativeBridge.syncterm_mod_set_volume(ToAmplitude(ch.Volume));

        ch.IsTracker = true;
        StartSource(0, new ModPlayerProvider { Looping = loop });
        Debug.WriteLine("AudioService: MOD playback started");
    }

    private void PlayNAudio(string filePath, bool loop, int channel)
    {
        var ch = _channels[channel];
        try
        {
            Debug.WriteLine($"AudioService: Playing audio on ch{channel}: {filePath} (volume={ch.Volume}, loop={loop})");
            ch.Reader = OpenTrack(filePath);
            ISampleProvider source = loop ? new LoopingTrack(ch.Reader) : ch.Reader;
            StartSource(channel, AudioOutput.Conform(source));
            Debug.WriteLine($"AudioService: ch{channel} playback started ({ch.Reader.GetType().Name}, {ch.Reader.WaveFormat})");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioService: ch{channel} play error: {ex.Message}");
            ch.Source = null;
            ch.Reader?.Dispose();
            ch.Reader = null;
        }
    }

    /// <summary>
    /// Opens a file with Media Foundation (AudioFileReader, the decoder TAP+ has always used) or libsndfile, whichever
    /// comes first for its extension, and tries the other if that fails. OGG goes to libsndfile first; MP3/WAV stay on
    /// Media Foundation and only reach libsndfile when it can't open them (e.g. Windows N without the Media Feature Pack).
    /// </summary>
    private static ITrackReader OpenTrack(string filePath)
    {
        bool sndFileFirst = SndFileFirstExtensions.Contains(Path.GetExtension(filePath).ToLowerInvariant());
        var decoders = sndFileFirst
            ? new Func<ITrackReader>[] { () => new SndFileReader(filePath), () => new MediaTrackReader(filePath) }
            : new Func<ITrackReader>[] { () => new MediaTrackReader(filePath), () => new SndFileReader(filePath) };

        Exception? failure = null;
        foreach (var open in decoders)
        {
            try
            {
                return open();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"AudioService: decoder failed for {Path.GetFileName(filePath)}: {ex.Message}");
                failure ??= ex;
            }
        }
        throw failure!;
    }

    /// <summary>Puts a channel's sound into the mixer. It takes itself out when the source runs dry (OnSourceEnded).</summary>
    private void StartSource(int channel, ISampleProvider source)
    {
        var ch = _channels[channel];
        var src = new ChannelSource(source, channel == 0 ? AudioAnalyzer : null, s => OnSourceEnded(channel, s))
        {
            Volume = ToAmplitude(ch.Volume)
        };
        ch.Source = src;
        AudioOutput.Music.Add(src);
    }

    /// <summary>
    /// A channel's sound played to the end (called from the audio thread). Acts only if it is still the channel's
    /// current sound; otherwise a stop or a newer play has already cleaned up.
    /// </summary>
    private void OnSourceEnded(int channel, ChannelSource src)
    {
        RunOnUi(() =>
        {
            var ch = _channels[channel];
            if (ch.Source != src) return;
            Debug.WriteLine($"AudioService: ch{channel} finished '{ch.CurrentFilename}'");
            AudioOutput.Music.Remove(src);
            ch.Source = null;
            ch.Reader?.Dispose();
            ch.Reader = null;
            if (ch.IsTracker)
            {
                ch.IsTracker = false;
                NativeBridge.syncterm_mod_stop();
                AudioAnalyzer.Reset();
            }
            ch.Playing = false;
            ch.CurrentFilename = null;

            // Auto-advance: playback ended naturally
            PlayNextFromQueue(channel);
        });
    }

    private static void RunOnUi(Action action)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(action);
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
            _channels[i].PlayGeneration++;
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
        _channels[channel].PlayGeneration++;
        StopChannelInternal(channel);
    }

    private void StopChannelInternal(int channel)
    {
        var ch = _channels[channel];

        // Detach before freeing anything: it waits out a Read in progress and blocks later ones, and a detached
        // source never reports an end, so a manual stop doesn't auto-advance
        var src = ch.Source;
        ch.Source = null;
        if (src != null)
            Debug.WriteLine($"AudioService: ch{channel} stopped/cut off while playing '{ch.CurrentFilename}'");
        if (src != null)
        {
            src.Detach();
            AudioOutput.Music.Remove(src);
        }

        ch.Reader?.Dispose();
        ch.Reader = null;

        if (channel == 0)
        {
            ch.IsTracker = false;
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
            if (ch.Source != null)
                ch.Source.Paused = true;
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
            if (ch.Source != null)
                ch.Source.Paused = false;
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
            var reader = ch.Reader;
            var src = ch.Source;
            if (reader != null && src != null)
            {
                // Under the source's lock so the move can't land mid-Read, or after a stop has freed the reader
                lock (src.SyncRoot)
                {
                    if (src.IsDetached) return;
                    var target = TimeSpan.FromMilliseconds(pos);
                    if (target > reader.TotalTime)
                        target = reader.TotalTime;
                    reader.CurrentTime = target;
                }
                Debug.WriteLine($"AudioService: ch{channel} seek to {pos}ms");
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
            // Per-stream software volume, applied to the samples on their way into the mixer
            if (ch.Source != null)
                ch.Source.Volume = amplitude;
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
    internal static float ToAmplitude(float linear)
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
    // About box music
    // ================================================================

    private const string AboutMusicResource = "pack://application:,,,/Assets/Music/ELYSIUM.MOD";
    private const float AboutMusicGain = 0.4f; // 60% quieter than a BBS tune at the same setting

    private ChannelSource? _aboutSource;

    /// <summary>
    /// Play the About box's module (Elysium by Jester of Sanity) once through, no looping.
    /// Skipped while a BBS tracker tune is playing on ch0 -- libxmp is a single native player, so loading
    /// this would cut the BBS off.
    /// </summary>
    public void PlayAboutMusic()
    {
        StopAboutMusic();
        if (_channels[0].IsTracker) return;

        try
        {
            // libxmp loads from a path, so the embedded module is written out once next to the settings
            string path = Path.Combine(AppSettings.GetAppDataDir(), "about_music.mod");
            var res = System.Windows.Application.GetResourceStream(new Uri(AboutMusicResource));
            if (res == null) return;
            using (res.Stream)
            {
                if (!File.Exists(path) || new FileInfo(path).Length != res.Stream.Length)
                {
                    using var fs = File.Create(path);
                    res.Stream.CopyTo(fs);
                }
            }

            if (NativeBridge.syncterm_mod_load(path) != 1)
            {
                Debug.WriteLine("AudioService: About music load failed");
                return;
            }

            // Same volume path as a BBS tune (PlayMod), then AboutMusicGain on the samples
            float amp = ToAmplitude(_settingsService.Settings.ModPlayerVolume);
            NativeBridge.syncterm_mod_set_volume(amp);

            var src = new ChannelSource(new ModPlayerProvider { Looping = false }, null, OnAboutMusicEnded)
            {
                Volume = amp * AboutMusicGain
            };
            _aboutSource = src;
            AudioOutput.Music.Add(src);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioService: About music error: {ex.Message}");
            StopAboutMusic();
        }
    }

    /// <summary>Stop the About music at once (the box closed, or a BBS tune needs the player).</summary>
    public void StopAboutMusic()
    {
        var src = _aboutSource;
        if (src == null) return;
        // Clear first so the end callback leaves the native player alone; Detach waits out a render in progress
        _aboutSource = null;
        src.Detach();
        AudioOutput.Music.Remove(src);
        if (!_channels[0].IsTracker)
            NativeBridge.syncterm_mod_stop();
    }

    private void OnAboutMusicEnded(ChannelSource src)
    {
        RunOnUi(() =>
        {
            // Song ended on its own; a manual stop has already cleared the field
            if (_aboutSource != src) return;
            _aboutSource = null;
            AudioOutput.Music.Remove(src);
            if (!_channels[0].IsTracker)
                NativeBridge.syncterm_mod_stop();
        });
    }

    // ================================================================
    // SyncTERM audio APC
    // ================================================================

    // SyncTERM:A audio (doors like SyncDoom) is decoded, scheduled and mixed natively (native/apc_audio.c,
    // apc_mixer.c); this only carries that mix into the music output. It never touches the TAP+ channels.
    private SyncTermAudioSource? _syncTermAudio;

    /// <summary>
    /// Call before each connect: applies the soundtrack setting natively (while off, doors are told there is
    /// no audio) and hooks the native mix into the music output the first time it's on.
    /// </summary>
    public void PrepareSyncTermAudio()
    {
        bool enabled = _settingsService.Settings.SoundtrackEnabled;
        try
        {
            NativeBridge.syncterm_set_apc_audio_enabled(enabled ? 1 : 0);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return;
        }
        if (enabled && _syncTermAudio == null)
        {
            _syncTermAudio = new SyncTermAudioSource(_settingsService);
            AudioOutput.Music.Add(_syncTermAudio);
        }
    }

    /// <summary>The native SyncTERM mix (S16 stereo 44.1 kHz) at the soundtrack volume.</summary>
    private sealed class SyncTermAudioSource(SettingsService settings) : ISampleProvider
    {
        private short[] _pcm = [];

        public WaveFormat WaveFormat => AudioOutput.Format;

        public int Read(float[] buffer, int offset, int count)
        {
            int samples = count / 2 * 2;
            if (_pcm.Length < samples)
                _pcm = new short[samples];

            // Pulled even when silent, so native channels drain and Update notifications still fire
            int audible = NativeBridge.syncterm_apc_audio_pull(_pcm, samples / 2);
            var s = settings.Settings;
            float gain = s.SoundtrackEnabled ? ToAmplitude(s.ModPlayerVolume) : 0f;
            if (audible <= 0 || gain <= 0f)
            {
                Array.Clear(buffer, offset, samples);
            }
            else
            {
                float scale = gain / 32768f;
                for (int i = 0; i < samples; i++)
                    buffer[offset + i] = _pcm[i] * scale;
            }
            return samples; // always full: a permanent mixer input
        }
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

        // Oldest download first. Creation time, not LastWriteTime: a download's write time is stamped with the server's
        // Last-Modified (for If-Modified-Since), which can be years old and would get a new download pruned first.
        var sorted = files.OrderBy(f => f.CreationTimeUtc).ToArray();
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
        StopAboutMusic();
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
        public ChannelSource? Source;   // what this channel has in the mixer
        public ITrackReader? Reader;    // the decoded file behind Source (none for tracker tunes)
        public bool IsTracker;          // Source is rendering the native libxmp player
        public CancellationTokenSource? FadeCts;
        public float Volume = 1.0f;
        public bool Playing;
        public bool IsPaused;
        public string? CurrentFilename;
        public int PlayGeneration;      // bumped by every play/stop, so a play still waiting on a download knows it is stale

        // Queue for auto-advance playback
        public List<(string Filename, int DelaySec)> Queue = new();
        public int QueueIndex;
        public CancellationTokenSource? QueueDelayCts;
    }

    /// <summary>
    /// One playing sound as a mixer input: applies the channel volume, feeds the visualizer (ch0 only), plays silence
    /// while paused, and reports the end of its source once. Read runs under <see cref="SyncRoot"/>, so
    /// <see cref="Detach"/> returns only after any Read in progress, and nothing reads the source after that.
    /// </summary>
    private sealed class ChannelSource(ISampleProvider source, AudioAnalyzer? analyzer, Action<ChannelSource> ended)
        : ISampleProvider
    {
        private short[] _capture = [];
        private bool _detached;

        public WaveFormat WaveFormat => AudioOutput.Format;
        public object SyncRoot { get; } = new();

        /// <summary>Software volume multiplier (0.0 - 1.0) on the samples.</summary>
        public float Volume { get; set; } = 1.0f;

        public volatile bool Paused;

        public bool IsDetached
        {
            get { lock (SyncRoot) return _detached; }
        }

        public void Detach()
        {
            lock (SyncRoot) _detached = true;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int total = 0;
            bool endedNow = false;
            lock (SyncRoot)
            {
                if (_detached) return 0;
                if (Paused)
                {
                    Array.Clear(buffer, offset, count);
                    return count;
                }

                // Fill the whole request: the mixer drops an input the first time it comes up short
                while (total < count)
                {
                    int read = source.Read(buffer, offset + total, count - total);
                    if (read <= 0) break;
                    total += read;
                }

                float vol = Volume;
                if (vol != 1.0f)
                {
                    for (int i = 0; i < total; i++)
                        buffer[offset + i] *= vol;
                }

                if (analyzer != null && total >= 2)
                    FeedAnalyzer(buffer, offset, total / 2);

                if (total < count)
                {
                    _detached = true;
                    endedNow = true;
                }
            }
            if (endedNow)
                ended(this);
            return total;
        }

        private void FeedAnalyzer(float[] buffer, int offset, int frames)
        {
            int samples = frames * 2;
            if (_capture.Length < samples)
                _capture = new short[samples];
            for (int i = 0; i < samples; i++)
                _capture[i] = (short)Math.Clamp(buffer[offset + i] * 32767f, short.MinValue, short.MaxValue);
            analyzer!.FeedPcm(_capture, frames);
        }
    }

    /// <summary>
    /// Renders the native libxmp player as float samples. libxmp's output is already 44.1 kHz stereo, the mixer format.
    /// </summary>
    private sealed class ModPlayerProvider : ISampleProvider
    {
        public WaveFormat WaveFormat => AudioOutput.Format;

        /// <summary>
        /// Whether to loop the module when it reaches the end.
        /// </summary>
        public bool Looping { get; init; }

        // 500ms buffer at 44100Hz stereo (22050 frames * 2 channels)
        private readonly short[] _pcmBuffer = new short[22050 * 2];

        public int Read(float[] buffer, int offset, int count)
        {
            int written = 0;
            bool restarted = false;

            while (true)
            {
                int framesToRead = Math.Min((count - written) / 2, _pcmBuffer.Length / 2);
                if (framesToRead <= 0) break;

                int framesRead = NativeBridge.syncterm_mod_get_pcm(_pcmBuffer, framesToRead);
                if (framesRead <= 0)
                {
                    // A module that still renders nothing straight after a restart is over, looping or not
                    if (Looping && !restarted)
                    {
                        NativeBridge.syncterm_mod_restart();
                        restarted = true;
                        continue;
                    }
                    break;
                }
                restarted = false;

                int samples = framesRead * 2;
                for (int i = 0; i < samples; i++)
                    buffer[offset + written + i] = _pcmBuffer[i] / 32768f;
                written += samples;
            }

            return written;
        }
    }

    /// <summary>
    /// Wraps a track to loop playback indefinitely.
    /// </summary>
    private sealed class LoopingTrack(ITrackReader source) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            int totalRead = 0;
            bool rewound = false;
            while (totalRead < count)
            {
                int read = source.Read(buffer, offset + totalRead, count - totalRead);
                if (read > 0)
                {
                    totalRead += read;
                    rewound = false;
                    continue;
                }
                if (rewound) break; // nothing after rewinding (empty or unseekable): stop instead of spinning
                source.CurrentTime = TimeSpan.Zero; // Loop back to start
                rewound = true;
            }
            return totalRead;
        }
    }
}
