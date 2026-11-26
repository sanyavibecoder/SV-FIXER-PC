using System.Globalization;
using System.IO;
using System.Security;
using System.Text;

namespace ronet111;

internal sealed class DiagnosticJournal(string path, string? session = null, Func<DateTimeOffset>? now = null)
{
    internal const int DisplayLimit = 500;
    internal const int MaxFileBytes = 256 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private readonly object sync = new();
    internal string Session { get; } = session ?? Guid.NewGuid().ToString("N")[..8];
    internal string FilePath => path;
    internal string? LastError { get; private set; }

    internal string[] Load()
    {
        lock (sync)
        {
            var entries = new Queue<string>();
            LastError = null;
            foreach (string file in new[] { path + ".previous", path })
            {
                try
                {
                    foreach (string line in ReadTail(file))
                    {
                        string clean = SupportReport.Clean(line);
                        if (clean.Length == 0) continue;
                        if (entries.Count == DisplayLimit) entries.Dequeue();
                        entries.Enqueue(clean);
                    }
                }
                catch (Exception error) when (StorageError(error)) { LastError = SupportReport.Clean(error.Message); }
            }
            return entries.ToArray();
        }
    }

    internal string[] Append(string message) => Append(message, out _);

    internal string[] Append(string message, out string? storageError)
    {
        lock (sync)
        {
            string prefix = (now?.Invoke() ?? DateTimeOffset.Now).ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture) +
                " [" + Session + "] ";
            // Redact before persisting; exporting a report is not the first privacy boundary.
            string[] entries = message.Split('\n').Select(line => SupportReport.Clean(line, SupportReport.MaxLine - prefix.Length))
                .Where(line => line.Length > 0)
                .Take(100).Select(line => prefix + line).ToArray();
            LastError = null;
            try
            {
                if (entries.Length > 0) Write(entries);
            }
            catch (Exception error) when (StorageError(error)) { LastError = SupportReport.Clean(error.Message); }
            storageError = LastError;
            return entries;
        }
    }

    private void Write(string[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var current = new FileInfo(path);
        string previous = path + ".previous";
        RepairOversizedFile(new FileInfo(previous));
        RepairOversizedFile(current);
        long length = current.Exists ? current.Length : 0;
        bool needsSeparator = length > 0 && !EndsWithNewline(path);
        foreach (string entry in entries)
        {
            string text = (needsSeparator ? "\n" : "") + entry + "\n";
            int bytes = Utf8.GetByteCount(text);
            if (length + bytes > MaxFileBytes)
            {
                File.Move(path, previous, overwrite: true);
                length = 0;
                text = entry + "\n";
                bytes = Utf8.GetByteCount(text);
            }
            File.AppendAllText(path, text, Utf8);
            length += bytes;
            needsSeparator = false;
        }
    }

    private static bool EndsWithNewline(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return stream.Length == 0 || (stream.Seek(-1, SeekOrigin.End) >= 0 && stream.ReadByte() == '\n');
    }

    private static void RepairOversizedFile(FileInfo file)
    {
        if (!file.Exists || file.Length <= MaxFileBytes) return;
        var entries = new Queue<string>();
        int bytes = 0;
        foreach (string raw in ReadTail(file.FullName))
        {
            string line = SupportReport.Clean(raw);
            if (line.Length == 0) continue;
            int size = Utf8.GetByteCount(line) + 1;
            while (bytes + size > MaxFileBytes) bytes -= Utf8.GetByteCount(entries.Dequeue()) + 1;
            entries.Enqueue(line);
            bytes += size;
        }
        string temporary = file.FullName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, string.Concat(entries.Select(line => line + "\n")), Utf8);
            File.Move(temporary, file.FullName, overwrite: true);
            file.Refresh();
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (StorageError(error)) { }
        }
    }

    internal bool Clear()
    {
        lock (sync)
        {
            LastError = null;
            try { File.Delete(path); File.Delete(path + ".previous"); return true; }
            catch (Exception error) when (StorageError(error)) { LastError = SupportReport.Clean(error.Message); return false; }
        }
    }

    private static IEnumerable<string> ReadTail(string file)
    {
        if (!File.Exists(file)) yield break;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = stream.Length;
        long start = Math.Max(0, length - MaxFileBytes);
        bool partial = false;
        if (start > 0)
        {
            stream.Position = start - 1;
            partial = stream.ReadByte() != '\n';
        }
        stream.Position = start;
        var bytes = new byte[(int)(length - start)];
        int count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        int offset = partial ? Array.IndexOf(bytes, (byte)'\n', 0, count) + 1 : 0;
        if (partial && offset == 0) yield break;
        using var reader = new StringReader(Utf8.GetString(bytes, offset, count - offset));
        while (reader.ReadLine() is { } line) yield return line;
    }

    private static bool StorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;
}
