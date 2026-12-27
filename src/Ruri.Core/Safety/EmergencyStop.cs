using System;
using Ruri.Core.Interfaces;

namespace Ruri.Core.Safety;

/// <summary>
/// Emergency stop mechanism for crafting automation.
/// Thread-safe, fail-closed: once triggered, cannot be reset
/// until explicitly acknowledged.
/// </summary>
public sealed class EmergencyStop
{
    private volatile bool _triggered;
    private readonly ILogger _logger;
    private readonly object _lock = new();

    public EmergencyStop(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Whether emergency stop has been triggered.
    /// </summary>
    public bool IsTriggered => _triggered;

    /// <summary>
    /// Trigger emergency stop. All automation must cease immediately.
    /// </summary>
    public void Trigger(string reason)
    {
        lock (_lock)
        {
            if (!_triggered)
            {
                _triggered = true;
                _logger.Error($"[EmergencyStop] TRIGGERED: {reason}");
                TriggeredAt = DateTime.UtcNow;
                TriggerReason = reason;
            }
        }
    }

    /// <summary>
    /// Acknowledge and reset the emergency stop.
    /// Should only be called after the user has confirmed awareness.
    /// </summary>
    public void Acknowledge()
    {
        lock (_lock)
        {
            if (_triggered)
            {
                _logger.Information("[EmergencyStop] Acknowledged and reset");
                _triggered = false;
                TriggerReason = null;
                TriggeredAt = null;
            }
        }
    }

    /// <summary>
    /// Check if automation can proceed. Throws if emergency stop is active.
    /// </summary>
    public void ThrowIfTriggered()
    {
        if (_triggered)
            throw new EmergencyStopException(TriggerReason ?? "已紧急停止");
    }

    public DateTime? TriggeredAt { get; private set; }
    public string? TriggerReason { get; private set; }
}

/// <summary>
/// Exception thrown when automation is attempted while emergency stop is active.
/// </summary>
public sealed class EmergencyStopException : Exception
{
    public EmergencyStopException(string reason) : base($"已紧急停止：{reason}") { }
}
