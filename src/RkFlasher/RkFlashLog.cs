using System;
using System.IO;

namespace RkFlasher;

/// <summary>
/// The record of one write, kept on disk: every line the window shows plus
/// the wire itself (each request and reply, long payloads cut short), each
/// stamped to the millisecond and flushed as it is written -- so the file
/// is complete up to the last frame even if the app dies mid-flash, which
/// is exactly when it is wanted.
/// </summary>
public sealed class RkFlashLog : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly object _lock = new();

    /// <summary>Where this log is being written.</summary>
    public string FilePath { get; }

    /// <summary>The folder flash logs go to unless another is named.</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RKFlasher", "logs");

    /// <param name="kind">The file name's first word: "flash", or "dump" for a read.</param>
    public RkFlashLog(string directory = null, string kind = "flash")
    {
        directory ??= DefaultDirectory;
        Directory.CreateDirectory(directory);
        string stem = kind + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string path = Path.Combine(directory, stem + ".log");
        for (int n = 2; File.Exists(path); n++)          // two writes inside one second
            path = Path.Combine(directory, stem + "-" + n + ".log");
        FilePath = path;
        _writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true,
        };
    }

    /// <summary>A line as the window shows it (multi-line messages keep their lines).</summary>
    public void Line(string text)
    {
        string stamp = DateTime.Now.ToString("HH:mm:ss.fff");
        lock (_lock)
        {
            foreach (string part in (text ?? "").Split('\n'))
                _writer.WriteLine(stamp + "  " + part.TrimEnd('\r'));
        }
    }

    /// <summary>A wire line from IsoTp.Trace, set in from the narrative.</summary>
    public void Wire(string text) => Line("    " + text);

    public void Dispose()
    {
        lock (_lock)
            _writer.Dispose();
    }
}
