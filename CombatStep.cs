using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Utils;
using V = CounterStrikeSharp.API.Modules.Utils.Vector;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

namespace BotState;

internal static class CombatStep
{
    private static readonly TraceOptions Walk = new() { InteractsWith = Masks.PlayerSolid };
    private static readonly TraceOptions Floor = new() { InteractsWith = Masks.PlayerSolidBrushOnly };
    private static readonly TraceOptions Sight = new() { InteractsWith = Masks.SolidBrushOnly };
    private static V Point(Vector3 p) => new(p.X, p.Y, p.Z);
    private static readonly ConVar? Acceleration = ConVar.Find("sv_accelerate");
    private static readonly ConVar? Friction = ConVar.Find("sv_friction");
    private static readonly ConVar? StopSpeed = ConVar.Find("sv_stopspeed");

    internal static float Braking(CCSPlayerPawn pawn, CCSWeaponBaseVData data)
    {
        float max = data.MaxSpeed.Values[pawn.IsScoped ? 1 : 0];
        float surface = pawn.MovementServices?.As<CCSPlayer_MovementServices>().SurfaceFriction ?? 1;
        return ((Acceleration?.GetPrimitiveValue<float>() ?? 0) * max + (Friction?.GetPrimitiveValue<float>() ?? 0) * (StopSpeed?.GetPrimitiveValue<float>() ?? 0)) * surface;
    }

    // Short, level steps only. A clear horizontal sweep alone can end over a ledge.
    internal static bool Clear(CCSPlayerPawn pawn, Vector3 from, Vector3 to)
    {
        if (pawn.Collision is not { } hull || Math.Abs(from.Z - to.Z) > 8) return false;
        var start = Point(from + Vector3.UnitZ * 2);
        var end = Point(new(to.X, to.Y, from.Z + 2));
        var path = Trace.TraceHullShape(start, end, hull.Mins, hull.Maxs, pawn, Walk);
        if (path.IsAllSolid || path.Fraction != 1) return false;
        var floor = Trace.TraceHullShape(end, Point(new(to.X, to.Y, from.Z - 9)), hull.Mins, hull.Maxs, pawn, Floor);
        return !floor.IsAllSolid && floor.Fraction is > 0 and < 1 && floor.Normal.Z >= 0.7f;
    }

    internal static bool SightMatches(CCSPlayerPawn pawn, Vector3 eye, Vector3 threat, bool open)
    {
        var trace = Trace.TraceEndShape(Point(eye), Point(threat), pawn, Sight);
        return !trace.IsAllSolid && trace.Fraction is >= 0 and <= 1 && (trace.Fraction >= 0.999f) == open;
    }

    internal static bool FindCover(CCSPlayerPawn pawn, CombatPeekTrail trail, Vector3 from, Vector3 eyes, out Vector3 cover)
    {
        cover = default;
        if (!SightMatches(pawn, from + eyes, trail.LastSeen, true)) return false;
        for (int i = 0; trail.TrySample(i, out var previous); i++)
        {
            Vector2 delta = new(from.X - previous.X, from.Y - previous.Y);
            if (delta.LengthSquared() is < 144 or > 4096 || Math.Abs(from.Z - previous.Z) > 8) continue;
            Vector3 shoulder = previous + eyes + new Vector3(Vector2.Normalize(delta) * 8, 0);
            if (SightMatches(pawn, shoulder, trail.LastSeen, false)
                && SightMatches(pawn, previous + eyes, trail.LastSeen, false) && Clear(pawn, from, previous))
            {
                cover = previous;
                return true;
            }
        }
        return false;
    }

    // Remaining movement budget from the weapon's current firing mode and
    // native tracking error. No control of the trigger or shot direction.
    internal static float AllowedSpeed(CCSPlayerPawn pawn, CCSBot bot, CCSWeaponBase gun,
        CCSWeaponBaseVData data, float range)
    {
        int mode = pawn.IsScoped ? 1 : 0;
        float Read(CFiringModeFloat field) => field.Values[mode];
        float max = Read(data.MaxSpeed);
        float moving = Read(data.InaccuracyMove);
        float still = Read((pawn.Flags & (uint)PlayerFlags.FL_DUCKING) != 0 ? data.InaccuracyCrouch : data.InaccuracyStand)
            + Math.Max(0, gun.AccuracyPenalty) + Read(data.Spread);
        if (!(range > 0 && max > 0 && moving >= 0 && still >= 0)) return float.NaN;
        var view = pawn.V_angle;
        var aim = bot.AimGoal;
        float pitch = (view.X - aim.X) * MathF.PI / 180;
        float yaw = MathF.IEEERemainder(view.Y - aim.Y, 360) * MathF.PI / 180;
        float dot = MathF.Cos(pitch) + MathF.Cos(view.X * MathF.PI / 180) * MathF.Cos(aim.X * MathF.PI / 180) * (MathF.Cos(yaw) - 1);
        if (dot <= 0) return 0;
        float budget = 32 / range - MathF.Sqrt(MathF.Max(0, 1 - dot * dot)) / dot - still;
        if (budget < 0) return 0;
        return moving == 0 ? max : max * (0.34f + 0.66f * Math.Clamp(budget / moving, 0, 1));
    }
}
