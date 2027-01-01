namespace CloudInit.Util;

public interface ILog
{
    void Debug(string message);
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}

/// <summary>Writes to a log file and optionally the console, and remembers warnings and errors.</summary>
public sealed class Logger : ILog, IDisposable
{
    readonly object _lock = new();
    StreamWriter? _file;
    public bool Console { get; set; } = true;
    public bool Verbose { get; set; }
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();

    public Logger(string? path = null)
    {
        if (path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        }
        catch (Exception) { _file = null; }
    }

    void Write(string level, string message)
    {
        lock (_lock)
        {
            _file?.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss,fff} - {level} - {message}");
            if (Console && (Verbose || level != "DEBUG"))
                System.Console.Error.WriteLine(level == "INFO" ? message : $"{level}: {message}");
        }
    }

    public void Debug(string m) => Write("DEBUG", m);
    public void Info(string m) => Write("INFO", m);
    public void Warn(string m) { lock (_lock) Warnings.Add(m); Write("WARNING", m); }
    public void Error(string m) { lock (_lock) Errors.Add(m); Write("ERROR", m); }
    /// <summary>Closes the log file. Later messages still reach the console.</summary>
    public void Dispose()
    {
        lock (_lock) { _file?.Dispose(); _file = null; }
    }
}

public sealed class MemoryLog : ILog
{
    public List<string> Lines { get; } = new();
    public void Debug(string m) => Lines.Add("DEBUG " + m);
    public void Info(string m) => Lines.Add("INFO " + m);
    public void Warn(string m) => Lines.Add("WARN " + m);
    public void Error(string m) => Lines.Add("ERROR " + m);
    public IEnumerable<string> Warnings => Lines.Where(l => l.StartsWith("WARN "));
    public IEnumerable<string> Errors => Lines.Where(l => l.StartsWith("ERROR "));
}
