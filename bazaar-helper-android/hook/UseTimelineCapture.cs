using BazaarAssistant.Recorder;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using TheBazaar;
namespace BazaarHelper;

internal static class UseTimelineCapture
{
    private static readonly (ECardStats Stat, string Metric)[] EffectStats =
    {
        (ECardStats.DamageDone, "damage"),
        (ECardStats.ShieldAdded, "shield"),
        (ECardStats.BurnAdded, "burn"),
        (ECardStats.PoisonAdded, "poison"),
        (ECardStats.HealAdded, "healing"),
        (ECardStats.RegenAdded, "regen"),
    };

    private static readonly (EPlayerAttributeType Attr, string Key)[] TrackedPlayerDeltas =
    {
        (EPlayerAttributeType.Burn, "Burn"),
        (EPlayerAttributeType.Poison, "Poison"),
        (EPlayerAttributeType.HealthRegen, "HealthRegen"),
        (EPlayerAttributeType.Shield, "Shield"),
    };

    internal static BattleUseTimeline Capture(NetMessageCombatSim message, IEnumerable<Recorder.CardRecord> cards)
    {
        var evidence = new List<ItemUseEvidence>();
        var frameSnapshots = new List<FrameEffectSnapshot>(message.Data.Frames.Count);
        for (var frame = 0; frame < message.Data.Frames.Count; frame++) {
            var combatFrame = message.Data.Frames[frame];
            var events = combatFrame.Events;
            var actions = new List<FrameEffectAction>();
            for (var i = 0; i < events.Count; i++) {
                var effect = events[i].TryCast<CombatSimEventEffectExecuted>();
                if (effect == null) continue;
                var sourceId = EffectSource.Read(effect) ?? "";
                evidence.Add(new ItemUseEvidence {
                    SourceId = sourceId,
                    EffectId = effect.EffectId,
                    ContextId = effect.ExecutionContextId,
                    Frame = frame,
                });
                var actionType = effect.ActionType.ToString();
                var targetPlayer = effect.Target?.TryCast<EffectTargetPlayer>();
                if (targetPlayer != null) {
                    var targetSide = targetPlayer.Target.ToString() switch {
                        "Player" => "player",
                        "Opponent" => "opponent",
                        _ => "",
                    };
                    if (!string.IsNullOrEmpty(targetSide)) {
                        actions.Add(new FrameEffectAction {
                            ActionType = actionType,
                            SourceId = sourceId,
                            TargetSide = targetSide,
                        });
                    }
                }
            }
            var adjustments = new List<FrameHealthAdjustment>();
            ReadAdjustments(combatFrame.PlayerUpdates, "player", adjustments);
            ReadAdjustments(combatFrame.OpponentUpdates, "opponent", adjustments);
            var playerDeltas = ReadDeltas(combatFrame.PlayerUpdates);
            var opponentDeltas = ReadDeltas(combatFrame.OpponentUpdates);
            if (actions.Count > 0 || adjustments.Count > 0 || playerDeltas.Count > 0 || opponentDeltas.Count > 0) {
                frameSnapshots.Add(new FrameEffectSnapshot {
                    Frame = frame,
                    Actions = actions,
                    Adjustments = adjustments,
                    PlayerDeltas = playerDeltas,
                    OpponentDeltas = opponentDeltas,
                });
            }
        }

        var effectTotals = new Dictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.Ordinal);
        var sources = new List<BattleUseSource>();
        foreach (var card in cards.Where(card => card.zone == "items")) {
            if (!message.Data.CardStats.TryGetValue(card.instanceId, out var stats) || !stats.TryGetValue(ECardStats.UseCount, out var uses)) continue;
            var source = new BattleUseSource { side = card.side, sourceInstanceId = card.instanceId, totalUses = uses };
            var fired = new List<FiredAbility>();
            var live = Data.GetCard(card.instanceId);
            if (live != null) {
                var abilities = live.GetActiveAbilities().GetEnumerator();
                var cursor = abilities.Cast<Il2CppSystem.Collections.IEnumerator>();
                while (cursor.MoveNext()) {
                    var ability = abilities.Current;
                    if (ability.Trigger.GetIl2CppType().Name == "TTriggerOnCardFired") {
                        fired.Add(new FiredAbility {
                            EffectId = ability.Id ?? string.Empty,
                            Priority = ability.Priority.ToString(),
                        });
                    }
                }
            }
            BattleUseTimelineBuilder.Fill(source, fired, evidence);
            var totals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (stat, metric) in EffectStats) {
                if (stats.TryGetValue(stat, out var val) && val > 0) totals[metric] = val;
            }
            if (totals.Count > 0) effectTotals[card.instanceId] = totals;
            sources.Add(source);
        }
        BattleUseTimelineBuilder.FillEffects(sources, effectTotals, frameSnapshots);
        return new BattleUseTimeline { durationMs = Math.Max(0, message.Data.Frames.Count - 1) * 50, sources = sources };
    }

    private static void ReadAdjustments(CombatSimPlayerUpdate? update, string side, List<FrameHealthAdjustment> target)
    {
        if (update?.HealthAdjustments == null) return;
        for (var i = 0; i < update.HealthAdjustments.Count; i++) {
            var adj = update.HealthAdjustments[i];
            if (adj == null) continue;
            target.Add(new FrameHealthAdjustment {
                TargetSide = side,
                DamageType = adj.DamageType.ToString(),
                AttributeChanged = adj.AttributeChanged.ToString(),
                Amount = adj.Amount,
                IsCrit = adj.IsCrit,
            });
        }
    }

    private static IReadOnlyDictionary<string, int> ReadDeltas(CombatSimPlayerUpdate? update)
    {
        var deltas = new Dictionary<string, int>(StringComparer.Ordinal);
        if (update?.Attributes == null) return deltas;
        foreach (var (attr, key) in TrackedPlayerDeltas) {
            if (update.Attributes.TryGetValue(attr, out var change) && change != null) {
                deltas[key] = change.Delta;
            }
        }
        return deltas;
    }
}
