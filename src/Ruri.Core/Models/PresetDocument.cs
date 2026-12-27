using System;
using System.Collections.Generic;

namespace Ruri.Core.Models;

/// <summary>
/// A preset document shared by local storage and the ImGui editor.
/// Item icons are resolved from ItemId at render time and are intentionally not persisted.
/// </summary>
public sealed class PresetDocument
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public string CategoryId { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<OrderImport> Orders { get; set; } = [];

    public PresetDocument DeepCopy()
    {
        return new PresetDocument
        {
            Id = Id,
            Name = Name,
            Description = Description,
            Tag = Tag,
            CategoryId = CategoryId,
            CreatedAtUtc = CreatedAtUtc,
            UpdatedAtUtc = UpdatedAtUtc,
            Orders = Orders.ConvertAll(static order => order.DeepCopy()),
        };
    }
}

public sealed record PresetLoadResult(
    IReadOnlyList<PresetDocument> Documents,
    bool CanSave,
    string? Error);
