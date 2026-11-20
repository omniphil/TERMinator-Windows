using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace TERMinator.Windows.Services;

/// <summary>One platform's entry in latest.json.</summary>
public sealed record UpdateInfo(Version Version, string Url, long Size, string Sha256, IReadOnlyList<string> Notes);

/// <summary>
/// Help → Check for Updates. Manual only, nothing runs at startup. Fetches latest.json and its
/// signature from the website, checks the signature against the key built in here, then downloads
/// the installer and checks its size and SHA-256 against the signed manifest before running it.
/// The manifest is made and signed by tools/release_manifest.py.
/// </summary>
public static class UpdateService
{
    private const string ManifestUrl = "https://deadmodemsociety.com/terminator/downloads/latest.json";

    /// <summary>ECDSA P-256 public key (SubjectPublicKeyInfo). The private key is kept offline.</summary>
    private const string PublicKey =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEsgTI8QB4DFHN4YNvsncGKoKGWZh/RqhnnpUYsKwcCLTuzNfdiTJhJhMnHq3FQuwexqLgNu57XyfbXiLrN9fq/Q==";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };   // per-call timeouts below
        http.DefaultRequestHeaders.UserAgent.ParseAdd("TERMinator-Windows/" + Views.MainWindow.AppVersion);
        return http;
    }

    public static Version CurrentVersion => Version.Parse(Views.MainWindow.AppVersion);

    /// <summary>The Windows entry of the signed manifest. Throws if it can't be fetched or the signature is wrong.</summary>
    public static async Task<UpdateInfo> CheckAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        // The query string keeps a proxy or CDN from handing back an old copy.
        string bust = "?t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var body = await Http.GetByteArrayAsync(ManifestUrl + bust, timeout.Token);
        var sigText = await Http.GetStringAsync(ManifestUrl + ".sig" + bust, timeout.Token);

        using (var ecdsa = ECDsa.Create())
        {
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
            byte[] sig;
            try { sig = Convert.FromBase64String(sigText.Trim()); }
            catch (FormatException) { throw new InvalidDataException("The update information is damaged (bad signature)."); }
            if (!ecdsa.VerifyData(body, sig, HashAlgorithmName.SHA256))
                throw new InvalidDataException("The update information failed its signature check.");
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("windows", out var w))
            throw new InvalidDataException("No Windows version is listed yet.");
        var url = w.GetProperty("url").GetString() ?? "";
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The update's download address isn't https.");
        var notes = w.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.Array
            ? n.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
            : new List<string>();
        return new UpdateInfo(Version.Parse(w.GetProperty("version").GetString() ?? "0.0"), url,
            w.GetProperty("size").GetInt64(), w.GetProperty("sha256").GetString() ?? "", notes);
    }

    /// <summary>Downloads the installer to %TEMP%\TERMinator-update and returns its path once size and hash match.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double> progress, CancellationToken ct)
    {
        var dir = Path.Combine(Path.GetTempPath(), "TERMinator-update");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, Path.GetFileName(new Uri(info.Url).LocalPath));

        using (var resp = await Http.GetAsync(info.Url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[81920];
            long done = 0;
            int read;
            while ((read = await src.ReadAsync(buf, ct)) > 0)
            {
                if (done + read > info.Size)
                    throw new InvalidDataException("The download is bigger than expected.");
                await dst.WriteAsync(buf.AsMemory(0, read), ct);
                sha.AppendData(buf, 0, read);
                done += read;
                progress.Report((double)done / Math.Max(1, info.Size));
            }
            if (done != info.Size)
                throw new InvalidDataException("The download was cut short.");
            if (!Convert.ToHexString(sha.GetHashAndReset()).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The download doesn't match the signed checksum.");
        }
        return path;
    }

    /// <summary>
    /// Runs the installer silently. It closes every TERMinator window (Restart Manager), upgrades in
    /// place and starts TERMinator again (/RELAUNCH=1, see installer/TERMinator.iss). False if the
    /// user said no to the Windows admin prompt.
    /// </summary>
    public static bool RunInstaller(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path, "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RELAUNCH=1")
            {
                UseShellExecute = true   // lets Windows show the admin prompt the installer needs
            });
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)   // ERROR_CANCELLED
        {
            return false;
        }
    }

    /// <summary>Other TERMinator processes (one per BBS window) the installer will close.</summary>
    public static int OtherInstances()
    {
        using var me = Process.GetCurrentProcess();
        var all = Process.GetProcessesByName(me.ProcessName);
        int others = all.Count(p => p.Id != me.Id);
        foreach (var p in all) p.Dispose();
        return others;
    }
}
