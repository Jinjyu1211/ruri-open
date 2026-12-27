using Ruri.Core.Execution;
using Ruri.Core.Integrations;

namespace Ruri.Planning.Execution;

internal static class ExternalRunResultMapper
{
    public static PlanStepExecutionResult Map(ExternalRunResult result)
        => result.Deferred && result.Disposition == ExternalRunDisposition.Rejected
            ? PlanStepExecutionResult.Defer(result.Detail ?? "请求已延后。")
            : result.Disposition switch
        {
            ExternalRunDisposition.Rejected => PlanStepExecutionResult.Rejected(result.Detail ?? "外部插件拒绝了请求。"),
            ExternalRunDisposition.Completed => PlanStepExecutionResult.Completed(result.Detail),
            ExternalRunDisposition.Cancelled => PlanStepExecutionResult.Cancelled(result.Detail),
            ExternalRunDisposition.Indeterminate => PlanStepExecutionResult.Indeterminate(result.Detail ?? "外部插件的结果无法确认。"),
            _ => PlanStepExecutionResult.Indeterminate("外部插件返回了未知结果。"),
        };

    public static PlanStepExecutionResult? RejectUnavailableOrBusy(IntegrationStatus status)
    {
        if (!status.IsAvailable)
        {
            return PlanStepExecutionResult.Rejected(
                status.Detail ?? $"{status.IntegrationName} 不可用。");
        }

        return status.IsBusy
            ? PlanStepExecutionResult.Rejected($"{status.IntegrationName} 正忙。")
            : null;
    }
}
