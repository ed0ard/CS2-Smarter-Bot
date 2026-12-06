using System.Numerics;
using BotControllerApi;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Admin;
using Microsoft.Extensions.Logging;

namespace BotHearing;

public sealed class BotHearingPlugin : BasePlugin
{
    public override string ModuleName => "Bot Hearing";
    public override string ModuleVersion => "1.0.0";
    public override string ModuleAuthor => "unicbm";
    private static readonly PluginCapability<IBotControllerApi> Api = new("botcontroller:api");
    private NativeBotHearing? hearing;
    private NativeLook? look;
    private bool enabled = true;
    private string? failure;
    private int steps, shots, turned, stepTurns, declined, heardSteps, closeSteps, closeTurns, rearSteps, rearTurns;
    private Func<int, bool>? replayOwns;

    public override void OnAllPluginsLoaded(bool hotReload)
        => replayOwns = BotState.ReplayOwnership.Resolve();

    private readonly Dictionary<uint, float> lastStep = new();
    private void Reset() { cues.Clear(); lastStep.Clear(); }
    private sealed class Cue
    {
        internal uint Pawn, Source;
        internal Vector3 Point, Watch;
        internal float At, Expires, Cooldown, WatchUntil, InitialGap;
        internal bool Step, WatchStep, Close, WatchClose, WatchRear;
        internal float Distance, HoldUntil;
        internal uint HeldSource;
    }
    private readonly Dictionary<int, Cue> cues = new();

    public override void Load(bool hotReload)
    {
        try
        {
            var data = HearingData.Load(ModuleDirectory);
            look = new NativeLook(data);
            hearing = new NativeBotHearing(data, Receive, Fault);
            RegisterListener<Listeners.OnMapEnd>(Reset);
            RegisterEventHandler<EventPlayerFootstep>((e, _) => Footstep(e.Userid, 1100));
            RegisterEventHandler<EventPlayerSound>((e, _) =>
                e.Step && e.Radius > 0 ? Footstep(e.Userid, Math.Min(1100f, e.Radius)) : HookResult.Continue);
            RegisterListener<Listeners.OnTick>(Tick);
            RegisterEventHandler<EventRoundStart>((_, _) => { Reset(); return HookResult.Continue; });
            RegisterEventHandler<EventPlayerDeath>((e, _) =>
            {
                if (e.Userid is { IsValid: true } dead)
                {
                    cues.Remove(dead.Slot);
                    foreach (var c in cues.Values) if (c.Source == dead.PlayerPawn.Raw) c.Expires = 0;
                }
                return HookResult.Continue;
            });
        }
        catch (Exception e) { Fault(e); }
    }
    public override void Unload(bool hotReload) => hearing?.Dispose();
    private void Fault(Exception e)
    {
        failure = e.Message;
        Reset();
        Logger.LogError(e, "Hearing disabled, leaving perception to CS2");
    }

    [ConsoleCommand("css_bot_hearing", "on | off | status")]
    [RequiresPermissions("@css/root")]
    public void Command(CCSPlayerController? player, CommandInfo cmd)
    {
        string arg = cmd.ArgCount > 1 ? cmd.GetArg(1) : "status";
        if (arg is not ("status" or "on" or "off")) { cmd.ReplyToCommand("css_bot_hearing on|off|status"); return; }
        if (arg is "on" or "off") { enabled = arg == "on"; Reset(); }
        cmd.ReplyToCommand($"Bot Hearing {(enabled && failure == null ? "on" : "native")} heardSteps={heardSteps} close={closeSteps} closeTurns={closeTurns} rear={rearSteps} rearTurns={rearTurns} heardShots={hearing?.HeardShots} steps={steps} shots={shots} turned={turned} stepTurns={stepTurns} declined={declined} tree={hearing?.TreeEventsSkipped} {failure}");
    }
    private static bool Free(CCSPlayerPawn pawn, CCSBot bot, float now) =>
        !bot.IsEnemyVisible && !bot.IsAttacking && !bot.IsAimingAtEnemy && !bot.LookAtSpotAttack
        && !pawn.IsDefusing && !pawn.IsGrabbingHostage && pawn.BlindUntilTime <= now
        && !bot.IsOpeningDoor && !bot.EyeAnglesUnderPathFinderControl && bot.TossGrenadeTimer.Timestamp <= now
        && pawn.MoveType == MoveType_t.MOVETYPE_WALK && (bot.ButtonFlags & (2UL | 32)) == 0;

    private HookResult Footstep(CCSPlayerController? source, float radius)
    {
        if (!enabled || failure != null || source is not { IsValid:true, PawnIsAlive:true, IsHLTV:false, TeamNum:2 or 3 }
            || source.PlayerPawn.Value is not { IsValid:true, LifeState:0, AbsOrigin:{} origin } walker)
            return HookResult.Continue;
        try
        {
            float now = Server.CurrentTime;
            uint id = walker.EntityHandle.Raw;
            // Both game events can describe the same physical step.
            if (lastStep.TryGetValue(id, out float previous) && now - previous < 0.08f) return HookResult.Continue;
            lastStep[id] = now;
            Vector3 sound = (Vector3)origin;
            foreach (var player in Utilities.GetPlayers())
            {
                if (player is not { IsValid:true, IsBot:true, PawnIsAlive:true, IsHLTV:false, TeamNum:2 or 3,
                        ControllingBot:false, HasBeenControlledByPlayerThisRound:false } || player.TeamNum == source.TeamNum
                    || player.PlayerPawn.Value is not { IsValid:true, LifeState:0, Health:>0, AbsOrigin:{} ear, Bot:{} bot } pawn
                    || hearing!.UsesTree(bot) || replayOwns?.Invoke(player.Slot) == true) continue;
                float distance = Vector3.Distance(sound, (Vector3)ear);
                if (!(distance < radius)) continue;
                // Freeze a noisy estimate at event time. No live source lookup during the turn.
                float spread = distance * 0.16f;
                Vector3 point = sound + new Vector3((Random.Shared.NextSingle()*2-1)*spread,
                    (Random.Shared.NextSingle()*2-1)*spread, hearing.LookHeight);
                heardSteps++;
                Queue(player.Slot, pawn.EntityHandle.Raw, id, point, distance, true, now);
            }
        }
        catch (Exception ex) { Fault(ex); }
        return HookResult.Continue;
    }

