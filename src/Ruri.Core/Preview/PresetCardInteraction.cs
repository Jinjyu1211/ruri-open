namespace Ruri.Core.Preview;

public enum PresetCardAction
{
    Select,
    OpenDetails,
}

public static class PresetCardInteraction
{
    public static PresetCardAction Resolve(bool isDoubleClick)
        => isDoubleClick ? PresetCardAction.OpenDetails : PresetCardAction.Select;
}
