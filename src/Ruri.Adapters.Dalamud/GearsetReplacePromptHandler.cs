using System;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Automation;

namespace Ruri.Adapters.Dalamud;

/// <summary>Answers 替换 on the gear set replacement prompt after ruri's own gear set changes.</summary>
public sealed class GearsetReplacePromptHandler : IDisposable
{
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;
    private long _nextClick;

    public GearsetReplacePromptHandler(IFramework framework, IGameGui gameGui, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _framework.Update += OnUpdate;
    }

    public void Dispose() => _framework.Update -= OnUpdate;

    private unsafe void OnUpdate(IFramework framework)
    {
        if (!GearsetReplacePrompt.IsArmed || Environment.TickCount64 < _nextClick)
            return;
        var addon = _gameGui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
        if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady || addon->PromptText == null)
            return;
        var text = addon->PromptText->NodeText.ToString();
        if (!GearsetReplacePrompt.Matches(text))
            return;
        _nextClick = Environment.TickCount64 + 1000;
        var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        addon->AtkUnitBase.FireCallback(1, &value, true);
        _log.Information("[Gearset] 套装里的装备不在了，已确认用同职业的装备替换。");
    }
}
