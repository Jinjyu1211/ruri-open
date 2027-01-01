using System.Numerics;
using System.Text;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Game;
using Ruri.Cosmic.Logic;
using Ruri.Cosmic.Runtime;

namespace Ruri.Cosmic.UI;

public sealed partial class CosmicMainWindow
{
    private const string ProfileExportPrefix = "RURICOSMIC-GATHER:";
    private int _selectedProfile;
    private string _profileImport = string.Empty;
    private string _miscSearch = string.Empty;
    private ulong _characterTab;
    private string _newCommand = string.Empty;

    /// <summary>Raised when the owner flips the Live switch (the module persists it).</summary>
    public Action<bool>? LiveToggled { get; set; }

    // ---------------------------------------------------------------- stop conditions

    private void DrawStopPage()
    {
        var s = Cfg.Stop;
        var c = false;
        var stopAfter = Engine.StopAfterCurrent;
        if (ImGui.Checkbox("完成当前任务后停止（不保存）", ref stopAfter))
            Engine.StopAfterCurrent = stopAfter;
        c |= ToggleInt("宇宙信用点达到上限停止", s.Cosmocredits, v => s.Cosmocredits = v, s.CosmocreditCap, v => s.CosmocreditCap = v, 0, 30000);
        if (Cfg.Shop.BuyItems)
            ImGui.TextDisabled("    （已开启购物，此条不生效）");
        c |= ToggleInt("星球信用点达到上限停止", s.PlanetCredits, v => s.PlanetCredits = v, s.PlanetCreditCap, v => s.PlanetCreditCap = v, 0, 10000);
        var on = s.ClassScore;
        if (ImGui.Checkbox("职业宇宙分达到上限停止", ref on))
        {
            s.ClassScore = on;
            if (on)
                Cfg.Shop.BuyItems = false;
            c = true;
        }

        ImGui.SameLine();
        var cap = s.ClassScoreCap;
        ImGui.SetNextItemWidth(120);
        if (ImGui.InputInt("##classcap", ref cap, 10000)) { s.ClassScoreCap = Math.Max(0, cap); c = true; }
        c |= ToggleInt("等级达到停止", s.Level, v => s.Level = v, s.LevelTarget, v => s.LevelTarget = v, 10, 100);
        on = s.ResearchComplete;
        if (ImGui.Checkbox("研究完成停止", ref on)) { s.ResearchComplete = on; c = true; }
        c |= ToggleInt("研究阶段达到停止", s.ResearchStage, v => s.ResearchStage = v, s.ResearchStageTarget, v => s.ResearchStageTarget = v, 1, 20);
        c |= ToggleInt("熟练度达到停止", s.Mastery, v => s.Mastery = v, s.MasteryCap, v => s.MasteryCap = v, 0, 500000);
        on = s.AllStandardGold;
        if (ImGui.Checkbox("所有标准任务金牌后停止", ref on)) { s.AllStandardGold = on; c = true; }
        ImGui.Separator();
        on = s.PlaySound;
        if (ImGui.Checkbox("停止时播放提示音", ref on)) { s.PlaySound = on; c = true; }
        var vol = s.Volume;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderFloat("音量", ref vol, 0, 1)) { s.Volume = vol; c = true; }
        ImGui.SameLine();
        if (ImGui.Button("试听"))
            PlaySound?.Invoke(s.Volume);
        if (c)
            _ctx.Save();
    }

    public Action<float>? PlaySound { get; set; }

    private static bool ToggleInt(string label, bool on, Action<bool> setOn, int value, Action<int> setValue, int min, int max)
    {
        var changed = false;
        if (ImGui.Checkbox(label, ref on))
        {
            setOn(on);
            changed = true;
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderInt($"##{label}", ref value, min, max))
        {
            setValue(value);
            changed = true;
        }

        return changed;
    }

    // ---------------------------------------------------------------- gathering profiles

    private static string SkillName(CosmicGatherSkill s) => s switch
    {
        CosmicGatherSkill.GiftII => "富矿/沃土的馈赠 II",
        CosmicGatherSkill.GiftI => "富矿/沃土的馈赠 I",
        CosmicGatherSkill.Tidings => "纳尔札尔/诺菲卡福音",
        CosmicGatherSkill.YieldII => "莫非王土/天赐收成 II",
        CosmicGatherSkill.YieldI => "莫非王土/天赐收成",
        CosmicGatherSkill.BountifulII => "高产/丰收 II",
        CosmicGatherSkill.WiseToTheWorld => "理智同兴",
        CosmicGatherSkill.AgelessWords => "石工之理/农夫之智",
        CosmicGatherSkill.FieldMasteryIII => "敏锐视野/环境探知 III",
        CosmicGatherSkill.FieldMasteryII => "敏锐视野/环境探知 II",
        CosmicGatherSkill.FieldMasteryI => "敏锐视野/环境探知",
        CosmicGatherSkill.ClearVision => "明晰视野/植被专精",
        _ => s.ToString(),
    };

    private void DrawGatherPage()
    {
        var g = Cfg.Gathering;
        var c = false;
        ImGui.TextColored(CosmicUiContext.Yellow, "捕鱼人 · 钓鱼引擎");
        ImGui.SameLine();
        ImGui.TextDisabled(Engine.Fisher.Status);
        ImGui.BeginDisabled(Engine.IsRunning);
        void ChooseFishing(string label, CosmicFishingEngine mode)
        {
            if (ImGui.RadioButton(label, Cfg.FishingEngine == mode))
            {
                Cfg.FishingEngine = mode;
                _ctx.Save();
            }
        }
        ChooseFishing("优先 MF", CosmicFishingEngine.PreferMissFisher);
        ImGui.SameLine();
        ChooseFishing("仅 MF", CosmicFishingEngine.MissFisherOnly);
        ImGui.SameLine();
        ChooseFishing("Ruri 内置", CosmicFishingEngine.BuiltIn);
        ImGui.EndDisabled();
        ImGui.TextWrapped("优先 MF 时，未加载 MF 才使用内置钓鱼。默认按当前宇宙探索任务启动 MF，可在任务列表的「钓鱼」中指定预设。接取时 MF 同步启动会沿用该会话，首竿前退出时等待可抛竿后原地重试一次。");
        ImGui.Separator();
        var b = g.AutoCordial;
        if (ImGui.Checkbox("自动强心剂", ref b)) { g.AutoCordial = b; c = true; }
        if (g.AutoCordial)
        {
            ImGui.Indent();
            b = g.ReverseCordialPriority;
            if (ImGui.Checkbox("反向优先（轻型 → 普通 → 高级）", ref b)) { g.ReverseCordialPriority = b; c = true; }
            b = g.PreventCordialOvercap;
            if (ImGui.Checkbox("防溢出", ref b)) { g.PreventCordialOvercap = b; c = true; }
            var gp = g.CordialGpThreshold;
            if (ImGui.InputInt("GP 低于等于此值时使用", ref gp)) { g.CordialGpThreshold = Math.Max(0, gp); c = true; }
            var rank = g.CordialMinRank;
            if (ImGui.SliderInt("最低任务等级（0=全部，6=仅EX+）", ref rank, 0, 6)) { g.CordialMinRank = rank; c = true; }
            ImGui.Unindent();
        }

        b = g.UseFood;
        if (ImGui.Checkbox("采集食物", ref b)) { g.UseFood = b; c = true; }
        if (g.UseFood)
        {
            ImGui.SameLine();
            if (DrawConsumableCombo("食物 ID", g.FoodId, hq: false, allowHq: false, CosmicConsumableKind.Food, out var foodId, out _))
            {
                g.FoodId = foodId;
                c = true;
            }

            var rank = g.FoodMinRank;
            if (ImGui.SliderInt("食物最低任务等级", ref rank, 0, 6)) { g.FoodMinRank = rank; c = true; }
        }

        b = g.HumanDelay;
        if (ImGui.Checkbox("采集拟人延迟（500–1000 ms × 2）", ref b)) { g.HumanDelay = b; c = true; }
        ImGui.Separator();

        if (ImGui.Button("新建配置档"))
        {
            var id = g.Profiles.Count == 0 ? 1 : g.Profiles.Max(p => p.Id) + 1;
            g.Profiles.Add(new GatherProfile { Id = id, Name = $"配置 {id}" });
            _selectedProfile = id;
            c = true;
        }

        ImGui.SameLine();
        if (ImGui.Button("导出到剪贴板") && g.Profiles.FirstOrDefault(p => p.Id == _selectedProfile) is { } exp)
            ImGui.SetClipboardText(ProfileExportPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(exp, CosmicConfigStore.JsonOptions))));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200);
        ImGui.InputText("##profimport", ref _profileImport, 65536);
        ImGui.SameLine();
        if (ImGui.Button("导入"))
        {
            try
            {
                var text = _profileImport.Trim();
                if (text.StartsWith(ProfileExportPrefix, StringComparison.Ordinal))
                    text = text[ProfileExportPrefix.Length..];
                var p = JsonSerializer.Deserialize<GatherProfile>(Encoding.UTF8.GetString(Convert.FromBase64String(text)), CosmicConfigStore.JsonOptions)
                    ?? throw new InvalidDataException();
                p.Id = g.Profiles.Max(x => x.Id) + 1;
                g.Profiles.Add(p);
                _profileImport = string.Empty;
                c = true;
            }
            catch
            {
                Engine.Game.PrintError("配置串无效。");
            }
        }

        if (ImGui.BeginChild("##profiles", new Vector2(180, 0), true))
        {
            foreach (var p in g.Profiles)
                if (ImGui.Selectable($"{p.Name}##p{p.Id}", p.Id == _selectedProfile))
                    _selectedProfile = p.Id;
        }

        ImGui.EndChild();
        ImGui.SameLine();
        if (ImGui.BeginChild("##profile", Vector2.Zero, true) && g.Profiles.FirstOrDefault(p => p.Id == _selectedProfile) is { } prof)
            c |= DrawProfileEditor(prof);
        ImGui.EndChild();
        if (c)
            _ctx.Save();
    }

    private static readonly (string Label, MissionTraits Trait)[] ApplyTypes =
    [
        ("限定节点", MissionTraits.LimitedNodes), ("采 X 个", MissionTraits.QuantityScored), ("计时", MissionTraits.TimeScored),
        ("连锁计分", MissionTraits.ChainScored), ("Boon 计分", MissionTraits.BoonScored), ("双职", MissionTraits.DualClass),
        ("扩展研究（任意）", MissionTraits.GreaterReach),
    ];

    private bool DrawProfileEditor(GatherProfile p)
    {
        var c = false;
        var name = p.Name;
        if (p.Id != 0 && ImGui.InputText("名称", ref name, 64)) { p.Name = name; c = true; }
        if (p.Id == 0)
            ImGui.TextDisabled("0 号默认档：启用哪些技能按任务属性自动生成，这里只设各技能的最低 GP / 次数。");
        var gp = p.StartMissionMinGp;
        if (ImGui.InputInt("开任务前等待 GP（-1 不等）", ref gp)) { p.StartMissionMinGp = Math.Max(-1, gp); c = true; }
        if (ImGui.BeginTable("##skills", 4, ImGuiTableFlags.Borders))
        {
            ImGui.TableSetupColumn("技能", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("启用");
            ImGui.TableSetupColumn("最低 GP");
            ImGui.TableSetupColumn("每任务次数（-1 不限）");
            ImGui.TableHeadersRow();
            foreach (var s in Enum.GetValues<CosmicGatherSkill>())
            {
                var cfg = p.Skill(s);
                ImGui.PushID((int)s);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.Text(SkillName(s));
                ImGui.TableNextColumn();
                var en = cfg.Enabled;
                ImGui.BeginDisabled(p.Id == 0);
                if (ImGui.Checkbox("##en", ref en)) { cfg.Enabled = en; c = true; }
                ImGui.EndDisabled();
                ImGui.TableNextColumn();
                var min = cfg.MinGp;
                ImGui.SetNextItemWidth(80);
                if (ImGui.InputInt("##gp", ref min, 0)) { cfg.MinGp = Math.Max(0, min); c = true; }
                ImGui.TableNextColumn();
                var max = cfg.MaxUses;
                ImGui.SetNextItemWidth(80);
                if (ImGui.InputInt("##max", ref max, 0)) { cfg.MaxUses = Math.Max(-1, max); c = true; }
                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        ImGui.Text("批量应用到任务类型：");
        foreach (var (label, trait) in ApplyTypes)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton(label))
            {
                foreach (var m in Engine.Catalog.All.Where(m => m.HasLandGatherJob && (m.Traits & trait) != 0))
                    Cfg.MissionOrDefault(m.Id).GatherProfileId = p.Id;
                c = true;
            }
        }

        if (p.Id != 0 && ImGui.Button("删除此配置档"))
        {
            foreach (var s in Cfg.Missions.Values.Where(s => s.GatherProfileId == p.Id))
                s.GatherProfileId = 0;
            Cfg.Gathering.Profiles.Remove(p);
            _selectedProfile = 0;
            c = true;
        }

        return c;
    }

    // ---------------------------------------------------------------- priority

    private void DrawPriorityPage()
    {
        if (!ImGui.BeginTabBar("##prio"))
            return;
        if (ImGui.BeginTabItem("任务类型顺序"))
        {
            var drone = Cfg.Drone.AutomateCosmodrome;
            ReorderList(Cfg.TypePriority, k => k == MissionTypeKind.DroneSearch && !drone
                ? CosmicEngine.KindName(k) + "（未开启自动化 Cosmodrome，忽略）"
                : CosmicEngine.KindName(k));
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("临时任务子类"))
        {
            ReorderList(Cfg.ProvisionalPriority, k => k switch { ProvisionalKind.Weather => "天气", ProvisionalKind.Timed => "限时", _ => "序列" });
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("职业顺序"))
        {
            var b = Cfg.ProvisionalAllJobs;
            if (ImGui.Checkbox("临时任务允许所有职业", ref b))
            {
                Cfg.ProvisionalAllJobs = b;
                _ctx.Save();
            }

            ReorderList(Cfg.JobPriority, CosmicJobs.Name);
            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

    private void ReorderList<T>(List<T> list, Func<T, string> label)
    {
        for (var i = 0; i < list.Count; i++)
        {
            ImGui.PushID(i);
            ImGui.BeginDisabled(i == 0);
            if (ImGui.ArrowButton("##up", ImGuiDir.Up))
            {
                (list[i - 1], list[i]) = (list[i], list[i - 1]);
                _ctx.Save();
            }

            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.BeginDisabled(i == list.Count - 1);
            if (ImGui.ArrowButton("##down", ImGuiDir.Down))
            {
                (list[i + 1], list[i]) = (list[i], list[i + 1]);
                _ctx.Save();
            }

            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.Text($"{i + 1}. {label(list[i])}");
            ImGui.PopID();
        }
    }

    // ---------------------------------------------------------------- travel

    private void DrawTravelPage()
    {
        var m = Cfg.Movement;
        var g = Cfg.Gathering;
        var c = false;
        void Box(string label, Func<bool> get, Action<bool> set, string? help = null)
        {
            var v = get();
            if (ImGui.Checkbox(label, ref v))
            {
                set(v);
                c = true;
            }

            if (help != null)
                CosmicUiContext.HelpMarker(help);
        }

        ImGui.TextColored(CosmicUiContext.Yellow, "寻路");
        Box("自动冲刺", () => m.AutoSprint, v => m.AutoSprint = v);
        Box("优先最近采集节点", () => g.PreferNearestNode, v => g.PreferNearestNode = v, "总是去最近的可交互节点，而不是按路线顺序。");
        Box("随机化路点", () => m.RandomizeWaypoints, v => m.RandomizeWaypoints = v);
        if (m.RandomizeWaypoints)
        {
            var r = m.WaypointRadius;
            ImGui.SameLine();
            ImGui.SetNextItemWidth(120);
            if (ImGui.SliderFloat("半径", ref r, 0.5f, 1.0f)) { m.WaypointRadius = r; c = true; }
        }

        Box("调试显示站位和寻路目标", () => m.ShowDebugTargets, v => m.ShowDebugTargets = v);
        Box("寻路时绘制方向箭头", () => m.ShowNavigationArrow, v => m.ShowNavigationArrow = v);

        var range = g.SectorRange;
        if (ImGui.SliderInt("采集扇区取点范围（度）", ref range, 0, 360)) { g.SectorRange = range; c = true; }
        Box("禁用节点间寻路（测试）", () => g.DisableNodeTravel, v => g.DisableNodeTravel = v, "任务中不在节点之间寻路，仍会自动用技能、精选。");
        Box("使用回 Hub", () => m.UseHubReturn, v => m.UseHubReturn = v);
        Box("使用星内以太之光", () => m.UseAethernet, v => m.UseAethernet = v);
        Box("寻路时避免星际返回", () => m.AvoidHubReturn, v => m.AvoidHubReturn = v);
        if (m.AvoidHubReturn)
        {
            ImGui.Indent();
            Box("Hub 活动除外", () => m.HubActivityExempt, v => m.HubActivityExempt = v);
            ImGui.Unindent();
        }

        var dist = m.HubReturnDistance;
        if (ImGui.SliderFloat("回 Hub 距离阈值", ref dist, 10, 200)) { m.HubReturnDistance = dist; c = true; }
        Box("禁用前往红警的寻路", () => m.DisableCriticalPathing, v => m.DisableCriticalPathing = v);
        Box("红警进行中不做 Hub 活动", () => Cfg.NoHubDuringRedAlert, v => Cfg.NoHubDuringRedAlert = v);
        Box("传送前随机延迟", () => m.RandomTravelDelay, v => m.RandomTravelDelay = v);

        ImGui.TextColored(CosmicUiContext.Yellow, "卡住检测");
        Box("导航卡住处理", () => m.StuckDetection, v => m.StuckDetection = v);
        if (ImGui.RadioButton("跳跃", m.StuckJump)) { m.StuckJump = true; c = true; }
        ImGui.SameLine();
        if (ImGui.RadioButton("重新寻路", !m.StuckJump)) { m.StuckJump = false; c = true; }
        var ms = m.StuckMs;
        if (ImGui.SliderInt("卡住判定时长（ms）", ref ms, 500, 3000)) { m.StuckMs = ms; c = true; }

        ImGui.TextColored(CosmicUiContext.Yellow, "制作返回点");
        Box("使用个人返回点", () => m.PersonalReturnPoint, v => m.PersonalReturnPoint = v);
        if (m.PersonalReturnPoint)
        {
            var terr = (ushort)Engine.Game.TerritoryId;
            if (MoonRegistry.IsCosmicTerritory(terr) && ImGui.Button("设为当前位置"))
            {
                var p = Engine.Game.Position;
                m.CraftPoints[terr] = new FishingSpotRecord { TerritoryId = terr, X = p.X, Y = p.Y, Z = p.Z };
                c = true;
            }

            foreach (var (t, p) in m.CraftPoints)
                ImGui.Text($"{CosmicUiContext.MoonName(t)}：({p.X:0.0}, {p.Y:0.0}, {p.Z:0.0})");
        }

        ImGui.TextColored(CosmicUiContext.Yellow, "个人钓位");
        Box("显示抛竿射线（绿色 = 前方是水面）", () => m.ShowFishingRays, v => m.ShowFishingRays = v);
        DrawPersonalFishingSpots(ref c);
        if (c)
            _ctx.Save();
    }

    private void DrawPersonalFishingSpots(ref bool changed)
    {
        var terr = (ushort)Engine.Game.TerritoryId;
        var markers = Engine.Catalog.OnTerritory(terr).Where(m => m.HasFisherJob && m.GatherMarkerId != 0)
            .GroupBy(m => m.GatherMarkerId).Select(g => g.First()).ToArray();
        if (markers.Length == 0)
        {
            ImGui.TextDisabled("当前星球没有钓场数据（请在宇宙探索星球上设置）。");
            return;
        }

        foreach (var m in markers)
        {
            ImGui.PushID((int)m.GatherMarkerId);
            if (ImGui.SmallButton("旗"))
                Engine.Game.ShowMissionCircle(m, false);
            ImGui.SameLine();
            ImGui.Text($"钓场 ({m.MarkerX:0}, {m.MarkerZ:0})");
            ImGui.SameLine();
            var existing = FishingSpotStore.Personal(Cfg, m);
            if (ImGui.SmallButton(existing == null ? "新增" : "更新"))
            {
                Cfg.PersonalFishingSpots.RemoveAll(p => p.TerritoryId == terr && p.MarkerId == m.GatherMarkerId);
                var pos = Engine.Game.Position;
                Cfg.PersonalFishingSpots.Add(new FishingSpotRecord { TerritoryId = terr, MarkerId = m.GatherMarkerId, X = pos.X, Y = pos.Y, Z = pos.Z });
                changed = true;
            }

            if (existing != null)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("清除"))
                {
                    Cfg.PersonalFishingSpots.Remove(existing);
                    changed = true;
                }

                ImGui.SameLine();
                ImGui.TextDisabled($"({existing.X:0.0}, {existing.Y:0.0}, {existing.Z:0.0})");
            }

            var learned = Engine.FishingSpots.Get(m.GatherMarkerId)?.Spots.Count ?? 0;
            if (learned > 0)
            {
                ImGui.SameLine();
                ImGui.TextDisabled($"已学到 {learned} 个钓位");
            }

            ImGui.PopID();
        }
    }

    // ---------------------------------------------------------------- character overrides

    private void DrawCharacterPage()
    {
        var cid = Engine.Game.ContentId;
        if (cid != 0)
        {
            if (!Cfg.Characters.TryGetValue(cid, out var me))
            {
                Cfg.Characters[cid] = me = new CharacterOverrides();
                _ctx.Save();
            }

            if (me.Name != Engine.Game.CharacterName && Engine.Game.CharacterName.Length > 0)
            {
                me.Name = Engine.Game.CharacterName;
                _ctx.Save();
            }
        }

        if (!ImGui.BeginTabBar("##chars"))
            return;
        if (ImGui.BeginTabItem("全局"))
        {
            _characterTab = 0;
            DrawCharacterSettings(null);
            ImGui.EndTabItem();
        }

        foreach (var (id, o) in Cfg.Characters.ToArray())
        {
            var open = true;
            if (ImGui.BeginTabItem($"{(o.Name.Length > 0 ? o.Name : id.ToString())}##c{id}", ref open))
            {
                _characterTab = id;
                DrawCharacterSettings(o);
                ImGui.EndTabItem();
            }

            if (!open)
            {
                Cfg.Characters.Remove(id);
                _ctx.Save();
            }
        }

        ImGui.EndTabBar();
    }

    /// <summary>Global (o == null) or per-character settings; a per-character value is used only when its box is ticked.</summary>
    private void DrawCharacterSettings(CharacterOverrides? o)
    {
        var m = Cfg.Maintenance;
        var c = false;

        void Bool(string label, bool global, Action<bool> setGlobal, bool? over, Action<bool?> setOver)
        {
            if (o == null)
            {
                var v = global;
                if (ImGui.Checkbox(label, ref v))
                {
                    setGlobal(v);
                    c = true;
                }

                return;
            }

            var use = over.HasValue;
            if (ImGui.Checkbox($"##o{label}", ref use))
            {
                setOver(use ? global : null);
                c = true;
            }

            CosmicUiContext.Tooltip(use ? "已为此角色覆盖" : "继承全局设置");
            ImGui.SameLine();
            ImGui.BeginDisabled(!use);
            var val = over ?? global;
            if (ImGui.Checkbox(label, ref val))
            {
                setOver(val);
                c = true;
            }

            ImGui.EndDisabled();
        }

        void Int(string label, int global, Action<int> setGlobal, int? over, Action<int?> setOver, int min, int max)
        {
            if (o != null)
            {
                var use = over.HasValue;
                if (ImGui.Checkbox($"##o{label}", ref use))
                {
                    setOver(use ? global : null);
                    c = true;
                }

                ImGui.SameLine();
                ImGui.BeginDisabled(!use);
            }

            var v = o == null ? global : over ?? global;
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderInt(label, ref v, min, max))
            {
                if (o == null) setGlobal(v); else setOver(v);
                c = true;
            }

            if (o != null)
                ImGui.EndDisabled();
        }

        ImGui.TextColored(CosmicUiContext.Yellow, "修理");
        Bool("在 NPC 处修理", m.NpcRepair, v => m.NpcRepair = v, o?.NpcRepair, v => o!.NpcRepair = v);
        Bool("采集职业自修", m.SelfRepairGatherer, v => m.SelfRepairGatherer = v, o?.SelfRepairGatherer, v => o!.SelfRepairGatherer = v);
        Bool("制作职业自修", m.SelfRepairCrafter, v => m.SelfRepairCrafter = v, o?.SelfRepairCrafter, v => o!.SelfRepairCrafter = v);
        Int("修理阈值 %", m.RepairThreshold, v => m.RepairThreshold = v, o?.RepairThreshold, v => o!.RepairThreshold = v, 0, 99);
        Bool("修理兵装库内全部装备", m.RepairAllGear, v => m.RepairAllGear = v, o?.RepairAllGear, v => o!.RepairAllGear = v);
        Bool("暗物质不足时停止", m.StopOnLowDarkMatter, v => m.StopOnLowDarkMatter = v, o?.StopOnLowDarkMatter, v => o!.StopOnLowDarkMatter = v);
        Int("最少 8 级暗物质", m.MinDarkMatter, v => m.MinDarkMatter = v, o?.MinDarkMatter, v => o!.MinDarkMatter = v, 0, 999);
        ImGui.TextDisabled($"当前持有：{Engine.Game.ItemCount(MoonRegistry.DarkMatterItemId)}");
        Bool("采集职业自动精炼", m.AutoExtractMateria, v => m.AutoExtractMateria = v, o?.AutoExtractMateria, v => o!.AutoExtractMateria = v);

        ImGui.TextColored(CosmicUiContext.Yellow, "制作参数（交给 ruri 求解器）");
        if (o != null)
        {
            var use = o.StandardCraft != null;
            if (ImGui.Checkbox("覆盖标准/专家制作设置", ref use))
            {
                o.StandardCraft = use ? Cfg.StandardCraft.Clone() : null;
                o.ExpertCraft = use ? Cfg.ExpertCraft.Clone() : null;
                c = true;
            }
        }

        var std = o == null ? Cfg.StandardCraft : o.StandardCraft;
        var exp = o == null ? Cfg.ExpertCraft : o.ExpertCraft;
        if (std != null && exp != null && ImGui.BeginTable("##craftprof", 2, ImGuiTableFlags.Borders))
        {
            ImGui.TableSetupColumn("标准配方");
            ImGui.TableSetupColumn("专家配方");
            ImGui.TableHeadersRow();
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.PushID("std");
            c |= DrawCraftProfile(std);
            ImGui.PopID();
            ImGui.TableNextColumn();
            ImGui.PushID("exp");
            c |= DrawCraftProfile(exp);
            ImGui.PopID();
            ImGui.EndTable();
        }

        ImGui.TextColored(CosmicUiContext.Yellow, "坐骑");
        var mount = o?.MountId ?? Cfg.Movement.MountId;
        if (DrawMountPicker(mount) is { } picked)
        {
            if (o == null) Cfg.Movement.MountId = picked; else o.MountId = picked == 0 ? null : picked;
            c = true;
        }

        if (o == null)
        {
            var mv = Cfg.Movement;
            var b = mv.MountOutsideMission;
            if (ImGui.Checkbox("任务外骑乘", ref b)) { mv.MountOutsideMission = b; c = true; }
            ImGui.SameLine();
            b = mv.MountInMission;
            if (ImGui.Checkbox("任务中骑乘", ref b)) { mv.MountInMission = b; c = true; }
            var f = mv.MountDistance;
            if (ImGui.SliderFloat("上坐骑最小距离", ref f, 0, 100)) { mv.MountDistance = f; c = true; }
            f = mv.DismountDistance;
            if (ImGui.SliderFloat("下坐骑距离", ref f, 0, 50)) { mv.DismountDistance = f; c = true; }
        }

        ImGui.TextColored(CosmicUiContext.Yellow, "职业切换");
        Bool("交付研究时切换战斗职业", Cfg.SwitchJobForResearch, v => Cfg.SwitchJobForResearch = v, o?.SwitchJobForResearch, v => o!.SwitchJobForResearch = v);
        var combat = o?.ResearchCombatJob ?? Cfg.ResearchCombatJob;
        ImGui.SetNextItemWidth(160);
        if (ImGui.BeginCombo("战斗职业", combat == 0 ? "无" : $"#{combat}"))
        {
            if (ImGui.Selectable("无", combat == 0))
            {
                if (o == null) Cfg.ResearchCombatJob = 0; else o.ResearchCombatJob = null;
                c = true;
            }

            foreach (var j in MoonRegistry.CombatJobs)
            {
                var row = _ctx.Data.GetExcelSheet<Lumina.Excel.Sheets.ClassJob>().GetRowOrDefault(j);
                if (ImGui.Selectable(row?.Name.ExtractText() ?? $"#{j}", combat == j))
                {
                    if (o == null) Cfg.ResearchCombatJob = j; else o.ResearchCombatJob = j;
                    c = true;
                }
            }

            ImGui.EndCombo();
        }

        Bool("交付后用 Stylist 重新装备工具", Cfg.StylistAfterResearch, v => Cfg.StylistAfterResearch = v, o?.StylistAfterResearch, v => o!.StylistAfterResearch = v);
        if (c)
            _ctx.Save();
    }

    private string _mountSearch = string.Empty;
    private int _mountPage;
    private List<(uint Id, string Name, uint Icon)>? _mounts;

    /// <summary>Searchable, paged list of unlocked mounts (first entry = mount roulette). Returns the new pick.</summary>
    private uint? DrawMountPicker(uint current)
    {
        _mounts ??= _ctx.Data.GetExcelSheet<Lumina.Excel.Sheets.Mount>()
            .Where(m => m.RowId != 0 && !m.Singular.IsEmpty && m.Icon != 0)
            .Select(m => (m.RowId, m.Singular.ExtractText(), (uint)m.Icon))
            .OrderBy(m => m.Item1)
            .ToList();
        var name = current == 0 ? "随机坐骑" : _mounts.FirstOrDefault(m => m.Id == current).Name ?? $"#{current}";
        uint? result = null;
        ImGui.SetNextItemWidth(220);
        if (!ImGui.BeginCombo("坐骑", name))
            return null;
        ImGui.InputTextWithHint("##mountsearch", "搜索坐骑…", ref _mountSearch, 64);
        if (ImGui.Selectable("随机坐骑", current == 0))
            result = 0;
        const int pageSize = 40;
        var list = _mounts.Where(m => CosmicUiContext.MountUnlocked(m.Id)
            && (_mountSearch.Length == 0 || m.Name.Contains(_mountSearch, StringComparison.OrdinalIgnoreCase))).ToList();
        var pages = Math.Max(1, (list.Count + pageSize - 1) / pageSize);
        _mountPage = Math.Clamp(_mountPage, 0, pages - 1);
        foreach (var m in list.Skip(_mountPage * pageSize).Take(pageSize))
        {
            _ctx.Icon(m.Icon, ImGui.GetTextLineHeight());
            ImGui.SameLine();
            if (ImGui.Selectable($"{m.Name}##m{m.Id}", m.Id == current))
                result = m.Id;
        }

        if (pages > 1)
        {
            if (ImGui.SmallButton("上一页") && _mountPage > 0)
                _mountPage--;
            ImGui.SameLine();
            ImGui.Text($"{_mountPage + 1}/{pages}");
            ImGui.SameLine();
            if (ImGui.SmallButton("下一页") && _mountPage < pages - 1)
                _mountPage++;
        }

        ImGui.EndCombo();
        return result;
    }

    // ---------------------------------------------------------------- misc (searchable)

    private sealed record MiscEntry(string Category, string Label, string Keywords, Func<bool> Draw);

    private IEnumerable<MiscEntry> MiscEntries()
    {
        var o = Cfg.Overlay;
        var s = Cfg.Safety;
        bool Box(string label, Func<bool> get, Action<bool> set)
        {
            var v = get();
            if (!ImGui.Checkbox(label, ref v))
                return false;
            set(v);
            return true;
        }

        yield return new("安全", "开启 Live（游戏内自动操作）", "live 实测 开启 安全", () =>
        {
            var live = Engine.LiveEnabled;
            if (ImGui.Checkbox("开启 Live（游戏内自动操作）", ref live))
            {
                Engine.LiveEnabled = live;
                LiveToggled?.Invoke(live);
            }

            CosmicUiContext.HelpMarker("宇宙探索的游戏 ID、偏移和窗口布局尚未全部在国服实测。关闭时插件只读状态、不发送任何操作。");
            return false;
        });
        yield return new("安全", "接任务菜单前延迟", "延迟 接任务", () =>
        {
            var c = Box("接任务菜单前延迟", () => s.AcceptDelay, v => s.AcceptDelay = v);
            ImGui.SameLine();
            var ms = s.AcceptDelayMs;
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderInt("##acceptms", ref ms, 0, 1000)) { s.AcceptDelayMs = ms; c = true; }
            return c;
        });
        yield return new("安全", "制作前延迟", "延迟 制作", () =>
        {
            var c = Box("制作前延迟", () => s.CraftDelay, v => s.CraftDelay = v);
            ImGui.SameLine();
            var ms = s.CraftDelayMs;
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderInt("##craftms", ref ms, 500, 5000)) { s.CraftDelayMs = ms; c = true; }
            return c;
        });
        yield return new("安全", "研究交付后延迟", "延迟 研究", () =>
        {
            var ms = s.ResearchTurnInDelayMs;
            if (!ImGui.SliderInt("研究交付后延迟（ms）", ref ms, 0, 5000))
                return false;
            s.ResearchTurnInDelayMs = ms;
            return true;
        });
        yield return new("安全", "采集拟人延迟", "延迟 采集", () => Box("采集拟人延迟", () => Cfg.Gathering.HumanDelay, v => Cfg.Gathering.HumanDelay = v));
        yield return new("安全", "自动关闭奖励弹窗", "奖励 关闭", () => Box("自动关闭奖励弹窗", () => s.AutoCloseReward, v => s.AutoCloseReward = v));
        yield return new("覆盖层", "自动打开覆盖层", "覆盖层 自动", () =>
        {
            var c = Box("进入宇宙区域自动打开覆盖层", () => o.AutoOpen, v => o.AutoOpen = v);
            ImGui.SameLine();
            if (ImGui.Button("打开覆盖层"))
                _ctx.OpenOverlay?.Invoke();
            return c;
        });
        yield return new("覆盖层", "首按钮用齿轮图标", "齿轮", () => Box("首按钮用齿轮图标", () => o.GearIcon, v => o.GearIcon = v));
        yield return new("覆盖层", "显示经验条", "经验", () => Box("覆盖层显示经验条", () => o.ShowXp, v => o.ShowXp = v) | Box("仅在未满时显示", () => o.HideXpWhenFull, v => o.HideXpWhenFull = v));
        yield return new("覆盖层", "显示积分", "积分 熟练度", () =>
            Box("显示当前职业积分", () => o.ShowClassScore, v => o.ShowClassScore = v)
            | Box("显示总积分", () => o.ShowTotalScore, v => o.ShowTotalScore = v)
            | Box("显示熟练度", () => o.ShowMastery, v => o.ShowMastery = v));
        yield return new("覆盖层", "自动调整尺寸", "尺寸", () => Box("自动调整覆盖层尺寸", () => o.AutoSize, v => o.AutoSize = v));
        yield return new("覆盖层", "高亮 EX+ 代币天气", "天气 代币", () =>
            Box("高亮 EX+ 代币天气", () => o.HighlightTokenWeather, v => o.HighlightTokenWeather = v)
            | Box("天气悬停显示已启用任务", () => o.WeatherHoverEnabledMissions, v => o.WeatherHoverEnabledMissions = v));
        yield return new("覆盖层", "按职业过滤", "职业 过滤", () => Box("仅按当前职业过滤", () => o.OnlyCurrentJob, v => o.OnlyCurrentJob = v));
        yield return new("自动使用", "自动移除贡献之星状态", "恒星 光效 4409", () => Box("自动移除贡献之星状态", () => Cfg.RemoveStellarBuff, v => Cfg.RemoveStellarBuff = v));
        yield return new("自动使用", "进入宇宙探索区域自动开始", "自动 开始", () => Box("进入宇宙探索区域自动开始", () => Cfg.AutoStartOnEnter, v => Cfg.AutoStartOnEnter = v));
        yield return new("任务后设置", "金牌后取消启用", "金牌", () =>
            Box("金牌后取消启用", () => Cfg.DisableAfterGold, v => Cfg.DisableAfterGold = v)
            | Box("保留 A 级及以下", () => Cfg.KeepRankAAndBelow, v => Cfg.KeepRankAAndBelow = v));
        yield return new("任务后设置", "调试：只接任务", "调试 手动", () => Box("调试：只接任务（接取后进入手动模式）", () => Cfg.AcceptOnly, v => Cfg.AcceptOnly = v));
        yield return new("记录", "平均用时保留条数", "统计 记录", () =>
        {
            var n = Cfg.HistoryLimit;
            if (!ImGui.InputInt("平均用时保留条数（≤0 全部）", ref n))
                return false;
            Cfg.HistoryLimit = n;
            return true;
        });
        yield return new("记录", "隐藏不支持的任务", "不支持", () => Box("任务表隐藏不支持的任务", () => Cfg.Ui.HideUnsupported, v => Cfg.Ui.HideUnsupported = v));
        yield return new("任务后命令", "任务后命令", "命令 stylist", DrawPostCommands);
        yield return new("通知", "停止时通知", "通知 toast 任务栏", () =>
        {
            var c = Box("置前游戏窗口", () => Cfg.NotifyFocusWindow, v => Cfg.NotifyFocusWindow = v)
                    | Box("停止时发送 Toast", () => Cfg.NotifyToast, v => Cfg.NotifyToast = v)
                    | Box("闪烁任务栏图标", () => Cfg.NotifyFlashTaskbar, v => Cfg.NotifyFlashTaskbar = v);
            if (!(NotificationMasterProbe?.Invoke() ?? false))
                ImGui.TextColored(CosmicUiContext.Yellow, "未安装 NotificationMaster，以上三项不生效。");
            return c;
        });
    }

    public Func<bool>? NotificationMasterProbe { get; set; }

    private sealed record MiscItem(MiscEntry Entry, string Search);

    private List<MiscItem>? _miscItems;
    private (CosmicConfiguration? Cfg, object? Overlay, object? Safety) _miscItemsKey;
    private List<IGrouping<string, MiscEntry>>? _miscGroups;
    private string? _miscGroupsQuery;

    /// <summary>Misc entries are built once per config instance (their closures capture Overlay/Safety); filtering is cached per query.</summary>
    private List<IGrouping<string, MiscEntry>> MiscGroups(string q)
    {
        if (_miscItems == null || !ReferenceEquals(_miscItemsKey.Cfg, Cfg) || !ReferenceEquals(_miscItemsKey.Overlay, Cfg.Overlay)
            || !ReferenceEquals(_miscItemsKey.Safety, Cfg.Safety))
        {
            _miscItems = MiscEntries().Select(e => new MiscItem(e, (e.Label + e.Category + e.Keywords).ToLowerInvariant())).ToList();
            _miscItemsKey = (Cfg, Cfg.Overlay, Cfg.Safety);
            _miscGroups = null;
        }

        if (_miscGroups == null || _miscGroupsQuery != q)
        {
            _miscGroups = _miscItems.Where(i => q.Length == 0 || i.Search.Contains(q)).Select(i => i.Entry).GroupBy(e => e.Category).ToList();
            _miscGroupsQuery = q;
        }

        return _miscGroups;
    }

    private bool DrawPostCommands()
    {
        var c = false;
        ImGui.TextDisabled("每次交付/放弃后按顺序执行的聊天命令。");
        ImGui.SetNextItemWidth(240);
        ImGui.InputText("##newcmd", ref _newCommand, 256);
        ImGui.SameLine();
        if (ImGui.Button("添加命令") && _newCommand.StartsWith('/'))
        {
            Cfg.PostCommands.Add(new PostCommand { Command = _newCommand.Trim() });
            _newCommand = string.Empty;
            c = true;
        }

        for (var i = 0; i < Cfg.PostCommands.Count; i++)
        {
            var pc = Cfg.PostCommands[i];
            ImGui.PushID(i);
            var cmd = pc.Command;
            ImGui.SetNextItemWidth(240);
            if (ImGui.InputText("##cmd", ref cmd, 256)) { pc.Command = cmd; c = true; }
            ImGui.SameLine();
            var d = pc.DelayMs;
            ImGui.SetNextItemWidth(100);
            if (ImGui.InputInt("延迟 ms", ref d, 0)) { pc.DelayMs = Math.Max(0, d); c = true; }
            ImGui.SameLine();
            if (ImGui.SmallButton("删除"))
            {
                Cfg.PostCommands.RemoveAt(i);
                c = true;
                ImGui.PopID();
                break;
            }

            ImGui.PopID();
        }

        return c;
    }

    private void DrawMiscPage()
    {
        ImGui.SetNextItemWidth(-60);
        ImGui.InputTextWithHint("##miscsearch", "搜索设置…", ref _miscSearch, 64);
        ImGui.SameLine();
        if (ImGui.Button("清除"))
            _miscSearch = string.Empty;
        var q = _miscSearch.Trim().ToLowerInvariant();
        var groups = MiscGroups(q);
        if (groups.Count == 0)
        {
            ImGui.TextDisabled("无匹配设置。");
            return;
        }

        var changed = false;
        foreach (var group in groups)
        {
            if (!ImGui.CollapsingHeader(group.Key, ImGuiTreeNodeFlags.DefaultOpen))
                continue;
            foreach (var e in group)
            {
                ImGui.PushID(e.Label);
                changed |= e.Draw();
                ImGui.PopID();
            }
        }

        if (changed)
            _ctx.Save();
    }

    // ---------------------------------------------------------------- help

    public Func<IReadOnlyList<(string Name, string Purpose, bool Required, bool Installed, string? Status)>>? DependencyProbe { get; set; }

    private void DrawDependencies()
    {
        var deps = DependencyProbe?.Invoke() ?? [];
        if (!ImGui.BeginTable("##deps", 3, ImGuiTableFlags.Borders))
            return;
        ImGui.TableSetupColumn("插件");
        ImGui.TableSetupColumn("用途", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("状态");
        ImGui.TableHeadersRow();
        foreach (var (name, purpose, required, installed, status) in deps)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Text(name);
            ImGui.TableNextColumn();
            ImGui.TextWrapped(purpose + (required ? "（必需）" : "（可选）"));
            ImGui.TableNextColumn();
            ImGui.TextColored(installed ? CosmicUiContext.Green : required ? CosmicUiContext.Red : CosmicUiContext.Grey, status ?? (installed ? "已加载" : "未安装"));
        }

        ImGui.EndTable();
    }

    private string _logSearch = string.Empty;
    private CosmicLogEntry[] _logEntries = [];
    private int _logEntriesVersion = -1;
    private string? _logEntriesSearch;

    /// <summary>Filtered log entries, rebuilt only when the log or the search text changes.</summary>
    private CosmicLogEntry[] LogEntries()
    {
        var version = _ctx.Log.Version;
        if (version == _logEntriesVersion && _logEntriesSearch == _logSearch)
            return _logEntries;
        _logEntries = _ctx.Log.Snapshot().Where(e => _logSearch.Length == 0 || e.Message.Contains(_logSearch, StringComparison.OrdinalIgnoreCase)).ToArray();
        _logEntriesVersion = version;
        _logEntriesSearch = _logSearch;
        return _logEntries;
    }

    private void DrawLogs()
    {
        if (!ImGui.BeginTabBar("##logtabs2"))
            return;
        if (ImGui.BeginTabItem("主日志"))
        {
            ImGui.SetNextItemWidth(220);
            ImGui.InputTextWithHint("##logsearch", "搜索…", ref _logSearch, 64);
            ImGui.SameLine();
            var entries = LogEntries();
            if (ImGui.Button("复制"))
                ImGui.SetClipboardText(string.Join("\n", entries.Select(e => $"{e.At:HH:mm:ss} [{e.Level}] x{e.Count} {e.Message}")));
            ImGui.SameLine();
            if (ImGui.Button("清空"))
                _ctx.Log.Clear();
            if (ImGui.BeginTable("##loglines", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg))
            {
                ImGui.TableSetupScrollFreeze(0, 1);
                ImGui.TableSetupColumn("时间");
                ImGui.TableSetupColumn("次数");
                ImGui.TableSetupColumn("级别");
                ImGui.TableSetupColumn("消息", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableHeadersRow();
                for (var i = entries.Length - 1; i >= 0; i--)
                {
                    var e = entries[i];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.Text(e.At.ToString("HH:mm:ss"));
                    ImGui.TableNextColumn();
                    ImGui.Text(e.Count.ToString());
                    ImGui.TableNextColumn();
                    ImGui.Text(e.Level);
                    ImGui.TableNextColumn();
                    ImGui.TextWrapped(e.Message);
                }

                ImGui.EndTable();
            }

            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("寻路日志"))
        {
            var nav = Engine.NavigationLog.ToArray();
            if (ImGui.Button("复制##nav"))
                ImGui.SetClipboardText(string.Join("\n", nav.Select(n => $"{n.At:HH:mm:ss} {n.From} -> {n.To} {n.Distance:0.0}")));
            if (ImGui.BeginTable("##navlog", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.ScrollY))
            {
                ImGui.TableSetupColumn("时间");
                ImGui.TableSetupColumn("起点");
                ImGui.TableSetupColumn("终点");
                ImGui.TableSetupColumn("距离");
                ImGui.TableHeadersRow();
                foreach (var n in nav.Reverse())
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.Text(n.At.ToLocalTime().ToString("HH:mm:ss"));
                    ImGui.TableNextColumn();
                    ImGui.Text($"{n.From.X:0},{n.From.Y:0},{n.From.Z:0}");
                    ImGui.TableNextColumn();
                    ImGui.Text($"{n.To.X:0},{n.To.Y:0},{n.To.Z:0}");
                    ImGui.TableNextColumn();
                    ImGui.Text($"{n.Distance:0.0}");
                }

                ImGui.EndTable();
            }

            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }
}
