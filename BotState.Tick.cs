using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;

namespace BotState;

public partial class BotState
{
    //---------------------------------------------------------------------------------------
    // Runs bot modules in their original order using one controller traversal.
    private void OnTick()
    {
        ProcessFlashbangAvoidance();
        ExpireReveals(Server.CurrentTime);

        // Server.MaxPlayers can cache the main menu's one-player limit.
        int maxPlayers = NativeAPI.GetMaxClients();
        for (int slot = 0; slot < maxPlayers; slot++)
        {
            var player = Utilities.GetPlayerFromSlot(slot);
            if (player == null || !player.IsValid || !player.IsBot)
            {
                ResetLcs(slot);
                continue;
            }

            var pawn = player.PlayerPawn.Value;
            if (pawn == null || !pawn.IsValid || !player.PawnIsAlive || player.IsHLTV || pawn.Bot is not { } bot
                || player.HasBeenControlledByPlayerThisRound || player.ControllingBot)
            {
                ResetLcs(slot);
                continue;
            }

            int idx = (int)player.Index;
            float now = Server.CurrentTime;
            if (CombatBlocked(slot, idx, pawn, now))
            {
                SuspendCombat(slot, idx, pawn, now);
                continue;
            }
            // A replay or a flash can leave aim flags and the last target intact.
            // Wait for a new native engagement before taking over footwork again.
            bool waiting = _resumeAfter.TryGetValue(slot, out var barrier);
            if (waiting && (barrier.Pawn != pawn.EntityHandle.Raw ||
                (bot.IsAttacking && bot.IsEnemyVisible && bot.LastSawEnemyTimestamp > barrier.Time
                    && bot.Enemy.Value is { IsValid: true, Health: > 0, LifeState: 0 })))
            {
                _resumeAfter.Remove(slot);
                waiting = false;
            }
            InterruptReload(player, pawn, bot, now);
            // Door Stuck Fix
            bool inDoorCooldown = _doorEventCooldown.TryGetValue(idx, out float doorCooldownEnd) && now < doorCooldownEnd;

            UpdateBotBehavior(bot, now);
            bool curIsAttacking = waiting ? bot.IsAttacking : UpdateBotCombat(player, pawn, bot, idx);
            bool allowMovement = UpdateBotMovement(pawn, bot, idx, curIsAttacking, inDoorCooldown);
            if (!waiting)
                UpdateLcs(player, pawn, bot, now, allowMovement && !_cachedNearLadder.GetValueOrDefault(idx));
            if (!allowMovement)
                continue;

            RecoverStuckBot(player, pawn, bot, idx, now, curIsAttacking);
            ApplyMapMovementFix(pawn, bot);
        }
    }
}