    private void Receive(CCSPlayerPawn pawn, CCSBot bot, uint source, Vector3 point)
    {
        float now = Server.CurrentTime;
        if (!enabled || failure != null || !Free(pawn, bot, now)
            || bot.Controller is not { IsValid:true, IsBot:true, PawnIsAlive:true, IsHLTV:false,
                ControllingBot:false, HasBeenControlledByPlayerThisRound:false } player || replayOwns?.Invoke(player.Slot) == true) return;
        Queue(player.Slot, pawn.EntityHandle.Raw, source, point, float.PositiveInfinity, false, now);
    }

    private void Queue(int slot, uint pawn, uint source, Vector3 point, float distance, bool step, float now)
    {
        if (!cues.TryGetValue(slot, out var c) || c.Pawn != pawn)
            cues[slot] = c = new() { Pawn = pawn };
        bool close = step && distance <= 550;
        if (now < c.HoldUntil && (!close || (source != c.HeldSource && distance >= c.Distance * 0.75f))) return;
        if (!close && now < c.Cooldown && (!step || c.WatchStep || now + 0.6f < c.Cooldown)) return;
        bool pending = c.Expires > now;
        if (pending && (c.Close && !close || c.Step && !step ||
            (c.Source != source && c.Step && step && distance >= c.Distance))) return;
        float at = now + (close ? 0.07f : step ? 0.11f : 0.13f);
        c.At = pending ? Math.Min(at, c.At) : at;
        if (close && now < c.HoldUntil && source == c.HeldSource)
            c.At = Math.Max(c.At, c.Cooldown);
        c.Expires = now + (close ? 0.55f : 0.38f);
        c.Step = step;
        c.Close = close;
        c.Distance = distance;
        c.Source = source;
        c.Point = point;
    }

    private static float Gap(CCSBot bot, CCSPlayerPawn pawn, Vector3 point)
    {
        var eye = bot.EyePosition;
        float dx = point.X - eye.X, dy = point.Y - eye.Y;
        if (dx * dx + dy * dy < 24 * 24) return 0;
        return Math.Abs(MathF.IEEERemainder(MathF.Atan2(dy, dx) * (180 / MathF.PI) - pawn.V_angle.Y, 360));
    }

    private void Tick()
    {
        if (!enabled || failure != null || cues.Count == 0) return;
        try
        {
            float now = Server.CurrentTime;
            foreach (var (slot, c) in cues)
            {
                if (c.WatchUntil <= now && (c.Expires <= now || now < c.At)) continue;
                var player = Utilities.GetPlayerFromSlot(slot);
                if (player is not { IsValid: true, IsBot: true, IsHLTV: false, PawnIsAlive: true, ControllingBot: false,
                    HasBeenControlledByPlayerThisRound: false, TeamNum: 2 or 3 }
                    || player.PlayerPawn.Raw != c.Pawn || player.PlayerPawn.Value is not { IsValid: true, LifeState: 0, Health: > 0, Bot: { } bot } pawn
                    || hearing!.UsesTree(bot))
                { c.Expires = c.WatchUntil = 0; continue; }
                if (c.WatchUntil > now && Gap(bot, pawn, c.Watch) <= Math.Min(18, c.InitialGap * 0.5f))
                {
                    turned++;
                    if (c.WatchStep) stepTurns++;
                    if (c.WatchClose) closeTurns++;
                    if (c.WatchRear) rearTurns++;
                    c.WatchUntil = 0;
                }
                if (!Free(pawn, bot, now))
                {
                    if (!c.Close || bot.IsEnemyVisible || bot.IsAttacking || bot.IsAimingAtEnemy || pawn.IsDefusing || pawn.BlindUntilTime > now)
                        c.Expires = 0;

                    continue;
                }
                if (c.Expires <= now || now < c.At) continue;
                c.Expires = 0;
                var api = Api.Get();
                if (api == null || api.IsLocked(slot, LockKind.All) || api.IsLocked(slot, LockKind.Aim) || api.IsReplaying(slot) || replayOwns?.Invoke(slot) == true) continue;
                float gap = Gap(bot, pawn, c.Point);
                if (!(gap >= 15)) continue;
                if (!look!.Request(bot, c.Point, c.Close)) { declined++; continue; }
                if (c.Step) steps++; else shots++;
                c.Cooldown = now + (c.Close ? 0.30f : c.Step ? 0.60f : 0.85f);
                c.WatchClose = c.Close;
                c.WatchRear = c.Close && gap > 100;
                if (c.Close)
                {
                    closeSteps++;
                    if (c.WatchRear) rearSteps++;
                    c.HoldUntil = now + 0.78f;
                    c.HeldSource = c.Source;
                }
                c.Watch = c.Point;
                c.WatchStep = c.Step;
                c.InitialGap = gap;
                c.WatchUntil = now + (c.Close ? 0.78f : 0.58f);
            }
        }
        catch (Exception e) { Fault(e); }
    }
}
