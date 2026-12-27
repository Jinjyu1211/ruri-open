using System;

namespace Ruri.Crafting.Rules;

/// <summary>
/// Version identity of a crafting ruleset. The fingerprint is a deterministic SHA-256 over the
/// canonical serialization of every rule value, so any numeric change produces a different
/// fingerprint and cached solver results can never cross rule versions.
/// </summary>
public sealed record CraftRuleVersion(string Id, int Major, int Minor, string Fingerprint)
{
    public string Display => $"{Id}-{Major}.{Minor}";

    public override string ToString() => $"{Display}/{Fingerprint[..Math.Min(12, Fingerprint.Length)]}";
}
