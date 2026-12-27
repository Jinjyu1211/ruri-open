using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Ruri.UiPreview.Rendering;

/// <summary>RGBA texture sampled by the rasterizer (font atlas pages and fake item icons).</summary>
internal sealed class RgbaTexture
{
    public RgbaTexture(int width, int height, byte[] rgba)
    {
        Width = width;
        Height = height;
        Rgba = rgba;
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Rgba { get; }

    /// <summary>Bilinear sample with clamp-to-edge, returning straight-alpha RGBA in 0..1.</summary>
    public Vector4 Sample(Vector2 uv)
    {
        var x = uv.X * Width - 0.5f;
        var y = uv.Y * Height - 0.5f;
        var x0 = (int)MathF.Floor(x);
        var y0 = (int)MathF.Floor(y);
        var fx = x - x0;
        var fy = y - y0;
        var c00 = Texel(x0, y0);
        var c10 = Texel(x0 + 1, y0);
        var c01 = Texel(x0, y0 + 1);
        var c11 = Texel(x0 + 1, y0 + 1);
        return Vector4.Lerp(Vector4.Lerp(c00, c10, fx), Vector4.Lerp(c01, c11, fx), fy);
    }

    private Vector4 Texel(int x, int y)
    {
        x = Math.Clamp(x, 0, Width - 1);
        y = Math.Clamp(y, 0, Height - 1);
        var i = (y * Width + x) * 4;
        return new Vector4(Rgba[i], Rgba[i + 1], Rgba[i + 2], Rgba[i + 3]) / 255f;
    }
}

/// <summary>
/// Tiny scanline rasterizer for ImDrawData: textured, vertex-coloured triangles with
/// scissor rectangles and straight-alpha "over" blending in sRGB space (what the DX11
/// backend does). ImGui already emits anti-aliasing fringes as geometry, so sampling
/// at pixel centres with a top-left fill rule reproduces the in-game look closely.
/// </summary>
internal sealed class SoftwareRasterizer
{
    private readonly float[] _rgb;
    private readonly Dictionary<ulong, RgbaTexture> _textures;

    public SoftwareRasterizer(int width, int height, Vector3 clearColor, Dictionary<ulong, RgbaTexture> textures)
    {
        Width = width;
        Height = height;
        _rgb = new float[width * height * 3];
        _textures = textures;
        for (var i = 0; i < width * height; i++)
        {
            _rgb[i * 3] = clearColor.X;
            _rgb[i * 3 + 1] = clearColor.Y;
            _rgb[i * 3 + 2] = clearColor.Z;
        }
    }

    public int Width { get; }
    public int Height { get; }

    public int MissingTextureDraws { get; private set; }

    public unsafe void Render(ImDrawDataPtr drawData)
    {
        var displayPos = drawData.DisplayPos;
        for (var listIndex = 0; listIndex < drawData.CmdListsCount; listIndex++)
        {
            var list = new ImDrawListPtr(drawData.CmdLists[listIndex]);
            var vertices = (ImDrawVert*)list.VtxBuffer.Data;
            var indices = (ushort*)list.IdxBuffer.Data;
            var commands = (ImDrawCmd*)list.CmdBuffer.Data;
            var commandCount = list.CmdBuffer.Size;
            for (var c = 0; c < commandCount; c++)
            {
                var cmd = commands[c];
                if (cmd.UserCallback != null || cmd.ElemCount == 0)
                    continue;

                var clip = cmd.ClipRect - new Vector4(displayPos, displayPos.X, displayPos.Y);
                var clipMinX = Math.Max(0, (int)clip.X);
                var clipMinY = Math.Max(0, (int)clip.Y);
                var clipMaxX = Math.Min(Width, (int)clip.Z);
                var clipMaxY = Math.Min(Height, (int)clip.W);
                if (clipMaxX <= clipMinX || clipMaxY <= clipMinY)
                    continue;

                _textures.TryGetValue(cmd.TextureId.Handle, out var texture);
                if (texture is null)
                    MissingTextureDraws++;

                for (var e = 0; e < cmd.ElemCount; e += 3)
                {
                    var i0 = indices[cmd.IdxOffset + e] + cmd.VtxOffset;
                    var i1 = indices[cmd.IdxOffset + e + 1] + cmd.VtxOffset;
                    var i2 = indices[cmd.IdxOffset + e + 2] + cmd.VtxOffset;
                    DrawTriangle(
                        vertices[i0], vertices[i1], vertices[i2],
                        displayPos, texture,
                        clipMinX, clipMinY, clipMaxX, clipMaxY);
                }
            }
        }
    }

