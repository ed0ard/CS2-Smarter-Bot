using System.Net;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BotControllerApi;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using Microsoft.Extensions.Logging;

namespace BotView;

[MinimumApiVersion(380)]
public sealed class BotViewPlugin : BasePlugin
{
    public override string ModuleName => "Bot View";
    public override string ModuleAuthor => "unicbm";
    public override string ModuleVersion => "1.0.0";
    public override string ModuleDescription => "Optional turn and recoil response for native bot look requests";

    private static readonly PluginCapability<IBotControllerApi> Controller = new("botcontroller:api");
    private readonly Dictionary<int, ViewMotor> motors = new();
    private Settings settings = new();
    private string ConfigFile => Path.Combine(ModuleDirectory, "bot-view.json");
    private NativeView? native;
    private string? failure;
    private nint pending;
    private CCSPlayerPawn? applied;
    private Vector2 expected;
    private int travel, combat, recoil, confirmed, mismatches, invalid, otherGoal, uncertainPunch, limited;
    private bool Active => settings.Enabled && native != null && failure == null;

    public override void Load(bool hotReload)
    {
        RegisterListener<Listeners.OnMapStart>(_ => Clear());
        RegisterEventHandler<EventRoundStart>((_, _) => { Clear(); return HookResult.Continue; });
    }

    private Func<int, bool>? replayOwns;

    public override void OnAllPluginsLoaded(bool hotReload)
    {
        replayOwns = BotState.ReplayOwnership.Resolve();
        Reload();
    }

    public override void Unload(bool hotReload)
    {
        Clear();
        native?.Dispose();
        native = null;
    }

    private void Clear()
    {
        motors.Clear();
        pending = 0;
        applied = null;
        mismatches = 0;
    }

    private void Fail(Exception ex)
    {
        failure = ex.Message;
        Clear();
        Logger.LogError(ex, "Bot View stopped. Native view is active.");
    }

    private void Reload()
    {
        try { Apply(Settings.Read(ConfigFile)); }
        catch (Exception ex) { Fail(ex); }
    }

    private void Apply(Settings next)
    {
        Clear();
        failure = null;
        settings = next;
        if (!next.Enabled)
        {
            native?.Dispose();
            native = null;
            return;
        }
        try
        {
            if (Controller.Get() == null) throw new InvalidOperationException("BotController is unavailable");
            native ??= new NativeView(ModuleDirectory, BeforeLook, AfterLook, BeforeSet);
        }
        catch (Exception ex) { Fail(ex); }
    }

    [ConsoleCommand("css_bot_view", "on | off | status | list | set <setting> <value> | reload | save")]
    public void Command(CCSPlayerController? caller, CommandInfo cmd)
    {
        if (caller != null && !IsHost(caller) && !AdminManager.PlayerHasPermissions(caller, "@css/root"))
        {
            cmd.ReplyToCommand("Server admin only.");
            return;
        }
        try
        {
            switch (cmd.ArgCount > 1 ? cmd.GetArg(1).ToLowerInvariant() : "status")
            {
                case "on": Apply(settings with { Enabled = true }); break;
                case "off": Apply(settings with { Enabled = false }); break;
                case "set" when cmd.ArgCount == 4: Apply(settings.Change(cmd.GetArg(2), cmd.GetArg(3))); break;
                case "list": cmd.ReplyToCommand(JsonSerializer.Serialize(settings, Settings.Json)); return;
                case "reload": Reload(); break;
                case "save" when failure == null: settings.Save(ConfigFile); cmd.ReplyToCommand("Saved bot-view.json"); break;
                case "save": cmd.ReplyToCommand("Resolve the error before saving. " + failure); return;
                case "status": break;
                default: cmd.ReplyToCommand("css_bot_view on|off|status|list|set <setting> <value>|reload|save"); return;
            }
            cmd.ReplyToCommand($"Bot View {(Active ? "on" : "native")} requested={settings.Enabled} " +
                $"travel={travel} combat={combat} recoil={recoil} confirmed={confirmed} " +
                $"invalid={invalid} otherGoal={otherGoal} uncertainPunch={uncertainPunch} limited={limited} {failure}");
        }
        catch (Exception ex) { cmd.ReplyToCommand(ex.Message); }
    }

