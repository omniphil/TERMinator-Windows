using System.IO;
using System.Threading;

namespace TERMinator.Windows.Services;

/// <summary>
/// One lock shared by every TERMinator process, around each read-modify-write of the files in %AppData%\TERMinator
/// (settings, phonebook, call log). Each BBS runs in a process of its own (App.SessionConnection), so the main window
/// and any number of sessions may save the same file at once; every save re-reads the file under this lock and merges
/// its own changes into it, instead of writing out a copy loaded minutes ago.
/// </summary>
public static class AppDataLock
{
    private static readonly Mutex s_mutex = new(false, @"Local\TERMinator-AppData");

    /// <summary>Held until disposed. Waits up to 5 s; a lock held longer than that (a hung process) is ignored rather
    /// than hanging this one.</summary>
    public static IDisposable Acquire()
    {
        bool held;
        try
        {
            held = s_mutex.WaitOne(5000);
        }
        catch (AbandonedMutexException)
        {
            held = true;    // a process died holding it: the file itself is still whole (writes are atomic)
        }
        return new Releaser(held);
    }

    /// <summary>Writes the file whole or not at all: to a temporary file beside it, then swapped into place.</summary>
    public static void WriteAtomic(string path, string text)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir != null)
            Directory.CreateDirectory(dir);
        string temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>When the file last changed, or MinValue when it doesn't exist.</summary>
    public static DateTime Stamp(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private sealed class Releaser(bool held) : IDisposable
    {
        private bool _held = held;

        public void Dispose()
        {
            if (_held)
            {
                _held = false;
                s_mutex.ReleaseMutex();
            }
        }
    }
}
