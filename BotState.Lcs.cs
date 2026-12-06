using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using Microsoft.Extensions.Logging;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

namespace BotState;

public partial class BotState
{
    private enum Step { Acquire, Swing, Brake, Hold, Return, Peek }

    private sealed class Contact
    {
        internal readonly CombatPeekTrail Trail = new();
        internal uint Pawn, Weapon;
        internal long Movement, Duck;
        internal Step Phase;
        internal Vector2 Direction;
        internal Vector3 Exposed, Destination;
        internal float Until, DuckAt, LastShot;
        internal bool Returned;
        internal int CheckAt;
    }

    private readonly Dictionary<int, Contact> _contacts = new();
    private bool _lcsEnabled = true, _lcsRoundOver;
    private int _swings, _brakes, _holds, _returns, _peeks, _ducks, _failures;

    [ConsoleCommand("css_bot_lcs", "css_bot_lcs on | off | status")]
    [RequiresPermissions("@css/root")]
    public void OnLcsCommand(CCSPlayerController? caller, CommandInfo cmd)
    {
        switch (cmd.ArgCount > 1 ? cmd.GetArg(1).ToLowerInvariant() : "status")
        {
            case "off": _lcsEnabled = false; ResetAllLcs(); break;
            case "on": _lcsEnabled = true; break;
            case "status": break;
            default: cmd.ReplyToCommand("css_bot_lcs on | off | status"); return;
        }
        int active = _contacts.Values.Count(c => c.Movement > 0);
        cmd.ReplyToCommand($"LCS {(_lcsEnabled && _botController != null ? "on" : "native")} active={active} " +
            $"swing={_swings} brake={_brakes} hold={_holds} return={_returns} peek={_peeks} duck={_ducks} failed={_failures}");
    }

    private void ReleaseLcs(int slot, Contact c)
    {
        if (c.Movement > 0) BotControllerBridge.ReleaseMove(_botController!, slot, c.Movement);
        if (c.Duck > 0) BotControllerBridge.ReleaseDuck(_botController!, slot, c.Duck);
        c.Movement = c.Duck = 0;
        c.Phase = Step.Acquire;
        c.Trail.EndContact();
    }

    private void ResetLcs(int slot)
    {
        if (_contacts.Remove(slot, out var c)) ReleaseLcs(slot, c);
    }

    private void ResetAllLcs()
    {
        foreach (var (slot, c) in _contacts) ReleaseLcs(slot, c);
        _contacts.Clear();
    }

    private bool RecordLcsShot(int slot, CCSPlayerPawn pawn, CCSBot bot)
    {
        if (!_contacts.TryGetValue(slot, out var c) || c.Movement <= 0 || c.Pawn != pawn.EntityHandle.Raw
            || c.Weapon != pawn.WeaponServices?.ActiveWeapon.Raw || c.Trail.Target != bot.Enemy.Raw) return false;
        c.Trail.Shot();
        c.LastShot = Server.CurrentTime;
        return true;
    }

