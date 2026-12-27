using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.Runtime;

public sealed partial class CosmicEngine
{
    private const uint SprintGeneralAction = 4;
    private const uint StellarSprintStatus = 4398;
    private const uint StellarContributorStatus = 4409;
    private readonly HashSet<int> _requestFilled = [];
    private bool _requestMenuOpen;

    /// <summary>Raised when the overlay should open/close on entering/leaving a planet.</summary>
    public event Action<bool>? OverlayVisibilityRequested;

    private void BackgroundTick()
    {
        var now = _clock.UtcNow;
        if (!_firstEnterHandled)
        {
            _enteredAt ??= now;
            if (Config.Overlay.AutoOpen)
                OverlayVisibilityRequested?.Invoke(true);
            if (Config.AutoStartOnEnter && !IsRunning)
            {
                if (now - _enteredAt.Value < TimeSpan.FromMilliseconds(1000) || _game.IsBusy || !_game.ScreenReady)
                    goto afterAutoStart;
                Start();
            }

            _firstEnterHandled = true;
        }

    afterAutoStart:
        if (!LiveEnabled)
            return;

        // Auto sprint (Stellar Sprint inside cosmic zones).
        if (Config.Movement.AutoSprint && !_game.HasStatus(StellarSprintStatus) && _game.Condition(CosmicCondition.NormalConditions)
            && _game.IsMoving && (CosmicJobs.IsCosmicJob(_game.JobId)) && _game.IsGeneralActionReady(SprintGeneralAction)
            && _throttle.Ready("sprint", 1000))
            _game.UseGeneralAction(SprintGeneralAction);

        if (Config.RemoveStellarBuff && _game.HasStatus(StellarContributorStatus) && _throttle.Ready("remove-buff", 500))
            _game.RemoveStatus(StellarContributorStatus);

        if (Config.Safety.AutoCloseReward && _game.AddonReady("WKSReward") && _throttle.Ready("close-reward", 500))
            _game.Callback("WKSReward", true, -1);

        if (Config.Lottery.AutoLottery && !IsRunning && _throttle.Ready("lottery-watch", 500) && _game.AddonReady(LotteryAddon))
            Start();

        if (IsRunning)
            RequestFill();
    }

    /// <summary>
    /// Hand-in window filler: open each slot's icon menu and pick the first candidate (10 ms apart),
    /// skipping filled slots without stopping, then press hand over once every slot is filled.
    /// </summary>
    private void RequestFill()
    {
        if (!_game.AddonReady("Request"))
        {
            _requestFilled.Clear();
            _requestMenuOpen = false;
            return;
        }

        if (!_throttle.Ready("request-fill", 10))
            return;
        var count = _game.ReadAddonInt("Request", 3) ?? 0;
        if (count <= 0)
            return;

        if (_game.AddonReady("ContextIconMenu"))
        {
            _game.Callback("ContextIconMenu", false, 0, 0, 1021003u, 0u, 0);
            for (var i = 0; i < count; i++)
            {
                if (_requestFilled.Add(i))
                    break;
            }

            _requestMenuOpen = false;
            return;
        }

        for (var i = 0; i < count; i++)
        {
            if (_requestFilled.Contains(i))
                continue;
            if (!_requestMenuOpen)
            {
                _game.Callback("Request", false, 2, i, 0, 0);
                _requestMenuOpen = true;
            }

            return;
        }

        if (_game.ButtonEnabled("Request", 14) && _throttle.Ready("request-handover", 1000))
            _game.ClickButton("Request", 14);
    }

    /// <summary>TextAdvance / YesAlready pause while picking or abandoning missions; always released after.</summary>
    private void UpdatePluginPauses()
    {
        var want = State is CosmicState.PickMission or CosmicState.Abandon;
        if (want == _pluginPausesActive)
            return;
        _pluginPausesActive = want;
        _effects.SetTextAdvancePaused(want);
        _effects.SetYesAlreadyPaused(want);
    }

    private void ReleasePluginPauses()
    {
        if (!_pluginPausesActive)
            return;
        _pluginPausesActive = false;
        _effects.SetTextAdvancePaused(false);
        _effects.SetYesAlreadyPaused(false);
    }

    /// <summary>Called when leaving a cosmic zone (overlay auto close).</summary>
    public void NotifyLeftPlanet()
    {
        if (Config.Overlay.AutoOpen)
            OverlayVisibilityRequested?.Invoke(false);
    }

    /// <summary>Weather forecast upkeep (UI only).</summary>
    public void UpdateForecast(long nowUnix)
    {
        var territory = _game.TerritoryId;
        if (!MoonRegistry.IsCosmicTerritory(territory))
        {
            Forecast.Clear();
            return;
        }

        var current = _game.CurrentWeatherId;
        if (Forecast.NeedsRefresh(territory, current, nowUnix))
            Forecast.Refresh(territory, current, nowUnix, i => _game.WeatherAt(territory, i));
    }
}
