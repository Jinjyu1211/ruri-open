using System;
using System.Collections.Concurrent;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace Ruri;

/// <summary>
/// Bounded cache of shared game icons for the order editor. Texture objects are owned by
/// <see cref="ITextureProvider"/> and must not be manually disposed; this cache only keeps
/// references alive, never creates duplicate lookups per frame, and remembers failed ids so
/// a bad icon can never throw inside a UI frame.
/// </summary>
public sealed class IconCache : IDisposable
{
    private readonly ITextureProvider _textureProvider;
    private readonly ConcurrentDictionary<ItemIconKey, ISharedImmediateTexture> _icons = new();
    private readonly ConcurrentDictionary<ItemIconKey, byte> _failedIcons = new();
    private bool _disposed;

    public IconCache(ITextureProvider textureProvider)
    {
        _textureProvider = textureProvider ?? throw new ArgumentNullException(nameof(textureProvider));
    }

    /// <summary>
    /// Returns the shared texture for an item icon, or <c>null</c> when the icon id is zero,
    /// the texture is not loaded yet, or loading failed. Failed ids are remembered so the
    /// lookup is not repeated every frame; the caller draws a fixed-size placeholder instead.
    /// </summary>
    public ISharedImmediateTexture? GetItemIcon(uint iconId, bool isHq = false)
    {
        var key = new ItemIconKey(iconId, isHq);
        if (iconId == 0 || _failedIcons.ContainsKey(key))
            return null;

        if (_icons.TryGetValue(key, out var cached))
            return cached;

        ISharedImmediateTexture texture;
        try
        {
            texture = _textureProvider.GetFromGameIcon(new GameIconLookup(iconId, itemHq: isHq));
        }
        catch
        {
            // An invalid/absent icon must never break the Draw frame; remember and placehold.
            _failedIcons[key] = 0;
            return null;
        }

        _icons[key] = texture;
        return texture;
    }

    /// <summary>
    /// Attempts to obtain the wrap for a size-aware icon draw, returning null when unavailable.
    /// </summary>
    public IDalamudTextureWrap? TryGetWrap(uint iconId, bool isHq = false)
    {
        var texture = GetItemIcon(iconId, isHq);
        if (texture == null)
            return null;

        return texture.TryGetWrap(out var wrap, out _) ? wrap : null;
    }

    public void Clear()
    {
        _icons.Clear();
        _failedIcons.Clear();
    }

    private readonly record struct ItemIconKey(uint IconId, bool IsHq);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        // Shared textures are owned by ITextureProvider; do not dispose individual wraps.
        _icons.Clear();
        _failedIcons.Clear();
    }
}