    private void UpdateLcs(CCSPlayerController player, CCSPlayerPawn pawn, CCSBot bot, float now, bool allowed)
    {
        int slot = player.Slot;
        try
        {
            if (!_lcsEnabled || _botController == null || _isFreezeTime || _lcsRoundOver || !allowed
                || !player.PawnIsAlive || player.IsHLTV || player.TeamNum is not (2 or 3)
                || pawn.LifeState != 0 || pawn.Health <= 0 || pawn.IsDefusing || pawn.IsGrabbingHostage
                || pawn.MoveType != MoveType_t.MOVETYPE_WALK || !pawn.GroundEntity.IsValid
                || bot.IsOpeningDoor || bot.IsStuck || bot.IsWaitingBehindFriend
                || bot.IsFriendInTheWay || bot.EyeAnglesUnderPathFinderControl || bot.TossGrenadeTimer.Timestamp > now
                || (bot.ButtonFlags & (2UL | 32)) != 0 || pawn.AbsOrigin is not { } origin
                || pawn.WeaponServices?.ActiveWeapon.Value is not { IsValid: true, Clip1: > 0 } weapon
                || weapon.DesignerName == "weapon_awp" || weapon.As<CCSWeaponBase>() is not { InReload: false, VData: { } data } gun
                || data.WeaponType is < CSWeaponType.WEAPONTYPE_PISTOL or > CSWeaponType.WEAPONTYPE_MACHINEGUN)
            {
                ResetLcs(slot);
                return;
            }

            if (!_contacts.TryGetValue(slot, out var c)) _contacts.Add(slot, c = new());
            Vector3 from = new(origin.X, origin.Y, origin.Z);
            int tick = Server.TickCount;
            if (c.Pawn != pawn.EntityHandle.Raw || c.Weapon != weapon.EntityHandle.Raw)
            {
                ReleaseLcs(slot, c);
                c.Trail.Reset();
                c.Pawn = pawn.EntityHandle.Raw;
                c.Weapon = weapon.EntityHandle.Raw;
            }
            c.Trail.Record(tick, from);
            if (c.Trail.Target == 0 && c.Movement > 0) ReleaseLcs(slot, c);
            if (!TryCombatInput(slot, c, pawn, bot, gun, data, tick, now, from, out var input))
            {
                ReleaseLcs(slot, c);
                return;
            }

            var (sin, cos) = MathF.SinCos(pawn.V_angle.Y * MathF.PI / 180);
            long token = BotControllerBridge.Move(_botController, slot, c.Movement,
                input.X * cos + input.Y * sin, -input.X * sin + input.Y * cos);
            if (token <= 0)
            {
                _failures++;
                ResetLcs(slot);
                return;
            }
            c.Movement = token;
            switch (c.Phase)
            {
                case Step.Swing: _swings++; break;
                case Step.Brake: _brakes++; break;
                case Step.Hold: _holds++; break;
                case Step.Return: _returns++; break;
                case Step.Peek: _peeks++; break;
            }
            if (c.Phase == Step.Hold && c.Trail.Fired && now >= c.DuckAt && c.Duck == 0)
            {
                c.Duck = BotControllerBridge.InjectUsercmd(_botController, slot, (ulong)PlayerButtons.Duck, 250);
                if (c.Duck > 0) _ducks++; else _failures++;
            }
        }
        catch (Exception ex)
        {
            _failures++;
            _lcsEnabled = false;
            ResetAllLcs();
            Logger.LogError(ex, "LCS stopped. Native movement is active.");
        }
    }

