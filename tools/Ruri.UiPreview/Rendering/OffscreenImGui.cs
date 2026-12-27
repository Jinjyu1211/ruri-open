using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;

namespace Ruri.UiPreview.Rendering;

/// <summary>
/// Owns a private ImGui context with a CJK body font and a FontAwesome icon font, runs
/// frames against a fixed display size and rasterizes the final frame to PNG.
/// </summary>
internal sealed unsafe class OffscreenImGui : IDisposable
{
    private const ulong FontTextureBase = 0x1000;

    private readonly ImGuiContextPtr _context;
    private readonly List<IntPtr> _nativeAllocations = [];
    private readonly Dictionary<ulong, RgbaTexture> _textures = [];
    private ulong _nextUserTexture = 0x8000;

    public OffscreenImGui(float fontSizePx, string bodyFontPath, string iconFontPath)
    {
        _context = ImGui.CreateContext();
        ImGui.SetCurrentContext(_context);
        var io = ImGui.GetIO();
        io.Handle->IniFilename = null;
        io.Handle->LogFilename = null;
        io.DeltaTime = 1f / 60f;
        io.DisplaySize = new Vector2(1280, 720);
        io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard;

        FontSize = fontSizePx;
        var fonts = io.Fonts;

        var bodyConfig = ImGui.ImFontConfig();
        bodyConfig.OversampleH = 1;
        bodyConfig.OversampleV = 1;
        bodyConfig.PixelSnapH = true;
        BodyFont = fonts.AddFontFromFileTTF(bodyFontPath, fontSizePx, bodyConfig, BodyGlyphRanges());

        var iconConfig = ImGui.ImFontConfig();
        iconConfig.OversampleH = 1;
        iconConfig.OversampleV = 1;
        iconConfig.PixelSnapH = true;
        iconConfig.GlyphMinAdvanceX = fontSizePx;
        IconFont = fonts.AddFontFromFileTTF(iconFontPath, fontSizePx, iconConfig, Ranges(0xE000, 0xF8FF));

        if (!fonts.Build())
            throw new InvalidOperationException("ImGui font atlas build failed.");

        for (var index = 0; index < fonts.Textures.Size; index++)
        {
            byte* pixels;
            int width;
            int height;
            fonts.GetTexDataAsRGBA32(index, &pixels, &width, &height);
            var bytes = new byte[width * height * 4];
            Marshal.Copy((IntPtr)pixels, bytes, 0, bytes.Length);
            var id = FontTextureBase + (ulong)index;
            fonts.SetTexID(index, new ImTextureID(id));
            _textures[id] = new RgbaTexture(width, height, bytes);
        }

        io.FontDefault = BodyFont;
    }

    public float FontSize { get; }
    public ImFontPtr BodyFont { get; }
    public ImFontPtr IconFont { get; }

    public int LastMissingTextureDraws { get; private set; }

    /// <summary>Registers an RGBA image (for fake item icons) and returns its texture id.</summary>
    public ImTextureID RegisterTexture(RgbaTexture texture)
    {
        var id = _nextUserTexture++;
        _textures[id] = texture;
        return new ImTextureID(id);
    }

    /// <summary>
    /// Runs <paramref name="frames"/> frames of <paramref name="draw"/> (enough for auto-sized
    /// windows and eased animations to settle) and writes the last frame to <paramref name="pngPath"/>.
    /// </summary>
    public void Capture(
        string pngPath,
        int width,
        int height,
        Action draw,
        Vector2? mouse = null,
        int frames = 40,
        Action<int>? beforeFrame = null,
        Vector3? clearColor = null)
    {
        ImGui.SetCurrentContext(_context);
        var io = ImGui.GetIO();
        io.DisplaySize = new Vector2(width, height);
        for (var frame = 0; frame < frames; frame++)
        {
            io.DeltaTime = 1f / 60f;
            io.MousePos = mouse ?? new Vector2(-float.MaxValue, -float.MaxValue);
            beforeFrame?.Invoke(frame);
            // Let thread-pool work started by the UI (estimates, debounced search) land.
            System.Threading.Thread.Sleep(6);
            ImGui.NewFrame();
            draw();
            ImGui.Render();
        }

        var rasterizer = new SoftwareRasterizer(width, height, clearColor ?? new Vector3(0.06f, 0.06f, 0.07f), _textures);
        rasterizer.Render(ImGui.GetDrawData());
        LastMissingTextureDraws = rasterizer.MissingTextureDraws;
        PngWriter.WriteRgb(pngPath, width, height, rasterizer.ToRgbBytes());
    }

    private ushort* BodyGlyphRanges()
    {
        // Same coverage as ImGui's ChineseFull plus the arrows/geometric blocks some
        // labels use, so nothing in the preview renders as '?' that renders in game.
        return Ranges(
            0x0020, 0x00FF,
            0x2000, 0x206F,
            0x2100, 0x21FF,
            0x2460, 0x24FF,
            0x2500, 0x25FF,
            0x2600, 0x26FF,
            0x3000, 0x30FF,
            0x31F0, 0x31FF,
            0x4E00, 0x9FAF,
            0xFF00, 0xFFEF,
            0xFFFD, 0xFFFD);
    }

    private ushort* Ranges(params int[] pairs)
    {
        var bytes = (pairs.Length + 1) * sizeof(ushort);
        var memory = Marshal.AllocHGlobal(bytes);
        _nativeAllocations.Add(memory);
        var ranges = (ushort*)memory;
        for (var i = 0; i < pairs.Length; i++)
            ranges[i] = (ushort)pairs[i];
        ranges[pairs.Length] = 0;
        return ranges;
    }

    public static string ResolveDalamudAsset(string fileName)
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("DALAMUD_ASSETS") is { Length: > 0 } custom
                ? Path.Combine(custom, "UIRes", fileName)
                : null,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "XIVLauncherCN", "dalamudAssets", "dev", "UIRes", fileName),
        };
        foreach (var candidate in candidates)
        {
            if (candidate is not null && File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException($"Dalamud UI resource '{fileName}' was not found.", fileName);
    }

    public void Dispose()
    {
        ImGui.DestroyContext(_context);
        foreach (var allocation in _nativeAllocations)
            Marshal.FreeHGlobal(allocation);
        _nativeAllocations.Clear();
    }
}
