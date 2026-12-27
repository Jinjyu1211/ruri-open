using System.Text.Json;
using System.Text.Json.Serialization;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Config;

/// <summary>
/// Loads and saves <see cref="CosmicConfiguration"/> as one JSON file. <see cref="SaveNow"/> writes
/// immediately; <see cref="MarkDirty"/> coalesces UI edits and writes after 500 ms of quiet
/// (<see cref="Tick"/> is called from the framework loop).
/// </summary>
public sealed class CosmicConfigStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(500);
    private readonly string? _path;
    private readonly Action<string>? _warn;
    private DateTime _dirtySince = DateTime.MaxValue;

    public CosmicConfigStore(string? path, Action<string>? warn = null)
    {
        _path = path;
        _warn = warn;
        Config = Load(path, warn);
    }

    public CosmicConfiguration Config { get; private set; }

    public bool IsDirty => _dirtySince != DateTime.MaxValue;

    /// <summary>Bumped on every MarkDirty/SaveNow/Replace; lets UI caches notice config edits.</summary>
    public int Version { get; private set; }

    public static CosmicConfiguration Load(string? path, Action<string>? warn = null)
    {
        CosmicConfiguration? cfg = null;
        if (path != null && File.Exists(path))
        {
            try
            {
                cfg = JsonSerializer.Deserialize<CosmicConfiguration>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception ex)
            {
                warn?.Invoke($"宇宙探索配置读取失败，已使用默认值：{ex.Message}");
                try
                {
                    File.Copy(path, path + ".bad", overwrite: true);
                }
                catch
                {
                    // best effort backup
                }
            }
        }

        cfg ??= new CosmicConfiguration();
        CosmicConfigMigration.Apply(cfg);
        return cfg;
    }

    public void MarkDirty(DateTime? now = null)
    {
        Version++;
        if (_dirtySince == DateTime.MaxValue)
            _dirtySince = now ?? DateTime.UtcNow;
    }

    public void Tick(DateTime? now = null)
    {
        if (_dirtySince != DateTime.MaxValue && (now ?? DateTime.UtcNow) - _dirtySince >= Debounce)
            SaveNow();
    }

    public void SaveNow()
    {
        Version++;
        _dirtySince = DateTime.MaxValue;
        if (_path == null)
            return;
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Config, JsonOptions));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"宇宙探索配置保存失败：{ex.Message}");
        }
    }

    public void Replace(CosmicConfiguration config)
    {
        Config = config;
        CosmicConfigMigration.Apply(Config);
        SaveNow();
    }
}

/// <summary>Version-by-version migration (ruri's own versions) plus default repairs.</summary>
public static class CosmicConfigMigration
{
    public static bool Apply(CosmicConfiguration cfg)
    {
        var changed = false;
        if (cfg.Version < 1)
        {
            cfg.Version = 1;
            changed = true;
        }

        changed |= RepairDefaults(cfg);
        return changed;
    }

