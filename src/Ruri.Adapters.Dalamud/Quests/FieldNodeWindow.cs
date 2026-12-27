using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Work;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>The gathering window through <see cref="QuestFieldDriver"/>.</summary>
public sealed class FieldNodeWindow(QuestFieldDriver field) : IQuestNodeWindow
{
    private readonly QuestFieldDriver _field = field ?? throw new ArgumentNullException(nameof(field));

    public Task<bool> IsOpenAsync(CancellationToken ct) => _field.IsGatheringAsync(ct);

    public Task<IReadOnlyList<uint>> SlotsAsync(CancellationToken ct) => _field.ReadGatheringSlotsAsync(ct);

    /// <summary>One swing, to its end.</summary>
    public async Task<bool> GatherAsync(int slot, CancellationToken ct)
    {
        if (!await _field.GatherSlotAsync(slot, ct).ConfigureAwait(false))
            return false;
        await _field.WaitSwingAsync(ct).ConfigureAwait(false);
        return true;
    }

    public Task CloseAsync(CancellationToken ct) => _field.CloseGatheringAsync(ct);
}
