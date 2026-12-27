using System;

namespace Ruri.Core.Interfaces;

/// <summary>
/// Core logging interface. Implemented by Infrastructure using Dalamud PluginLog.
/// </summary>
public interface ILogger
{
    void Debug(string message);
    void Information(string message);
    void Warning(string message);
    void Error(string message);
    void Error(Exception ex, string message);
}