    public byte[] ToRgbBytes()
    {
        var bytes = new byte[_rgb.Length];
        for (var i = 0; i < _rgb.Length; i++)
            bytes[i] = (byte)Math.Clamp((int)MathF.Round(_rgb[i] * 255f), 0, 255);
        return bytes;
    }

    private static Vector4 Unpack(uint col)
        => new Vector4(col & 0xFF, (col >> 8) & 0xFF, (col >> 16) & 0xFF, (col >> 24) & 0xFF) / 255f;

    private static float Edge(Vector2 a, Vector2 b, Vector2 p)
        => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

    private static bool IsTopLeft(Vector2 a, Vector2 b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        return dy < 0 || (dy == 0 && dx > 0);
    }

    private void DrawTriangle(
        ImDrawVert v0, ImDrawVert v1, ImDrawVert v2,
        Vector2 offset, RgbaTexture? texture,
        int clipMinX, int clipMinY, int clipMaxX, int clipMaxY)
    {
        var p0 = v0.Pos - offset;
        var p1 = v1.Pos - offset;
        var p2 = v2.Pos - offset;
        var area = Edge(p0, p1, p2);
        if (MathF.Abs(area) < 1e-6f)
            return;
        if (area < 0)
        {
            (v1, v2) = (v2, v1);
            (p1, p2) = (p2, p1);
            area = -area;
        }

        var minX = Math.Max(clipMinX, (int)MathF.Floor(MathF.Min(p0.X, MathF.Min(p1.X, p2.X))));
        var minY = Math.Max(clipMinY, (int)MathF.Floor(MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y))));
        var maxX = Math.Min(clipMaxX, (int)MathF.Ceiling(MathF.Max(p0.X, MathF.Max(p1.X, p2.X))));
        var maxY = Math.Min(clipMaxY, (int)MathF.Ceiling(MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y))));
        if (maxX <= minX || maxY <= minY)
            return;

        var tl0 = IsTopLeft(p1, p2);
        var tl1 = IsTopLeft(p2, p0);
        var tl2 = IsTopLeft(p0, p1);
        var c0 = Unpack(v0.Col);
        var c1 = Unpack(v1.Col);
        var c2 = Unpack(v2.Col);
        var invArea = 1f / area;

        for (var y = minY; y < maxY; y++)
        {
            for (var x = minX; x < maxX; x++)
            {
                var p = new Vector2(x + 0.5f, y + 0.5f);
                var w0 = Edge(p1, p2, p);
                var w1 = Edge(p2, p0, p);
                var w2 = Edge(p0, p1, p);
                if (w0 < 0 || w1 < 0 || w2 < 0)
                    continue;
                if ((w0 == 0 && !tl0) || (w1 == 0 && !tl1) || (w2 == 0 && !tl2))
                    continue;

                var l0 = w0 * invArea;
                var l1 = w1 * invArea;
                var l2 = w2 * invArea;
                var color = c0 * l0 + c1 * l1 + c2 * l2;
                if (texture is not null)
                {
                    var uv = v0.Uv * l0 + v1.Uv * l1 + v2.Uv * l2;
                    color *= texture.Sample(uv);
                }

                var alpha = color.W;
                if (alpha <= 0.0005f)
                    continue;
                var index = (y * Width + x) * 3;
                _rgb[index] = color.X * alpha + _rgb[index] * (1 - alpha);
                _rgb[index + 1] = color.Y * alpha + _rgb[index + 1] * (1 - alpha);
                _rgb[index + 2] = color.Z * alpha + _rgb[index + 2] * (1 - alpha);
            }
        }
    }
}
