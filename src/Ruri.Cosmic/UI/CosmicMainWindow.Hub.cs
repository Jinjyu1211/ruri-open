using System.Numerics;
using Dalamud.Bindings.ImGui;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.UI;

public sealed partial class CosmicMainWindow
{
    private string _shopSearch = string.Empty;

    private void DrawShopPage()
    {
        var s = Cfg.Shop;
        var changed = false;
        var b = s.BuyItems;
        if (ImGui.Checkbox("购买物品", ref b))
        {
            s.BuyItems = b;
            if (b)
                Cfg.Stop.Cosmocredits = false;
            changed = true;
        }

        CosmicUiContext.HelpMarker("保有量：始终补足到这个数量。\n购买数量：一次性买 N 个，到货后才扣减。\n持续购买：前两项满足后只要钱够就一直买（全局只能勾一个）。\n两张清单都按 购买数量 → 保有量 → 持续购买 的顺序处理。\n开启后会关闭“宇宙信用点达到上限停止”。");
        var threshold = s.BuyThreshold;
        if (ImGui.SliderInt("达到多少信用点去购物", ref threshold, 0, 30000))
        {
            s.BuyThreshold = threshold;
            s.Reserve = Math.Min(s.Reserve, threshold);
            changed = true;
        }

        var reserve = s.Reserve;
        if (ImGui.SliderInt("保留信用点", ref reserve, 0, Math.Max(0, s.BuyThreshold)))
        {
            s.Reserve = reserve;
            changed = true;
        }

        var balance = Engine.Game.ItemCount(MoonRegistry.CosmocreditItemId);
        var canBuy = ShopPlanner.HasWork(s.GearList, ShopCatalog.Price, Engine.Game.ItemCount, balance, s.Reserve)
            || ShopPlanner.HasWork(s.MaterialList, ShopCatalog.Price, Engine.Game.ItemCount, balance, s.Reserve);
        ImGui.TextColored(canBuy ? CosmicUiContext.Green : CosmicUiContext.Grey, canBuy ? "当前有可买的物品。" : "当前没有可买的物品。");

        if (ImGui.Button("添加材料类"))
            ImGui.OpenPopup("##addmat");
        ImGui.SameLine();
        if (ImGui.Button("添加装备类"))
            ImGui.OpenPopup("##addgear");
        ImGui.SameLine();
        if (ImGui.Button("清空购物清单"))
        {
            s.GearList.Clear();
            s.MaterialList.Clear();
            changed = true;
        }

        changed |= AddItemPopup("##addmat", ShopCatalog.Material, s.MaterialList);
        changed |= AddItemPopup("##addgear", ShopCatalog.Gear, s.GearList);

        ImGui.TextColored(CosmicUiContext.Yellow, "装备 / 家具 / 坐骑类");
        changed |= ShopTable("##geartable", s.GearList);
        ImGui.TextColored(CosmicUiContext.Yellow, "材料 / 染剂 / 道具类");
        changed |= ShopTable("##mattable", s.MaterialList);
        if (changed)
            _ctx.Save();
    }

    private bool AddItemPopup(string id, IReadOnlyList<ShopItem> catalog, List<ShopEntry> list)
    {
        if (!ImGui.BeginPopup(id))
            return false;
        var changed = false;
        ImGui.InputText("搜索", ref _shopSearch, 64);
        if (ImGui.BeginChild("##items", new Vector2(360, 300)))
        {
            foreach (var item in catalog)
            {
                var name = _ctx.ItemName(item.ItemId);
                if (_shopSearch.Length > 0 && !name.Contains(_shopSearch, StringComparison.OrdinalIgnoreCase))
                    continue;
                _ctx.Icon(_ctx.ItemIcon(item.ItemId), ImGui.GetTextLineHeight());
                ImGui.SameLine();
                if (ImGui.Selectable($"{name}  ({item.Price})##{item.ItemId}") && list.All(e => e.ItemId != item.ItemId))
                {
                    list.Add(new ShopEntry { ItemId = item.ItemId });
                    changed = true;
                }
            }
        }

        ImGui.EndChild();
        ImGui.EndPopup();
        return changed;
    }

