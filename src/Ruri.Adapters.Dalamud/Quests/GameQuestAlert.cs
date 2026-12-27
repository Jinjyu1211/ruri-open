using System;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>Shows what the player has to do in the game itself: a toast, and a line in the chat log only the player sees.</summary>
public sealed class GameQuestAlert
{
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly Services? _services;

    public GameQuestAlert(IDalamudPluginInterface pluginInterface, IFramework framework, IPluginLog log)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _services = pluginInterface.Create<Services>();
    }

    /// <summary>From any thread.</summary>
    public void Show(string text)
    {
        if (_services is not { } services)
        {
            _log.Warning($"[Quest] {text}");
            return;
        }

        _ = _framework.RunOnFrameworkThread(() =>
        {
            try
            {
                services.Toast.ShowQuest(text);
                services.Chat.Print($"[琉璃] {text}");
            }
            catch (Exception ex)
            {
                _log.Warning(ex, $"[Quest] Could not show: {text}");
            }
        });
    }

    // Constructor injection (see BuiltInFishingService.Production.cs).
    private sealed class Services(IToastGui toast, IChatGui chat)
    {
        public IToastGui Toast { get; } = toast;

        public IChatGui Chat { get; } = chat;
    }
}
