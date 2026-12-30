using System;

namespace Ruri.Adapters.Dalamud;

internal sealed class MainHandEffect
{
    private uint _tool;
    private bool _enhanced;

    public bool Resolve(uint tool, Func<uint, string?> readDescription)
    {
        if (tool == _tool)
            return _enhanced;

        _tool = 0;
        _enhanced = false;
        if (tool == 0 || readDescription(tool) is not { } description)
            return false;

        _enhanced = description.Contains("高品质状态时品质上升量是通常状态的1.75倍", StringComparison.Ordinal);
        _tool = tool;
        return _enhanced;
    }
}
