using System;

namespace Ruri.Infrastructure.Interfaces;

public interface ILogger
{
    void Debug(string message);
    void Information(string message);
    void Warning(string message);
    void Error(string message);
    void Error(Exception ex, string message);
}