    private bool ShopTable(string id, List<ShopEntry> list)
    {
        if (list.Count == 0)
        {
            ImGui.TextDisabled("（空）");
            return false;
        }

        var changed = false;
        if (!ImGui.BeginTable(id, 8, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollX))
            return false;
        ImGui.TableSetupColumn("顺序", ImGuiTableColumnFlags.WidthFixed, 50);
        ImGui.TableSetupColumn("名称", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("持有");
        ImGui.TableSetupColumn("单价");
        ImGui.TableSetupColumn("保有量");
        ImGui.TableSetupColumn("购买数量");
        ImGui.TableSetupColumn("持续");
        ImGui.TableSetupColumn("删除");
        ImGui.TableHeadersRow();
        int? up = null, remove = null;
        for (var i = 0; i < list.Count; i++)
        {
            var e = list[i];
            ImGui.PushID((int)e.ItemId);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (i > 0 && ImGui.SmallButton("↑"))
                up = i;
            ImGui.TableNextColumn();
            _ctx.Icon(_ctx.ItemIcon(e.ItemId), ImGui.GetTextLineHeight());
            ImGui.SameLine();
            ImGui.Text(_ctx.ItemName(e.ItemId));
            ImGui.TableNextColumn();
            ImGui.Text(Engine.Game.ItemCount(e.ItemId).ToString());
            ImGui.TableNextColumn();
            ImGui.Text(ShopCatalog.Price(e.ItemId).ToString());
            ImGui.TableNextColumn();
            var keep = e.KeepStock;
            ImGui.SetNextItemWidth(80);
            if (ImGui.InputInt("##keep", ref keep, 0))
            {
                e.KeepStock = Math.Max(0, keep);
                changed = true;
            }

            ImGui.TableNextColumn();
            var buy = e.BuyCount;
            ImGui.SetNextItemWidth(80);
            if (ImGui.InputInt("##buy", ref buy, 0))
            {
                e.BuyCount = Math.Max(0, buy);
                changed = true;
            }

            ImGui.TableNextColumn();
            var cont = e.Continuous;
            if (ImGui.Checkbox("##cont", ref cont))
            {
                ShopPlanner.SetContinuous(Cfg.Shop, e, cont);
                changed = true;
            }

            ImGui.TableNextColumn();
            if (ImGui.SmallButton("删除"))
                remove = i;
            ImGui.PopID();
        }

        ImGui.EndTable();
        if (up is { } u)
        {
            (list[u - 1], list[u]) = (list[u], list[u - 1]);
            changed = true;
        }

        if (remove is { } r)
        {
            list.RemoveAt(r);
            changed = true;
        }

        return changed;
    }

    private void DrawTokensPage()
    {
        var s = Cfg.Shop;
        var changed = false;
        var b = s.TokenToBooklet;
        if (ImGui.Checkbox("代币换证书", ref b)) { s.TokenToBooklet = b; changed = true; }
        ImGui.SameLine();
        var t = s.TokenThreshold;
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("代币阈值（>99）", ref t, 0) && t > 99) { s.TokenThreshold = t; changed = true; }
        b = s.BookletToMount;
        if (ImGui.Checkbox("证书换坐骑", ref b)) { s.BookletToMount = b; changed = true; }
        ImGui.SameLine();
        t = s.BookletThreshold;
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("证书阈值（>59）", ref t, 0) && t > 59) { s.BookletThreshold = t; changed = true; }
        ImGui.TextDisabled("已持有坐骑兑换物时不再兑换。");

        if (ImGui.BeginTable("##tokens", 5, ImGuiTableFlags.Borders))
        {
            ImGui.TableSetupColumn("星球");
            ImGui.TableSetupColumn("代币");
            ImGui.TableSetupColumn("证书");
            ImGui.TableSetupColumn("坐骑物品");
            ImGui.TableSetupColumn("说明");
            ImGui.TableHeadersRow();
            foreach (var moon in MoonRegistry.All.Where(m => m.TokenItemId != 0))
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.Text(moon.ChineseName);
                ImGui.TableNextColumn();
                ImGui.Text(Engine.Game.ItemCount(moon.TokenItemId).ToString());
                CosmicUiContext.Tooltip($"{moon.TokenItemId} {_ctx.ItemName(moon.TokenItemId)}");
                ImGui.TableNextColumn();
                ImGui.Text(Engine.Game.ItemCount(moon.BookletItemId).ToString());
                CosmicUiContext.Tooltip(_ctx.ItemName(moon.BookletItemId));
                ImGui.TableNextColumn();
                ImGui.Text(Engine.Game.ItemCount(moon.MountItemId).ToString());
                CosmicUiContext.Tooltip(_ctx.ItemName(moon.MountItemId));
                ImGui.TableNextColumn();
                ImGui.TextDisabled(_ctx.ItemName(moon.MountItemId));
            }

