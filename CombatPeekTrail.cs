using System.Numerics;

namespace BotState;

// Only actual grounded positions enter the trail. Seeing a target does not
// itself imply the bot peeked from cover.
internal sealed class CombatPeekTrail
{
    internal const float Spacing = 8;
    private readonly (Vector3 Position, int Tick)[] samples = new (Vector3, int)[9];
    private int next, count, lastTick = -1, firstSight;
    private Vector3 lastPosition;
    internal uint Target { get; private set; }
    internal Vector3 LastSeen { get; private set; }
    internal int LastSightTick { get; private set; }
    internal bool Fired { get; private set; }

    internal void Reset() { count = next = 0; lastTick = -1; EndContact(); }
    internal void EndContact() { Target = 0; Fired = false; }
    internal void Shot() => Fired = Target != 0;

    internal void Record(int tick, Vector3 position)
    {
        bool continuous = tick == lastTick + 1 && Vector3.DistanceSquared(lastPosition, position) <= 32 * 32;
        if (!continuous) Reset();
        lastTick = tick; lastPosition = position;
        if (count != 0)
        {
            int newest = (next + samples.Length - 1) % samples.Length;
            if (Vector3.DistanceSquared(position, samples[newest].Position) < Spacing * Spacing)
            {
                samples[newest].Tick = tick;
                return;
            }
        }
        samples[next] = (position, tick);
        next = (next + 1) % samples.Length; count = Math.Min(count + 1, samples.Length);
    }

    internal void See(uint target, Vector3 threat, int tick)
    {
        if (Target != target) { firstSight = tick; Fired = false; }
        Target = target; LastSeen = threat; LastSightTick = tick;
    }

    internal bool TrySample(int back, out Vector3 position)
    {
        position = default;
        if (back >= count) return false;
        var sample = samples[(next + samples.Length - 1 - back) % samples.Length];
        if (sample.Tick < firstSight - 64) return false;
        position = sample.Position;
        return true;
    }
}
