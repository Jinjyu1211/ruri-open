using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Automation;
using Ruri.Core.Models;

namespace Ruri.Core.Interfaces;

public interface IRepairService
{
    RepairStatusSnapshot GetStatus();

    Task<AutomationResult> RepairAsync(
        int thresholdPercent = 20,
        bool preferNpc = false,
        CancellationToken cancellationToken = default);
}

public interface IMateriaExtractionService
{
    MateriaExtractionStatusSnapshot GetStatus();

    Task<AutomationResult> ExtractAsync(
        uint? itemId = null,
        CancellationToken cancellationToken = default);
}

public interface IEquipmentService : IEquipmentAdvisor
{
    Task<AutomationResult> EquipOptimalAsync(CancellationToken cancellationToken = default);
}

public interface IExchangeService
{
    ExchangeStatusSnapshot GetStatus();

    Task<AutomationResult> ExchangeAsync(
        ExchangeTarget target,
        CancellationToken cancellationToken = default);
}

public interface ICombatAutomationService
{
    CombatAutomationStatus GetStatus();

    Task<AutomationResult> StartAsync(
        string? rotation = null,
        CancellationToken cancellationToken = default);

    Task<AutomationResult> StopAsync(CancellationToken cancellationToken = default);
}

public interface IQuestAutomationService
{
    QuestAutomationStatus GetStatus();

    Task<AutomationResult> StartQuestAsync(string questId, bool single = false, CancellationToken cancellationToken = default);

    Task<AutomationResult> ImportPriorityAsync(string encodedPriority, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a quest chain and returns once Questionable confirms it is running, so a caller
    /// can supervise the run itself (Completed = running, anything else = not started).
    /// </summary>
    Task<AutomationResult> BeginQuestAsync(string questId, CancellationToken cancellationToken = default);

    /// <summary>Imports a priority list and starts it; returns once the run is confirmed.</summary>
    Task<AutomationResult> BeginPriorityAsync(string encodedPriority, CancellationToken cancellationToken = default);

    Task<AutomationResult> StopAsync(CancellationToken cancellationToken = default);
}

public interface IDesynthesisService
{
    DesynthesisStatus GetStatus(uint itemId);

    Task<AutomationResult> DesynthAsync(
        uint itemId,
        int quantity = 1,
        CancellationToken cancellationToken = default);
}

public interface IExpeditionService
{
    ExpeditionStatus GetStatus();

    Task<AutomationResult> RunDutyLoopAsync(
        uint territoryId,
        int loops = 1,
        CancellationToken cancellationToken = default);

    Task<AutomationResult> StopAsync(CancellationToken cancellationToken = default);
}
