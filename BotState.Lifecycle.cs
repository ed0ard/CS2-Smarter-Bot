using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Utils;
using System;

namespace BotState;

public partial class BotState
{
    private bool _isFreezeTime = false;
    private CsTeam? _eliminatedTeam;
    //---------------------------------------------------------------------------------------
    // Registers game events and the per-tick bot behavior listener
    public override void Load(bool hotReload)
    {
        InstallDefuseBombHook();
        InstallBotBlindHook();
        InitializeFovPatches();
        LoadCustomFov();
        RegisterListener<Listeners.OnMapEnd>(ClearFovObservers);
        RegisterEventHandler<EventRoundStart>(OnRoundStart);
        RegisterEventHandler<EventPlayerHurt>(OnPlayerHurt);
        RegisterEventHandler<EventPlayerSpawn>(OnPlayerSpawn);
        RegisterEventHandler<EventRoundFreezeEnd>(OnRoundFreezeEnd);
        RegisterEventHandler<EventPlayerBlind>(OnPlayerBlind);
        RegisterEventHandler<EventBombPlanted>(OnBombPlanted);
        RegisterEventHandler<EventBombBegindefuse>(OnBombBeginDefuse);
        RegisterEventHandler<EventBombAbortdefuse>(OnBombAbortDefuse);
        RegisterEventHandler<EventBombDefused>(OnBombDefused);
        RegisterEventHandler<EventBombExploded>(OnBombExploded);
        RegisterEventHandler<EventDoorOpen>(OnDoorOpen);
        RegisterEventHandler<EventDoorClose>(OnDoorClose);
        RegisterEventHandler<EventWeaponFire>(OnWeaponFire);
        RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);
        RegisterListener<Listeners.OnEntityCreated>(InvalidateFlashEntities);
        RegisterListener<Listeners.OnEntitySpawned>(InvalidateFlashEntities);
        RegisterListener<Listeners.OnEntityDeleted>(InvalidateFlashEntities);
        RegisterListener<Listeners.OnMapStart>(_ => ClearFlashEntities());
        RegisterListener<Listeners.OnMapEnd>(ClearFlashEntities);
        RegisterListener<Listeners.OnTick>(OnTick);
        // Prevent bots from holding their knives when there're enemies alive
        _gunReequipTimer = AddTimer(
            1.0f,
            ReequipGunForActiveBots,
            CounterStrikeSharp.API.Modules.Timers.TimerFlags.REPEAT);
        StartRushAntennaPublisher();
    }

    public override void OnAllPluginsLoaded(bool hotReload)
    {
        _scratchEye = new Vector();
        if (GetBotController() == null)
            Console.WriteLine("[Smarter-Bot] BotController API not available");
    }

    // Restores plugin-owned state before the plugin unloads
    public override void Unload(bool hotReload)
    {
        _activeDifficulty = null;
        _customFov?.Dispose(); _customFov = null;
        ClearFovObservers();
        ClearFlashEntities();
        CancelAllFakeDefuseSuppressions();
        UninstallBotBlindHook();
        UninstallDefuseBombHook();
        RestoreAllFovPatches();
        ReleaseKnifeLocks();
        ClearReveals();
        _defuseRevealTimer?.Kill();
        _gunReequipTimer?.Kill();
        StopRushAntennaPublisher();
    }
    //---------------------------------------------------------------------------------------
    // Applies initial Bot state on the frame following spawn.
    public HookResult OnPlayerSpawn(EventPlayerSpawn @event, GameEventInfo info)
    {
        var player = @event.Userid;
        if (player == null || !player.IsValid || player.IsHLTV)
            return HookResult.Continue;

        // A plugin can respawn either a human or a bot without enabling the respawn cvars.
        if (_eliminatedTeam == player.Team)
        {
            _eliminatedTeam = null;
            ReleaseKnifeLocks();
        }
        if (!player.IsBot) return HookResult.Continue;

        QueueDifficulty(player);
        Server.NextFrame(() =>
        {
            if (!player.IsValid) return;
            ApplyBotState(player);
        });

        return HookResult.Continue;
    }

    // Reapplies initial Bot state when the freeze period ends.
    [GameEventHandler]
    public HookResult OnRoundFreezeEnd(EventRoundFreezeEnd @event, GameEventInfo info)
    {
        _isFreezeTime = false;
        foreach (var player in Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller"))
        {
            if (!player.IsValid || !player.IsBot) continue;
            ApplyBotState(player);
        }
        return HookResult.Continue;
    }
    //---------------------------------------------------------------------------------------
    // Clears per-round state and releases elimination knife locks
    private HookResult OnRoundStart(EventRoundStart @event, GameEventInfo info)
    {
        ClearFovObservers();
        ReleaseKnifeLocks();
        StopDefuseReveal();
        ClearReveals();
        _eliminatedTeam = null;
        _isFreezeTime = true;

        ResetMovementRoundState();
        ResetCombatRoundState();
        ResetWeaponsRoundState();
        ResetBombRoundState();
        ResetFlashbangRoundState();
        StartDifficultyRound();
        return HookResult.Continue;
    }

    private HookResult OnPlayerDeath(EventPlayerDeath @event, GameEventInfo info)
    {
        if (IsDeathmatch())
            return HookResult.Continue;

        if (GetBotController() is not { } botController)
            return HookResult.Continue;

        var victim = @event.Userid;
        if (victim == null || !victim.IsValid)
            return HookResult.Continue;

        CsTeam victimTeam = victim.Team;
        if (victimTeam != CsTeam.Terrorist &&
            victimTeam != CsTeam.CounterTerrorist)
            return HookResult.Continue;

        if (!TryHandleElimination(botController, victim.Slot, victimTeam))
            MaybeInspectOnKill(@event.Attacker);

        return HookResult.Continue;
    }

    private bool TryHandleElimination(object botController, int victimSlot, CsTeam victimTeam)
    {
        if (_eliminatedTeam != null) return false;
        var respawn = ConVar.Find(victimTeam == CsTeam.Terrorist ? "mp_respawn_on_death_t" : "mp_respawn_on_death_ct");
        if (respawn?.GetPrimitiveValue<bool>() != false) return false;

        List<CCSPlayerController>? bots = null;
        foreach (var player in GetConnectedPlayers())
        {
            // The victim can still report alive during player_death.
            if (player.Slot == victimSlot || player.IsHLTV || !player.PawnIsAlive) continue;
            var team = player.Team;
            if (team == victimTeam) return false;
            if (team is CsTeam.Terrorist or CsTeam.CounterTerrorist && player.IsBot && !player.HasBeenControlledByPlayerThisRound)
                (bots ??= []).Add(player);
        }
        if (bots == null) return false;

        var rules = Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;
        if (rules?.WarmupPeriod != false) return false;

        _eliminatedTeam = victimTeam;
        LockBotsToKnife(botController, bots);
        if (_pendingDefuseRestore.Count > 0 && _defuseBombFunction != null)
            RestoreDefuseAfterElimination(bots);
        return true;
    }

    // Excludes deathmatch from team-elimination behavior.
    private static bool IsDeathmatch()
    {
        var gameType = ConVar.Find("game_type");
        var gameMode = ConVar.Find("game_mode");
        return gameType?.GetPrimitiveValue<int>() == 1
            && gameMode?.GetPrimitiveValue<int>() == 2;
    }
}
