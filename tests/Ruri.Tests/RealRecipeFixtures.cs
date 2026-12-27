using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Ruri.Core.Crafting;

namespace Ruri.Tests;

/// <summary>
/// Real CN-client recipe fixtures captured with <c>tools/Ruri.SolverBench</c>
/// (<c>fixtures --profiles P --recipes ids --goals g</c>, client 7.51, 2026-10-13). Each entry is
/// the exact <see cref="CraftState"/> the plugin builds for that recipe/stat profile plus the
/// HQ-material starting quality. Profiles are synthetic stat sets (audit: 5865/5577/791 L100,
/// low90: 4045/3964/601 L90, low70: 2100/2000/520 L70), not gear guarantees.
/// </summary>
public static class RealRecipeFixtures
{
    public sealed record Fixture(string Name, int StartQuality, CraftState Craft)
    {
        public override string ToString() => Name;
    }

    private const string Json = """
[
  {"Name":"鬃背兽肉饼 r36086 audit Hq0","StartQuality":0,"Craft":{"StatCraftsmanship":5865,"StatControl":5577,"StatCP":791,"StatLevel":100,"UnlockedManipulation":true,"ItemId":46008,"RecipeId":36086,"ClassJobId":15,"CraftLevel":100,"CraftDurability":70,"CraftProgress":9000,"CraftQualityMax":18700,"CraftProgressDivider":170,"CraftProgressModifier":90,"CraftQualityDivider":150,"CraftQualityModifier":75,"CanHq":true,"RequireHq":true,"ConditionFlags":15,"IsCollectable":false,"RequiredQuality":0}},
  {"Name":"鬃背兽肉饼 r36086 audit HqMat","StartQuality":9350,"Craft":{"StatCraftsmanship":5865,"StatControl":5577,"StatCP":791,"StatLevel":100,"UnlockedManipulation":true,"ItemId":46008,"RecipeId":36086,"ClassJobId":15,"CraftLevel":100,"CraftDurability":70,"CraftProgress":9000,"CraftQualityMax":18700,"CraftProgressDivider":170,"CraftProgressModifier":90,"CraftQualityDivider":150,"CraftQualityModifier":75,"CanHq":true,"RequireHq":true,"ConditionFlags":15,"IsCollectable":false,"RequiredQuality":0}},
  {"Name":"焦糖爆米花 r37825 audit Hq0","StartQuality":0,"Craft":{"StatCraftsmanship":5865,"StatControl":5577,"StatCP":791,"StatLevel":100,"UnlockedManipulation":true,"ItemId":49240,"RecipeId":37825,"ClassJobId":15,"CraftLevel":100,"CraftDurability":70,"CraftProgress":10040,"CraftQualityMax":21200,"CraftProgressDivider":170,"CraftProgressModifier":90,"CraftQualityDivider":150,"CraftQualityModifier":75,"CanHq":true,"RequireHq":true,"ConditionFlags":15,"IsCollectable":false,"RequiredQuality":0}},
  {"Name":"焦糖爆米花 r37825 audit HqMat","StartQuality":10600,"Craft":{"StatCraftsmanship":5865,"StatControl":5577,"StatCP":791,"StatLevel":100,"UnlockedManipulation":true,"ItemId":49240,"RecipeId":37825,"ClassJobId":15,"CraftLevel":100,"CraftDurability":70,"CraftProgress":10040,"CraftQualityMax":21200,"CraftProgressDivider":170,"CraftProgressModifier":90,"CraftQualityDivider":150,"CraftQualityModifier":75,"CanHq":true,"RequireHq":true,"ConditionFlags":15,"IsCollectable":false,"RequiredQuality":0}},
  {"Name":"人造暗物质β r36758 audit Nq","StartQuality":0,"Craft":{"StatCraftsmanship":5865,"StatControl":5577,"StatCP":791,"StatLevel":100,"UnlockedManipulation":true,"ItemId":46856,"RecipeId":36758,"ClassJobId":8,"CraftLevel":100,"CraftDurability":35,"CraftProgress":5130,"CraftQualityMax":12716,"CraftProgressDivider":170,"CraftProgressModifier":90,"CraftQualityDivider":150,"CraftQualityModifier":75,"CanHq":false,"RequireHq":false,"ConditionFlags":15,"IsCollectable":false,"RequiredQuality":12700}},
  {"Name":"月精金锭 r34890 low90 Hq0","StartQuality":0,"Craft":{"StatCraftsmanship":4045,"StatControl":3964,"StatCP":601,"StatLevel":90,"UnlockedManipulation":true,"ItemId":36173,"RecipeId":34890,"ClassJobId":9,"CraftLevel":90,"CraftDurability":35,"CraftProgress":2925,"CraftQualityMax":7800,"CraftProgressDivider":130,"CraftProgressModifier":80,"CraftQualityDivider":115,"CraftQualityModifier":70,"CanHq":true,"RequireHq":true,"ConditionFlags":15,"IsCollectable":false,"RequiredQuality":0}},
  {"Name":"条约圆手锯 r34961 low90 Hq0","StartQuality":0,"Craft":{"StatCraftsmanship":4045,"StatControl":3964,"StatCP":601,"StatLevel":90,"UnlockedManipulation":true,"ItemId":36687,"RecipeId":34961,"ClassJobId":9,"CraftLevel":90,"CraftDurability":70,"CraftProgress":4300,"CraftQualityMax":12800,"CraftProgressDivider":130,"CraftProgressModifier":80,"CraftQualityDivider":115,"CraftQualityModifier":70,"CanHq":true,"RequireHq":true,"ConditionFlags":15,"IsCollectable":false,"RequiredQuality":0}},
  {"Name":"条约圆手锯 r34961 low90 HqMat","StartQuality":6400,"Craft":{"StatCraftsmanship":4045,"StatControl":3964,"StatCP":601,"StatLevel":90,"UnlockedManipulation":true,"ItemId":36687,"RecipeId":34961,"ClassJobId":9,"CraftLevel":90,"CraftDurability":70,"CraftProgress":4300,"CraftQualityMax":12800,"CraftProgressDivider":130,"CraftProgressModifier":80,"CraftQualityDivider":115,"CraftQualityModifier":70,"CanHq":true,"RequireHq":true,"ConditionFlags":15,"IsCollectable":false,"RequiredQuality":0}},
  {"Name":"收藏用完满木钓竿 r34901 low90 CollectHigh","StartQuality":3600,"Craft":{"StatCraftsmanship":4045,"StatControl":3964,"StatCP":601,"StatLevel":90,"UnlockedManipulation":true,"ItemId":36619,"RecipeId":34901,"ClassJobId":8,"CraftLevel":90,"CraftDurability":80,"CraftProgress":3500,"CraftQualityMax":7200,"CraftProgressDivider":130,"CraftProgressModifier":90,"CraftQualityDivider":115,"CraftQualityModifier":80,"CanHq":true,"RequireHq":false,"ConditionFlags":15,"IsCollectable":true,"RequiredQuality":6840}},
  {"Name":"复仇烈拳握柄 r1210 low70 Hq0","StartQuality":0,"Craft":{"StatCraftsmanship":2100,"StatControl":2000,"StatCP":520,"StatLevel":70,"UnlockedManipulation":true,"ItemId":5571,"RecipeId":1210,"ClassJobId":9,"CraftLevel":50,"CraftDurability":80,"CraftProgress":250,"CraftQualityMax":2500,"CraftProgressDivider":50,"CraftProgressModifier":80,"CraftQualityDivider":30,"CraftQualityModifier":70,"CanHq":true,"RequireHq":true,"ConditionFlags":15,"IsCollectable":false,"RequiredQuality":0}},
  {"Name":"罗刹剑 r33073 low70 Hq0","StartQuality":0,"Craft":{"StatCraftsmanship":2100,"StatControl":2000,"StatCP":520,"StatLevel":70,"UnlockedManipulation":true,"ItemId":23768,"RecipeId":33073,"ClassJobId":9,"CraftLevel":70,"CraftDurability":70,"CraftProgress":1500,"CraftQualityMax":6100,"CraftProgressDivider":90,"CraftProgressModifier":80,"CraftQualityDivider":70,"CraftQualityModifier":70,"CanHq":true,"RequireHq":true,"ConditionFlags":15,"IsCollectable":false,"RequiredQuality":0}},
  {"Name":"第二期重建用的特供衣柜 r33753 audit Hq0 expert","StartQuality":0,"Craft":{"StatCraftsmanship":5865,"StatControl":5577,"StatCP":791,"StatLevel":100,"UnlockedManipulation":true,"ItemId":29832,"RecipeId":33753,"ClassJobId":8,"CraftLevel":80,"CraftDurability":60,"CraftProgress":3856,"CraftQualityMax":12323,"CraftProgressDivider":140,"CraftProgressModifier":100,"CraftQualityDivider":130,"CraftQualityModifier":100,"CanHq":true,"RequireHq":true,"IsExpert":true,"ConditionFlags":115,"IsCollectable":false,"RequiredQuality":0}},
  {"Name":"最终改良用松木木材 r34587 audit CollectHigh expert","StartQuality":0,"Craft":{"StatCraftsmanship":5865,"StatControl":5577,"StatCP":791,"StatLevel":100,"UnlockedManipulation":true,"ItemId":31750,"RecipeId":34587,"ClassJobId":8,"CraftLevel":80,"CraftDurability":60,"CraftProgress":4220,"CraftQualityMax":14618,"CraftProgressDivider":140,"CraftProgressModifier":100,"CraftQualityDivider":130,"CraftQualityModifier":100,"CanHq":true,"RequireHq":false,"IsExpert":true,"ConditionFlags":115,"IsCollectable":true,"RequiredQuality":12300}}
]
""";

    public static IReadOnlyList<Fixture> All { get; } =
        JsonSerializer.Deserialize<List<Fixture>>(Json)!.ToArray();

    public static Fixture Get(string namePrefix) => All.First(fixture => fixture.Name.Contains(namePrefix, System.StringComparison.Ordinal));

    /// <summary>Ordinary (non-expert) fixtures.</summary>
    public static IEnumerable<object[]> Cases() => All.Where(fixture => !fixture.Craft.IsExpert).Select(fixture => new object[] { fixture });

    /// <summary>Expert fixtures (Ishgard restoration, condition profile 115).</summary>
    public static IEnumerable<object[]> ExpertCases() => All.Where(fixture => fixture.Craft.IsExpert).Select(fixture => new object[] { fixture });
}