    private static bool IsHost(CCSPlayerController player)
    {
        string? address = player.IpAddress;
        return address is "loopback" or "loopback:0" or "loopback:1"
            || IPAddress.TryParse(address, out var ip) && IPAddress.IsLoopback(ip)
            || address != null && IPEndPoint.TryParse(address, out var ep) && IPAddress.IsLoopback(ep.Address);
    }

    // Scope the setter to the one nested call for this bot. Never suppress an engine call.
    private HookResult BeforeLook(DynamicHook hook)
    {
        try { pending = Active ? hook.GetParam<nint>(0) : 0; }
        catch (Exception ex) { Fail(ex); }
        return HookResult.Continue;
    }

    private HookResult BeforeSet(DynamicHook hook)
    {
        try
        {
            if (pending != 0 && Active)
            {
                var bot = new CCSBot(pending);
                if (bot.Player is { IsValid: true } pawn && pawn.Handle == hook.GetParam<nint>(0))
                {
                    pending = 0;
                    Update(bot, pawn, hook.GetParam<nint>(1));
                }
            }
        }
        catch (Exception ex) { Fail(ex); }
        return HookResult.Continue;
    }

    private HookResult AfterLook(DynamicHook hook)
    {
        pending = 0;
        try
        {
            if (applied is { } pawn)
            {
                applied = null;
                if (pawn.IsValid && ViewMotor.Delta(Angles(pawn), expected).LengthSquared() < 0.01f)
                {
                    confirmed++;
                    mismatches = 0;
                }
                else if (++mismatches >= 3) Fail(new InvalidOperationException("Engine did not accept the view output"));
            }
        }
        catch (Exception ex) { Fail(ex); }
        return HookResult.Continue;
    }

    private static Vector2 Angles(CCSPlayerPawn pawn) => new(pawn.V_angle.X, pawn.V_angle.Y);

