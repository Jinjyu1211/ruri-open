using System;
using System.Collections.Generic;
using System.Threading;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Core.Crafting;

/// <summary>Read access to the last known stats of the current character's crafting jobs.</summary>
public interface ICrafterStatsSource
{
    /// <summary>
    /// A copy of the last stats observed for the current character on
    /// <paramref name="classJobId"/>, or null when unknown (or when no character is known).
    /// </summary>
    CrafterStatsSnapshot? Get(uint classJobId);
}

/// <summary>
/// Thread-safe memory of the stats each character's crafting jobs had when last observed.
/// The current character is the one from the latest logged-in observation, so stats of an
/// alt are never used for another character. The plugin persists <see cref="Export"/> with
/// its configuration so estimates survive restarts.
/// </summary>
public sealed class CrafterStatsMemory : ICrafterStatsSource
{
    private readonly object _gate = new();
    private readonly Dictionary<(ulong CharacterId, uint ClassJobId), CrafterStatsSnapshot> _stats = [];
    private ulong _currentCharacter;
    private long _version;

    public CrafterStatsMemory(IEnumerable<CrafterStatsSnapshot>? persisted = null)
    {
        if (persisted is null)
            return;
        foreach (var snapshot in persisted)
        {
            if (snapshot is { IsUsable: true })
                _stats[(snapshot.CharacterId, snapshot.ClassJobId)] = snapshot.Clone();
        }
    }

    /// <summary>Incremented whenever stored stats change.</summary>
    public long Version => Interlocked.Read(ref _version);

    public CrafterStatsSnapshot? Get(uint classJobId)
    {
        lock (_gate)
        {
            return _currentCharacter != 0
                   && _stats.TryGetValue((_currentCharacter, classJobId), out var snapshot)
                ? snapshot.Clone()
                : null;
        }
    }

    /// <summary>
    /// Tracks the current character and records the current crafting job's unbuffed stats; returns true
    /// when stored stats changed.
    /// </summary>
    public bool Observe(GameState state, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_gate)
            _currentCharacter = state.IsLoggedIn ? state.CharacterId : 0;
        if (!state.IsLoggedIn)
            return false;

        // Stats are stored without food/medicine buffs, so a buff that happened to be active
        // is not counted again when the plan check adds the consumables the craft will use.
        // Stats under an unreadable buff are not recorded at all.
        if (state.BaseCraftingStats is not { } baseStats)
            return false;

        var snapshot = new CrafterStatsSnapshot
        {
            CharacterId = state.CharacterId,
            ClassJobId = state.CurrentClassJobId,
            Level = state.CurrentLevel,
            Craftsmanship = baseStats.Craftsmanship,
            Control = baseStats.Control,
            CraftingPoints = baseStats.CraftingPoints,
            UnlockedManipulation = state.UnlockedManipulation,
            Specialist = state.Specialist,
            IsBaseStats = true,
            ObservedAtUtc = nowUtc,
        };
        if (!snapshot.IsUsable)
            return false;

        lock (_gate)
        {
            var key = (snapshot.CharacterId, snapshot.ClassJobId);
            if (_stats.TryGetValue(key, out var existing) && existing.HasSameStats(snapshot))
                return false;
            _stats[key] = snapshot;
        }

        Interlocked.Increment(ref _version);
        return true;
    }

    /// <summary>
    /// Stores a gear-set estimate for a job that has no live observation yet (or only an older
    /// estimate). Returns true when stored stats changed.
    /// </summary>
    public bool ObserveEstimate(CrafterStatsSnapshot estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        if (!estimate.IsUsable || !estimate.IsGearsetEstimate)
            return false;
        lock (_gate)
        {
            var key = (estimate.CharacterId, estimate.ClassJobId);
            if (_stats.TryGetValue(key, out var existing)
                && (!existing.IsGearsetEstimate || existing.HasSameStats(estimate)))
            {
                return false;
            }

            _stats[key] = estimate.Clone();
        }

        Interlocked.Increment(ref _version);
        return true;
    }

    /// <summary>Independent copy of every stored snapshot (for persistence).</summary>
    public List<CrafterStatsSnapshot> Export()
    {
        lock (_gate)
        {
            var copy = new List<CrafterStatsSnapshot>(_stats.Count);
            foreach (var snapshot in _stats.Values)
                copy.Add(snapshot.Clone());
            return copy;
        }
    }
}

/// <summary>
/// Game-state provider decorator that feeds every observed state into a
/// <see cref="CrafterStatsMemory"/>. Every component reads game state through the provider,
/// so the memory stays current without a separate polling loop.
/// </summary>
public sealed class StatsRecordingGameStateProvider(
    IGameStateProvider inner,
    CrafterStatsMemory memory,
    Action? onStatsChanged = null) : IGameStateProvider
{
    private readonly IGameStateProvider _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly CrafterStatsMemory _memory = memory ?? throw new ArgumentNullException(nameof(memory));

    public GameState GetState()
    {
        var state = _inner.GetState();
        try
        {
            if (_memory.Observe(state, DateTimeOffset.UtcNow))
                onStatsChanged?.Invoke();
        }
        catch
        {
            // Recording is a convenience for planning estimates; it must never break a state read.
        }

        return state;
    }
}
