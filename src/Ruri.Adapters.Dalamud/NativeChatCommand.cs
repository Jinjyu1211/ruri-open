using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Sends a line through the game's chat box, the way a typed command goes in, so plugins that
/// read their commands from chat (DailyRoutines' /pdr) see it. Framework thread only.
/// </summary>
public static unsafe class NativeChatCommand
{
    public static bool Send(string command)
    {
        var uiModule = UIModule.Instance();
        if (uiModule == null)
            return false;
        var text = Utf8String.FromString(command);
        if (text == null)
            return false;
        try
        {
            uiModule->ProcessChatBoxEntry(text);
            return true;
        }
        finally
        {
            text->Dtor();
            IMemorySpace.Free(text);
        }
    }
}
