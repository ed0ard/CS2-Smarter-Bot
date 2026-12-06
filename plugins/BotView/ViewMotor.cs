using System.Numerics;
using System.Text.Json;

namespace BotView;

internal sealed class ViewMotor
{
    private readonly record struct Turn(int Family, float Amplitude, float PitchFraction, float Forward, float Left, float Seconds);
    private static readonly Turn[][] Turns = LoadTurns();

    private static Turn[][] LoadTurns()
    {
        using var input = typeof(ViewMotor).Assembly.GetManifestResourceStream("BotView.turns.json")!;
        var turns = JsonSerializer.Deserialize<Turn[]>(input, Settings.Json)!;
        return Enumerable.Range(0, 3).Select(f => turns.Where(t => t.Family == f)
            .Select(t => t with { Amplitude = MathF.Log(1 + t.Amplitude) }).ToArray()).ToArray();
    }

    // Match the timing of a measured turn without replaying a player's input.
    private static float Duration(Vector2 gap, int family, Vector2 movement)
    {
        float amplitude = gap.Length();
        float pitch = Math.Abs(gap.X) / Math.Max(0.001f, amplitude);
        float log = MathF.Log(1 + amplitude);
        Span<(float score, float time)> best = stackalloc (float, float)[8];
        best.Fill((float.PositiveInfinity, 0));
        foreach (var t in Turns[family])
        {
            float a = (log - t.Amplitude) / 1.0731659f;
            float p = (pitch - t.PitchFraction) / 0.2857382f;
            float v = Vector2.DistanceSquared(movement, new(t.Forward, t.Left)) / (250 * 250 * 0.2836932f * 0.2836932f);
            float score = a * a + p * p + v;
            if (score >= best[^1].score) continue;
            int i = best.Length - 1;
            for (; i > 0 && score < best[i - 1].score; i--) best[i] = best[i - 1];
            best[i] = (score, t.Seconds);
        }
        float total = 0, first = best[0].score;
        foreach (ref var b in best)
        {
            b.score = MathF.Exp(-0.5f * (b.score - first));
            total += b.score;
        }
        float roll = Random.Shared.NextSingle() * total;
        foreach (var b in best)
            if ((roll -= b.score) <= 0) return b.time;
        return best[^1].time;
    }

    private Vector2 start, initial, previous, pursuit, speed, targetSpeed, offset, recoilSpeed;
    private float elapsed, duration;
    private uint pawn, enemy;
    private int tick = -1;
    internal Vector2 Output { get; private set; }

    internal static Vector2 Delta(Vector2 a, Vector2 b) => new(a.X - b.X, MathF.IEEERemainder(a.Y - b.Y, 360));
    private static Vector2 Limit(Vector2 v, float max) => v.LengthSquared() > max * max ? Vector2.Normalize(v) * max : v;

    internal void Advance(Settings s, int now, float dt, uint id, uint target, Vector2 actual, Vector2 goal,
        int family, Vector2 movement, Vector2 nativeOffset, Vector2 punch)
    {
        bool changed = enemy != target;
        bool sync = id != pawn || now != tick + 1 || (target == 0) != (enemy == 0)
            || Delta(actual, Output).LengthSquared() > 1;
        tick = now;
        pawn = id;
        enemy = target;
        if (sync)
        {
            offset = nativeOffset;
            speed = recoilSpeed = default;
        }
        Vector2 angle = actual + offset;
        Vector2 gap = Delta(goal, angle);
        float gain = 1 - MathF.Exp(-MathF.Log(10) * dt / s.TrackingSeconds);
        if (sync || changed || Delta(goal, previous).Length() > s.ReacquireDegrees
            || elapsed >= duration && gap.Length() > s.ReacquireDegrees)
        {
            start = angle;
            initial = pursuit = goal;
            targetSpeed = default;
            elapsed = 0;
            duration = gap.Length() < s.ReacquireDegrees ? 0 :
                Duration(gap, family, movement) * (target == 0 ? s.TravelTimeScale : s.CombatTimeScale);
        }
        else
        {
            targetSpeed = Vector2.Lerp(targetSpeed, Limit(Delta(goal, previous) / dt, s.MaxSpeed), gain);
            pursuit += Delta(goal, pursuit) * gain;
        }
        previous = goal;
        elapsed += dt;
        Vector2 desired;
        if (elapsed < duration)
        {
            float u = elapsed / duration;
            float phase = u * u * u * (10 + u * (6 * u - 15));
            desired = start + Delta(initial, start) * phase + Delta(pursuit, initial);
        }
        else desired = angle + gap * gain + targetSpeed * (dt * (1 - gain) * s.TrackingLead);
        speed = Limit(speed + Limit(Delta(desired, angle) / dt - speed, s.MaxAcceleration * dt), s.MaxSpeed);

        // Critically damped response. The input already had native compensation removed.
        float w = 4.744f / s.RecoilSettleSeconds;
        Vector2 error = offset - punch;
        Vector2 c = recoilSpeed + w * error;
        float decay = MathF.Exp(-w * dt);
        offset = punch + (error + c * dt) * decay;
        recoilSpeed = (recoilSpeed - w * c * dt) * decay;
        var next = angle + speed * dt - offset;
        Output = new(Math.Clamp(next.X, -89, 89), MathF.IEEERemainder(next.Y, 360));
    }
}
