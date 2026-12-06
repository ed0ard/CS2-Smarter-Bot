namespace BotState;

internal static class CombatTiming
{
    internal const double CrouchEpisodeChance = 0.354167;

    // The authoritative rifle UserCmd report places first-neutral P25/P50/P75
    // at 33/100/258 ms. Sample the robust central band once per contact episode
    // and keep the hard cap just below P75. The normal exit remains the real
    // weapon_fire edge, not elapsed time.
    internal const float FirstNeutralP25Seconds = 0.03302f;
    internal const float FirstNeutralP50Seconds = 0.09973f;
    internal const float FirstNeutralP75Seconds = 0.25848f;
    internal const float MaximumCarrySeconds = 0.24f;
    internal const float ProjectionSeconds = 0.12f;
    internal const float MaximumProjectionDistance = 64.0f;
    internal const float MinimumLateralShare = 0.60f;

    public static float SampleCarrySeconds(double roll)
    {
        if (!double.IsFinite(roll))
            roll = 0.5;
        roll = Math.Clamp(roll, 0.0, 1.0);

        if (roll < 0.5)
        {
            return Lerp(
                FirstNeutralP25Seconds,
                FirstNeutralP50Seconds,
                roll / 0.5);
        }

        return Lerp(
            FirstNeutralP50Seconds,
            MathF.Min(FirstNeutralP75Seconds, MaximumCarrySeconds),
            (roll - 0.5) / 0.5);
    }

    public static float GetCrouchStartDelay(double roll)
    {
        roll = ClampRoll(roll);
        if (roll < 0.25)
            return Lerp(0.0058594f, 0.0495605f, roll / 0.25);
        if (roll < 0.50)
            return Lerp(0.0495605f, 0.0767822f, (roll - 0.25) / 0.25);
        if (roll < 0.75)
            return Lerp(0.0767822f, 0.1182251f, (roll - 0.50) / 0.25);
        if (roll < 0.90)
            return Lerp(0.1182251f, 0.1649170f, (roll - 0.75) / 0.15);
        return Lerp(0.1649170f, 0.2624512f, (roll - 0.90) / 0.10);
    }

    private static float Lerp(float minimum, float maximum, double amount)
        => minimum + (float)amount * (maximum - minimum);

    private static double ClampRoll(double value)
    {
        if (!double.IsFinite(value))
            return 0.5;
        return Math.Clamp(value, 0.0, Math.BitDecrement(1.0));
    }
}