    private void Update(CCSBot bot, CCSPlayerPawn pawn, nint destination)
    {
        if (destination == 0 || pawn.Bot?.Handle != bot.Handle || pawn.LifeState != 0 || pawn.Health <= 0
            || bot.Controller is not { IsValid: true, IsBot: true, IsHLTV: false, PawnIsAlive: true,
                ControllingBot: false, HasBeenControlledByPlayerThisRound: false, TeamNum: 2 or 3 } player
            || player.PlayerPawn.Value?.Handle != pawn.Handle || pawn.IsDefusing || pawn.IsGrabbingHostage
            || pawn.MoveType == MoveType_t.MOVETYPE_LADDER || bot.EyeAnglesUnderPathFinderControl
            || native!.Traversing(bot.Handle) || bot.IsSleeping || pawn.BlindUntilTime > Server.CurrentTime
            || bot.TossGrenadeTimer.Timestamp > Server.CurrentTime) return;
        bool fighting = bot.IsAimingAtEnemy;
        if (fighting ? !settings.CombatEnabled || !bot.Enemy.IsValid
            : !settings.TravelEnabled || bot.IsAttacking || bot.IsEnemyVisible) return;
        int slot = player.Slot;
        var owner = Controller.Get();
        if (owner == null || replayOwns?.Invoke(slot) == true || owner.IsReplaying(slot) || owner.IsLocked(slot, LockKind.All) || owner.IsLocked(slot, LockKind.Aim))
            return;

        Vector2 goal = new(MathF.IEEERemainder(bot.LookPitch, 360), MathF.IEEERemainder(bot.LookYaw, 360));
        var actual = Angles(pawn);
        var original = Marshal.PtrToStructure<Vector2>(destination);
        if (!Valid(goal) || !Valid(actual) || !Valid(original)) { invalid++; return; }
        Vector2 nativeOffset = default, punch = default;
        if (fighting && settings.RecoilEnabled)
        {
            var aim = bot.AimGoal;
            if (!(ViewMotor.Delta(new(aim.X, aim.Y), goal).LengthSquared() < 0.01f)) { otherGoal++; return; }
            if (!TryRecoil(bot, pawn, goal, out nativeOffset, out punch)) { uncertainPunch++; return; }
            goal += nativeOffset;
        }

        var weapon = pawn.WeaponServices?.ActiveWeapon.Value;
        if (weapon is not { IsValid: true } || weapon.As<CCSWeaponBase>().VData is not { } data) return;
        int family = data.WeaponType switch
        {
            CSWeaponType.WEAPONTYPE_PISTOL => 1,
            CSWeaponType.WEAPONTYPE_SNIPER_RIFLE => 2,
            CSWeaponType.WEAPONTYPE_GRENADE or CSWeaponType.WEAPONTYPE_C4 => -1,
            _ => 0
        };
        if (family < 0) return;
        var velocity = pawn.AbsVelocity;
        var (sin, cos) = MathF.SinCos(actual.Y * MathF.PI / 180);
        Vector2 movement = new(velocity.X * cos + velocity.Y * sin, -velocity.X * sin + velocity.Y * cos);
        if (!motors.TryGetValue(slot, out var motor)) motors.Add(slot, motor = new());
        motor.Advance(settings, Server.TickCount, Server.TickInterval, pawn.EntityHandle.Raw,
            fighting ? bot.Enemy.Raw : 0, actual, goal, family, movement, nativeOffset, punch);
        var output = motor.Output;
        if (!Valid(output) || ViewMotor.Delta(output, original).Length() > settings.MaxOverrideDegrees)
        {
            motors.Remove(slot);
            limited++;
            return;
        }

        // Only pitch/yaw of UpdateLookAngles' temporary argument. Preserve roll,
        // native spring state, aim goal, target selection and attack scheduling.
        Marshal.StructureToPtr(output, destination, false);
        applied = pawn;
        expected = output;
        if (fighting) combat++; else travel++;
        if (punch.LengthSquared() > 0.0001f) recoil++;
    }

    private static bool Valid(Vector2 angle) => Math.Abs(angle.X) <= 90 && Math.Abs(angle.Y) <= 720;

    private bool TryRecoil(CCSBot bot, CCSPlayerPawn pawn, Vector2 goal, out Vector2 offset, out Vector2 punch)
    {
        offset = punch = default;
        if (pawn.AimPunchServices == null) return false;

        // Upkeep already subtracted part of the punch. Recover that exact amount
        // from the bot's own prediction and error before applying a single response.
        var point = bot.TargetSpotPredicted;
        var eye = bot.EyePosition;
        float x = point.X - eye.X, y = point.Y - eye.Y, z = point.Z - eye.Z;
        if (x * x + y * y < 0.001f) return false;
        var error = bot.AimError;
        Vector2 raw = new(MathF.Atan2(-z, MathF.Sqrt(x * x + y * y)), MathF.Atan2(y, x));
        offset = ViewMotor.Delta(raw * (180 / MathF.PI) + new Vector2(error.X, error.Y), goal);
        var effective = native!.Punch(pawn.Handle);
        // Skill can scale the native correction above or below one. Only
        // remove an offset consistent with the observed punch direction.
        if (!(effective.LengthSquared() <= 900 && offset.LengthSquared() <= 900)) return false;
        float weight = Math.Clamp(Vector2.Dot(offset, effective) / Math.Max(1e-6f, effective.LengthSquared()), 0, 1.8f);
        if (!(Vector2.DistanceSquared(offset, weight * effective) < 0.01f)) return false;
        punch = Vector2.Lerp(offset, effective, settings.RecoilBlend) * settings.RecoilScale;
        return true;
    }
}
