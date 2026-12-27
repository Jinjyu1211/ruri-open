using System;
using System.Globalization;
using System.IO;
using System.Text;
using Dalamud.Plugin.Services;
using Serilog;
using Serilog.Events;

namespace Ruri;

/// <summary>
/// Dalamud's log plus a small file of ruri's own (ruri.log in the plugin's config directory, one
/// older file kept). Dalamud stops writing its log at 100 MB, and another plugin throwing on every
/// frame gets it there in minutes (2026-11-23), after which nothing ruri does can be seen.
/// </summary>
internal sealed class RuriFileLog : IPluginLog, IDisposable
{
    private const long MaxBytes = 8 * 1024 * 1024;
    private readonly IPluginLog _inner;
    private readonly LogFileWriter _file;

    public RuriFileLog(IPluginLog inner, string directory)
    {
        _inner = inner;
        _file = new LogFileWriter(
            Path.Combine(directory, "ruri.log"), MaxBytes, message => inner.Warning($"[Log] ruri.log cannot be written: {message}"));
    }

    public ILogger Logger => _inner.Logger;

    public LogEventLevel MinimumLogLevel
    {
        get => _inner.MinimumLogLevel;
        set => _inner.MinimumLogLevel = value;
    }

    public void Fatal(string messageTemplate, params object[] values) => Write(LogEventLevel.Fatal, null, messageTemplate, values);
    public void Fatal(Exception? exception, string messageTemplate, params object[] values) => Write(LogEventLevel.Fatal, exception, messageTemplate, values);
    public void Error(string messageTemplate, params object[] values) => Write(LogEventLevel.Error, null, messageTemplate, values);
    public void Error(Exception? exception, string messageTemplate, params object[] values) => Write(LogEventLevel.Error, exception, messageTemplate, values);
    public void Warning(string messageTemplate, params object[] values) => Write(LogEventLevel.Warning, null, messageTemplate, values);
    public void Warning(Exception? exception, string messageTemplate, params object[] values) => Write(LogEventLevel.Warning, exception, messageTemplate, values);
    public void Information(string messageTemplate, params object[] values) => Write(LogEventLevel.Information, null, messageTemplate, values);
    public void Information(Exception? exception, string messageTemplate, params object[] values) => Write(LogEventLevel.Information, exception, messageTemplate, values);
    public void Info(string messageTemplate, params object[] values) => Write(LogEventLevel.Information, null, messageTemplate, values);
    public void Info(Exception? exception, string messageTemplate, params object[] values) => Write(LogEventLevel.Information, exception, messageTemplate, values);
    public void Debug(string messageTemplate, params object[] values) => Write(LogEventLevel.Debug, null, messageTemplate, values);
    public void Debug(Exception? exception, string messageTemplate, params object[] values) => Write(LogEventLevel.Debug, exception, messageTemplate, values);
    public void Verbose(string messageTemplate, params object[] values) => Write(LogEventLevel.Verbose, null, messageTemplate, values);
    public void Verbose(Exception? exception, string messageTemplate, params object[] values) => Write(LogEventLevel.Verbose, exception, messageTemplate, values);

    public void Write(LogEventLevel level, Exception? exception, string messageTemplate, params object[] values)
    {
        _inner.Write(level, exception, messageTemplate, values);
        if (level >= LogEventLevel.Information)
            WriteFile(level, exception, messageTemplate, values);
    }

    private void WriteFile(LogEventLevel level, Exception? exception, string template, object[] values)
    {
        var line = new StringBuilder(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(" [").Append(level.ToString()[..3].ToUpperInvariant()).Append("] [ruri] ").Append(template);
        if (values.Length > 0)
            line.Append(" | ").AppendJoin(", ", values);
        if (exception is not null)
            line.AppendLine().Append(exception);
        _file.Write(line.ToString());
    }

    public void Dispose() => _file.Dispose();
}