    private bool TryCombatInput(int slot, Contact c, CCSPlayerPawn pawn, CCSBot bot, CCSWeaponBase gun, CCSWeaponBaseVData data,
        int tick, float now, Vector3 from, out Vector2 input)
    {
        input = default;
        var trail = c.Trail;
        bool visible = bot.IsEnemyVisible && bot.Enemy.Value is { IsValid: true, Health: > 0, LifeState: 0 };
        if (!visible && c.Phase is not (Step.Return or Step.Peek)) return false;
        if (c.Phase is Step.Return or Step.Peek && (bot.Enemy.IsValid && bot.Enemy.Raw != trail.Target
            || tick - trail.LastSightTick > 32 || now >= c.Until)) return false;

        var v = pawn.AbsVelocity;
        Vector2 velocity = new(v.X, v.Y);
        float speed = velocity.Length();
        float braking = CombatStep.Braking(pawn, data);
        if (!float.IsFinite(speed) || !float.IsFinite(braking) || braking <= 0) return false;
        // One command is already in flight. Near zero another full opposite
        // press reverses the pawn, so release and let friction finish the stop.
        float release = 1.5f * Server.TickInterval * braking;
        var off = pawn.ViewOffset;
        Vector3 eyes = new(off.X, off.Y, off.Z);
        if (visible)
        {
            var spot = bot.TargetSpotPredicted;
            Vector3 threat = new(spot.X, spot.Y, spot.Z);
            if (!float.IsFinite(threat.LengthSquared()) || threat == default) return false;
            if (trail.Target != bot.Enemy.Raw)
            {
                if (!bot.IsAimingAtEnemy && !bot.IsAttacking) return false;
                ReleaseLcs(slot, c);
                c.Returned = false;
                c.LastShot = 0;
                c.DuckAt = data.WeaponType == CSWeaponType.WEAPONTYPE_RIFLE && _random.NextDouble() < CombatTiming.CrouchEpisodeChance
                    ? now + CombatTiming.GetCrouchStartDelay(_random.NextDouble()) : float.PositiveInfinity;
                var sight = new Vector2(threat.X - from.X, threat.Y - from.Y);
                if (speed > 10 && sight.LengthSquared() > 1)
                {
                    var left = Vector2.Normalize(new(-sight.Y, sight.X));
                    if (Math.Abs(Vector2.Dot(velocity, left)) >= speed * CombatTiming.MinimumLateralShare)
                    {
                        c.Phase = Step.Swing;
                        c.Direction = velocity / speed;
                        c.Until = now + CombatTiming.SampleCarrySeconds(_random.NextDouble());
                        c.CheckAt = tick;
                    }
                }
            }
            trail.See(bot.Enemy.Raw, threat, tick);
        }

        if (c.Phase == Step.Swing && now < c.Until && !trail.Fired)
        {
            if (tick >= c.CheckAt)
            {
                float distance = Math.Clamp(speed * CombatTiming.ProjectionSeconds, 8, CombatTiming.MaximumProjectionDistance);
                var projected = from + new Vector3(c.Direction * distance, 0);
                if (!CombatStep.Clear(pawn, from, projected) || !CombatStep.SightMatches(pawn, projected + eyes, trail.LastSeen, true))
                    c.Phase = Step.Acquire;
                c.CheckAt = tick + 4;
            }
            if (c.Phase == Step.Swing) { input = c.Direction; return true; }
        }

        // A real break in fire can reopen a previously traversed, sheltered angle.
        if (trail.Fired && !c.Returned && now - c.LastShot > 0.16f && (bot.IsAttacking || bot.IsAimingAtEnemy))
        {
            c.Returned = true;
            if (CombatStep.FindCover(pawn, trail, from, eyes, out var cover))
            {
                c.Exposed = from;
                c.Destination = cover;
                c.Until = now + 0.65f;
                c.Phase = Step.Return;
                c.CheckAt = tick + 4;
            }
        }
        if (c.Phase is Step.Return or Step.Peek)
        {
            if (c.Phase == Step.Peek && visible) c.Phase = Step.Acquire;
            else
            {
                if (tick >= c.CheckAt)
                {
                    if (!CombatStep.Clear(pawn, from, c.Destination)) return false;
                    c.CheckAt = tick + 4;
                }
                Vector2 delta = new(c.Destination.X - from.X, c.Destination.Y - from.Y);
                float distance = delta.Length();
                if (distance < 7 && speed < 20)
                {
                    if (c.Phase != Step.Return || !CombatStep.SightMatches(pawn, from + eyes, trail.LastSeen, false)
                        || !CombatStep.SightMatches(pawn, c.Exposed + eyes, trail.LastSeen, true)
                        || !CombatStep.Clear(pawn, from, c.Exposed)) return false;
                    if (visible) return true;
                    c.Phase = Step.Peek;
                    c.Destination = c.Exposed;
                    c.Until = now + 0.35f;
                    return true;
                }
                Vector2 direction = distance > 0 ? delta / distance : default;
                float approach = Math.Max(0, Vector2.Dot(velocity, direction));
                float stopDistance = approach * (1.5f * Server.TickInterval + approach / (2 * braking));
                input = distance < 7 || stopDistance >= distance - 2
                    ? (speed > release ? -velocity / speed : default) : direction;
                return true;
            }
        }

        if (!bot.IsAttacking && !bot.IsAimingAtEnemy) return false;
        float limit = CombatStep.AllowedSpeed(pawn, bot, gun, data, Vector3.Distance(from + eyes, trail.LastSeen));
        if (!float.IsFinite(limit)) return false;
        c.Phase = speed > limit + 1 && speed > release ? Step.Brake : Step.Hold;
        if (c.Phase == Step.Brake) input = -velocity / speed;
        return true;
    }
}