            ImGui.EndTable();
        }

        if (changed)
            _ctx.Save();
    }

    private void DrawLotteryPage()
    {
        var l = Cfg.Lottery;
        var changed = false;
        var b = l.AutoLottery;
        if (ImGui.Checkbox("自动抽奖", ref b)) { l.AutoLottery = b; changed = true; }
        CosmicUiContext.HelpMarker("自己打开转盘窗口时自动接管：按权重挑选转盘并连续抽到余额不足。");
        var reserve = l.ReserveCredits;
        if (ImGui.SliderInt("保留最少星球信用点", ref reserve, 0, 10000)) { l.ReserveCredits = reserve; changed = true; }
        b = l.BetweenRuns;
        if (ImGui.Checkbox("两次任务之间抽奖", ref b)) { l.BetweenRuns = b; changed = true; }
        var thr = l.StartThreshold / 1000;
        if (ImGui.SliderInt("开始抽奖阈值（×1000）", ref thr, 1, 10)) { l.StartThreshold = thr * 1000; changed = true; }
        b = l.PreferSmallWheel;
        if (ImGui.Checkbox("偏好小转盘", ref b)) { l.PreferSmallWheel = b; changed = true; }
        if (MoonRegistry.ByTerritory(Engine.Game.TerritoryId) is { } moon)
            ImGui.Text($"当前：{moon.ChineseName}（{moon.TerritoryId}），星球信用点 {Engine.Game.ItemCount(moon.PlanetCreditItemId)}");
        if (ImGui.Button("重置权重"))
        {
            l.Weights.Clear();
            changed = true;
        }

        if (ImGui.BeginTabBar("##lotterytabs"))
        {
            foreach (var (category, items) in ShopCatalog.LotteryPrizes)
            {
                if (!ImGui.BeginTabItem($"{category} ({items.Length})"))
                    continue;
                if (ImGui.BeginTable("##weights", 3, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg))
                {
                    ImGui.TableSetupColumn("图标", ImGuiTableColumnFlags.WidthFixed, 40);
                    ImGui.TableSetupColumn("名称", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn("权重", ImGuiTableColumnFlags.WidthFixed, 120);
                    ImGui.TableHeadersRow();
                    foreach (var item in items)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        if (_ctx.Icon(_ctx.ItemIcon(item), ImGui.GetTextLineHeight() * 1.3f))
                        {
                            ImGui.BeginTooltip();
                            _ctx.Icon(_ctx.ItemIcon(item), 50);
                            ImGui.EndTooltip();
                        }

                        ImGui.TableNextColumn();
                        ImGui.Text(_ctx.ItemName(item));
                        ImGui.TableNextColumn();
                        var w = l.Weights.GetValueOrDefault(item);
                        ImGui.SetNextItemWidth(-1);
                        if (ImGui.InputInt($"##w{item}", ref w, 1))
                        {
                            l.Weights[item] = Math.Max(0, w);
                            changed = true;
                        }
                    }

                    ImGui.EndTable();
                }

                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        if (changed)
            _ctx.Save();
    }

    private void DrawDronePage()
    {
        var d = Cfg.Drone;
        var changed = false;
        if (ImGui.Button("运行无人机搜索"))
            Engine.Start(droneSearchOnly: true);
        ImGui.SameLine();
        if (ImGui.Button("停止"))
            Engine.Stop("手动停止。");
        var b = d.AutoBuyBoxes;
        if (ImGui.Checkbox("自动买能源包", ref b)) { d.AutoBuyBoxes = b; changed = true; }
        var thr = d.BuyThreshold;
        if (ImGui.SliderInt("达到多少晶片时购买", ref thr, 200, 5000))
        {
            d.BuyThreshold = (int)Math.Round(thr / 200.0) * 200;
            changed = true;
        }

        var cap = d.BoxCap;
        if (ImGui.InputInt("能源包持有上限（0 = 不限）", ref cap))
        {
            d.BoxCap = Math.Max(0, cap);
            changed = true;
        }

        b = d.AutomateCosmodrome;
        if (ImGui.Checkbox("自动化 Cosmodrome（任务间搜索无人机）", ref b)) { d.AutomateCosmodrome = b; changed = true; }
        ImGui.TextColored(CosmicUiContext.Yellow, "开发中功能，请勿长时间无人值守。");
        if (changed)
            _ctx.Save();
    }
}
