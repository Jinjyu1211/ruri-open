using System.Runtime.InteropServices;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Ruri.Cosmic.Runtime;

namespace Ruri.Cosmic.Game;

/// <summary>
/// Optional integrations: ruri's own stop chime (synthesised WAV, volume-scaled), NotificationMaster,
/// TextAdvance/YesAlready pause requests (shared-data convention) and PandorasBox feature hand-off.
/// Every call fails soft when the other plugin is absent.
/// </summary>
public sealed class CosmicSideEffects : ICosmicSideEffects, IDisposable
{
    private const string RequesterName = "Ruri.Cosmic";
    private static readonly string[] PandoraFeatures = ["Pandora Quick Gather", "Auto-interact with Gathering Nodes", "Auto-select Turn-ins", "Auto-Cordial"];

    private readonly IDalamudPluginInterface _pi;
    private readonly Action<string>? _warn;
    private readonly Dictionary<string, bool> _pandoraSaved = [];
    private HashSet<string>? _textAdvance;
    private HashSet<string>? _yesAlready;

    public CosmicSideEffects(IDalamudPluginInterface pi, Action<string>? warn = null)
    {
        _pi = pi;
        _warn = warn;
    }

    private bool Loaded(string name) => Ruri.Gathering.Game.PluginPresence.IsLoadedIgnoreCase(_pi, name);

    public bool NotificationMasterAvailable => Loaded("NotificationMaster");

    public bool StylistAvailable => Loaded("Stylist");

    // ---------------------------------------------------------------- sound

    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySound(byte[] sound, IntPtr module, uint flags);

    private const uint SndMemory = 0x0004;
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private byte[]? _chime;

    public void PlayStopSound(float volume)
    {
        try
        {
            _chime = BuildChime(Math.Clamp(volume, 0f, 1f));
            PlaySound(_chime, IntPtr.Zero, SndMemory | SndAsync | SndNoDefault);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"提示音播放失败：{ex.Message}");
        }
    }

    /// <summary>Two-tone chime, 16-bit mono 22.05 kHz PCM, amplitude scaled by volume.</summary>
    public static byte[] BuildChime(float volume)
    {
        const int rate = 22050;
        var tones = new[] { (Freq: 880.0, Ms: 160), (Freq: 1318.5, Ms: 260) };
        var samples = tones.Sum(t => rate * t.Ms / 1000);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8);
        w.Write(36 + samples * 2);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(rate);
        w.Write(rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(samples * 2);
        foreach (var (freq, toneMs) in tones)
        {
            var n = rate * toneMs / 1000;
            for (var i = 0; i < n; i++)
            {
                var envelope = Math.Min(1.0, Math.Min(i, n - i) / (rate * 0.01));
                var v = Math.Sin(2 * Math.PI * freq * i / rate) * envelope * volume * 0.6;
                w.Write((short)(v * short.MaxValue));
            }
        }

        w.Flush();
        return ms.ToArray();
    }

    // ---------------------------------------------------------------- NotificationMaster

    public void NotifyStopped(string message, bool focus, bool toast, bool flash)
    {
        if (!NotificationMasterAvailable || !(focus || toast || flash))
            return;
        try
        {
            if (focus)
                _pi.GetIpcSubscriber<bool>("NotificationMasterAPI.TryFocusGame").InvokeFunc();
            if (toast)
                _pi.GetIpcSubscriber<string, string, bool>("NotificationMasterAPI.DisplayToastNotification").InvokeFunc("琉璃宇宙探索已停止", message);
            if (flash)
                _pi.GetIpcSubscriber<bool>("NotificationMasterAPI.FlashTaskbarIcon").InvokeFunc();
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"NotificationMaster 调用失败：{ex.Message}");
        }
    }

    // ---------------------------------------------------------------- TextAdvance / YesAlready

    public void SetTextAdvancePaused(bool paused) => SetStopRequest("TextAdvance.StopRequests", ref _textAdvance, paused);

    public void SetYesAlreadyPaused(bool paused) => SetStopRequest("YesAlready.StopRequests", ref _yesAlready, paused);

    private void SetStopRequest(string tag, ref HashSet<string>? set, bool paused)
    {
        try
        {
            set ??= _pi.GetOrCreateData(tag, () => new HashSet<string>());
            lock (set)
            {
                if (paused)
                    set.Add(RequesterName);
                else
                    set.Remove(RequesterName);
            }
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"{tag} 写入失败：{ex.Message}");
        }
    }

    // ---------------------------------------------------------------- PandorasBox

    public void SuspendPandora(bool includeCordial)
    {
        if (!Loaded("PandorasBox"))
            return;
        try
        {
            var get = _pi.GetIpcSubscriber<string, bool?>("PandorasBox.GetFeatureEnabled");
            var set = _pi.GetIpcSubscriber<string, bool, object>("PandorasBox.SetFeatureEnabled");
            foreach (var f in PandoraFeatures)
            {
                if (f == "Auto-Cordial" && !includeCordial)
                    continue;
                if (get.InvokeFunc(f) != true)
                    continue;
                _pandoraSaved[f] = true;
                set.InvokeAction(f, false);
            }
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"PandorasBox 托管失败：{ex.Message}");
        }
    }

    public void RestorePandora()
    {
        if (_pandoraSaved.Count == 0)
            return;
        try
        {
            var set = _pi.GetIpcSubscriber<string, bool, object>("PandorasBox.SetFeatureEnabled");
            foreach (var f in _pandoraSaved.Keys)
                set.InvokeAction(f, true);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"PandorasBox 恢复失败：{ex.Message}");
        }
        finally
        {
            _pandoraSaved.Clear();
        }
    }

    public void Dispose()
    {
        SetTextAdvancePaused(false);
        SetYesAlreadyPaused(false);
        RestorePandora();
        try
        {
            if (_textAdvance != null)
                _pi.RelinquishData("TextAdvance.StopRequests");
            if (_yesAlready != null)
                _pi.RelinquishData("YesAlready.StopRequests");
        }
        catch
        {
            // best effort
        }
    }
}
