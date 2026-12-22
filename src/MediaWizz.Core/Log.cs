using System.Globalization;
using System.Text;

namespace MediaWizz;

/// <summary>Daily log files in the data folder, kept for 30 days.</summary>
public sealed class Log
{
    private readonly string _directory;
    private readonly Lock _gate = new();

    public Log(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
        foreach (var old in Directory.GetFiles(directory, "mediawizz-*.log")
                     .Where(f => File.GetLastWriteTime(f) < DateTime.Now.AddDays(-30)))
        {
            try { File.Delete(old); } catch (IOException) { }
        }
    }

    public string Directory_ => _directory;

    public string CurrentFile => Path.Combine(_directory, $"mediawizz-{DateTime.Now:yyyyMMdd}.log");

    public void Info(string message) => Write("INFO ", message);
    public void Warn(string message) => Write("WARN ", message);
    public void Error(string message, Exception? e = null) => Write("ERROR", e is null ? message : $"{message}: {e}");

    private void Write(string level, string message)
    {
        var line = $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} {level} {message}{Environment.NewLine}";
        lock (_gate)
        {
            try
            {
                File.AppendAllText(CurrentFile, line, new UTF8Encoding(false));
            }
            catch (IOException)
            {
                // A log line is not worth stopping the service for.
            }
        }
    }
}