    private static bool RepairDefaults(CosmicConfiguration cfg)
    {
        var changed = false;
        cfg.Stop ??= new();
        cfg.Gathering ??= new();
        cfg.Maintenance ??= new();
        cfg.Movement ??= new();
        cfg.Drone ??= new();
        cfg.Lottery ??= new();
        cfg.Shop ??= new();
        cfg.Safety ??= new();
        cfg.Overlay ??= new();
        cfg.Ui ??= new();
        cfg.Missions ??= [];
        cfg.LearnedScores ??= [];
        cfg.StandardCraft ??= new();
        cfg.ExpertCraft ??= new() { Strategy = CraftStrategy.Expert };

        if (cfg.Gathering.Profiles.All(p => p.Id != 0))
        {
            cfg.Gathering.Profiles.Insert(0, new GatherProfile { Id = 0, Name = "默认" });
            changed = true;
        }

        foreach (MissionTypeKind kind in Enum.GetValues<MissionTypeKind>())
        {
            if (!cfg.TypePriority.Contains(kind))
            {
                cfg.TypePriority.Add(kind);
                changed = true;
            }
        }

        cfg.TypePriority = cfg.TypePriority.Distinct().ToList();
        foreach (ProvisionalKind kind in Enum.GetValues<ProvisionalKind>())
            if (!cfg.ProvisionalPriority.Contains(kind))
                cfg.ProvisionalPriority.Add(kind);
        cfg.ProvisionalPriority = cfg.ProvisionalPriority.Distinct().ToList();
        for (byte job = CosmicJobs.Carpenter; job <= CosmicJobs.Fisher; job++)
            if (!cfg.JobPriority.Contains(job))
                cfg.JobPriority.Add(job);
        cfg.JobPriority = cfg.JobPriority.Where(CosmicJobs.IsCosmicJob).Distinct().ToList();

        if (cfg.Lottery.StartThreshold is < 1000 or > 10000 || cfg.Lottery.StartThreshold % 1000 != 0)
            cfg.Lottery.StartThreshold = Math.Clamp((cfg.Lottery.StartThreshold + 500) / 1000 * 1000, 1000, 10000);
        if (cfg.Shop.TokenThreshold < 100)
            cfg.Shop.TokenThreshold = 900;
        if (cfg.Shop.BookletThreshold < 60)
            cfg.Shop.BookletThreshold = 60;
        if (cfg.Drone.BoxCap < 0)
            cfg.Drone.BoxCap = 0;
        cfg.Movement.StuckMs = Math.Clamp(cfg.Movement.StuckMs, 500, 3000);
        cfg.Stop.Volume = Math.Clamp(cfg.Stop.Volume, 0f, 1f);
        if (cfg.Shop.GearList.Count(e => e.Continuous) + cfg.Shop.MaterialList.Count(e => e.Continuous) > 1)
        {
            var keep = cfg.Shop.GearList.Concat(cfg.Shop.MaterialList).First(e => e.Continuous);
            foreach (var e in cfg.Shop.GearList.Concat(cfg.Shop.MaterialList))
                e.Continuous = ReferenceEquals(e, keep);
        }

        return changed;
    }

    /// <summary>
    /// Patches the configuration against the built catalog: every mission gets an entry, stale
    /// gather-profile ids fall back to 0, and master/non-master history tiers are corrected.
    /// </summary>
    public static bool PatchForCatalog(CosmicConfiguration cfg, MissionCatalog catalog, Func<ushort, bool> hasBuiltinFishingStrategy)
    {
        var changed = false;
        var profileIds = cfg.Gathering.Profiles.Select(p => p.Id).ToHashSet();
        foreach (var m in catalog.All)
        {
            if (!cfg.Missions.TryGetValue(m.Id, out var s))
            {
                cfg.Missions[m.Id] = s = new MissionSettings();
                if (m.IsMaster)
                    s.Goal = TurnInGoal.MasterGold;
                changed = true;
            }

            if (!profileIds.Contains(s.GatherProfileId))
            {
                s.GatherProfileId = 0;
                changed = true;
            }

            if (m.IsMaster && s.Goal is TurnInGoal.Gold or TurnInGoal.Silver or TurnInGoal.Bronze)
            {
                s.Goal = TurnInGoal.MasterGold;
                changed = true;
            }
            else if (!m.IsMaster && s.Goal >= TurnInGoal.MasterGold)
            {
                s.Goal = TurnInGoal.Gold;
                changed = true;
            }

            foreach (var r in s.Stats.Records)
            {
                if (m.IsMaster && r.Tier == TurnInTier.Bronze)
                {
                    r.Tier = TurnInTier.Master;
                    s.Stats.Bronze = Math.Max(0, s.Stats.Bronze - 1);
                    s.Stats.Master++;
                    changed = true;
                }
                else if (!m.IsMaster && r.Tier == TurnInTier.Master)
                {
                    r.Tier = TurnInTier.Bronze;
                    s.Stats.Master = Math.Max(0, s.Stats.Master - 1);
                    s.Stats.Bronze++;
                    changed = true;
                }
            }

            if (m.HasFisherJob && string.IsNullOrWhiteSpace(s.FishingPresetName) && !s.UseBuiltinFishing && hasBuiltinFishingStrategy(m.Id))
            {
                s.UseBuiltinFishing = true;
                changed = true;
            }
        }

        return changed;
    }
}
