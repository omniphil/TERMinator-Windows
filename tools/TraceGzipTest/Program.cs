// TraceGzipTest: the inflate + size cap + hash check a TRACE gzip upload (Put ... enc=gz) goes through.
// dotnet run                 -- built-in cases
// dotnet run -- <dir>        -- also every <name>.gz in <dir> against <name> (e.g. Rainwire's gzip -9 of fonts.bin)
using System.IO.Compression;
using System.Security.Cryptography;
using TERMinator.Windows.Services;

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
    if (!ok) failures++;
}
static byte[] Gzip(byte[] b)
{
    var ms = new MemoryStream();
    using (var z = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(b);
    return ms.ToArray();
}
static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

var text = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("TRACE gzip upload test. ", 20000)));
var gz = Gzip(text);
var back = TraceGzip.Gunzip(gz, text.Length);
Check(back != null && Sha(back) == Sha(text), $"round trip {text.Length} -> {gz.Length} bytes, hash matches");
Check(TraceGzip.Gunzip(gz, text.Length - 1) == null, "declared size one short: refused (stops at size + 1)");
Check(TraceGzip.Gunzip(gz, text.Length + 1) == null, "declared size one long: refused");
Check(TraceGzip.Gunzip(gz[..(gz.Length / 2)], text.Length) == null, "truncated stream: refused");
var bad = (byte[])gz.Clone(); bad[gz.Length / 2] ^= 0x55;
var badOut = TraceGzip.Gunzip(bad, text.Length);
Check(badOut == null || Sha(badOut) != Sha(text), "corrupted stream: refused or fails the hash");
Check(TraceGzip.Gunzip(text, text.Length) == null, "not gzip at all: refused");
Check(TraceGzip.Gunzip([], 10) == null && TraceGzip.Gunzip(gz, 0) == null, "empty / zero size: refused");
var bomb = Gzip(new byte[256 << 20]);   // 256 MB of zeros in ~256 KB
var sw = System.Diagnostics.Stopwatch.StartNew();
Check(TraceGzip.Gunzip(bomb, 2 << 20) == null, $"zip bomb ({bomb.Length} bytes -> 256 MB) under a 2 MB declared size: refused in {sw.ElapsedMilliseconds} ms");
var noise = RandomNumberGenerator.GetBytes(1 << 20);
var noiseGz = Gzip(noise);
Check(noiseGz.Length <= TraceGzip.MaxCompressed(noise.Length), $"incompressible 1 MB gzips to {noiseGz.Length}, within MaxCompressed {TraceGzip.MaxCompressed(noise.Length)}");
var concat = Gzip(text[..1000]).Concat(Gzip(text[1000..])).ToArray();
var concatOut = TraceGzip.Gunzip(concat, text.Length);
Check(concatOut != null && Sha(concatOut) == Sha(text), "two gzip members back to back: the whole file");

if (args.Length > 0)
    foreach (var f in Directory.GetFiles(args[0], "*.gz"))
    {
        var raw = f[..^3];
        if (!File.Exists(raw)) continue;
        var want = File.ReadAllBytes(raw);
        var got = TraceGzip.Gunzip(File.ReadAllBytes(f), want.Length);
        Check(got != null && Sha(got) == Sha(want), $"{Path.GetFileName(f)} ({new FileInfo(f).Length} bytes) -> {want.Length} bytes, hash matches");
    }

Console.WriteLine(failures == 0 ? "all passed" : $"{failures} failed");
return failures == 0 ? 0 : 1;
