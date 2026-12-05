using System.Globalization;
using System.IO.Abstractions;

namespace Decluttr.Core.Logging;

/// <summary>
/// Appends a line for every action Decluttr takes to <c>%LocalAppData%\Decluttr\logs\decluttr-yyyyMMdd.log</c>.
/// Logging must never stop an action, so write failures are swallowed.
/// </summary>
public sealed class ActionLog
{
    private readonly IFileSystem _fileSystem;
    private readonly string _folder;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _lock = new();

    public ActionLog(IFileSystem fileSystem, string folder, Func<DateTimeOffset>? now = null)
    {
        _fileSystem = fileSystem;
        _folder = folder;
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public string CurrentFile => _fileSystem.Path.Combine(_folder, $"decluttr-{_now():yyyyMMdd}.log");

    public void Write(string category, string message)
    {
        DateTimeOffset now = _now();
        string line = $"{now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)} [{category}] {message.Replace("\r", " ").Replace("\n", " ")}{Environment.NewLine}";
        lock (_lock)
        {
            try
            {
                _fileSystem.Directory.CreateDirectory(_folder);
                _fileSystem.File.AppendAllText(CurrentFile, line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Never let logging break an uninstall.
            }
        }
    }
}
