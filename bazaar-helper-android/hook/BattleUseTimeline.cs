#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace BazaarAssistant.Recorder;

public sealed class BattleUseTimeline
{
    public int schemaVersion { get; set; } = 1;
    public int frameMs { get; set; } = 50;
    public int durationMs { get; set; }
    public IReadOnlyList<BattleUseSource> sources { get; set; } = Array.Empty<BattleUseSource>();
}

public sealed class BattleUseSource
{
    public string side { get; set; } = "player";
    public string sourceInstanceId { get; set; } = string.Empty;
    public int totalUses { get; set; }
    public string coverage { get; set; } = "partial";
    public int[] useFrames { get; set; } = Array.Empty<int>();
    public IReadOnlyList<BattleEffectTimeline>? effects { get; set; }
}

public sealed class BattleEffectTimeline
{
    public string metric { get; set; } = string.Empty;
    public int total { get; set; }
    public string coverage { get; set; } = "partial";
    public BattleEffectHit[] hits { get; set; } = Array.Empty<BattleEffectHit>();
}

public sealed class BattleEffectHit
{
    public int frame { get; set; }
    public int value { get; set; }
    public bool crit { get; set; }
}

public sealed class ItemUseEvidence
{
    public string SourceId { get; set; } = string.Empty;
    public string EffectId { get; set; } = string.Empty;
    public string ContextId { get; set; } = string.Empty;
    public int Frame { get; set; }
}

public sealed class FiredAbility
{
    public string EffectId { get; set; } = string.Empty;
    public string Priority { get; set; } = string.Empty;
}

public sealed class FrameEffectAction
{
    public string ActionType { get; set; } = string.Empty;
    public string SourceId { get; set; } = string.Empty;
    public string TargetSide { get; set; } = string.Empty; // "player" or "opponent"
}

public sealed class FrameHealthAdjustment
{
    public string TargetSide { get; set; } = string.Empty; // "player" or "opponent"
    public string DamageType { get; set; } = string.Empty; // "Damage", "Shield", "Heal", "Burn", "Poison", "Regen"
    public string AttributeChanged { get; set; } = string.Empty; // "Health", "Shield"
    public int Amount { get; set; }
    public bool IsCrit { get; set; }
}

public sealed class FrameEffectSnapshot
{
    public int Frame { get; set; }
    public IReadOnlyList<FrameEffectAction> Actions { get; set; } = Array.Empty<FrameEffectAction>();
    public IReadOnlyList<FrameHealthAdjustment> Adjustments { get; set; } = Array.Empty<FrameHealthAdjustment>();
    public IReadOnlyDictionary<string, int> PlayerDeltas { get; set; } = EmptyDeltas;
    public IReadOnlyDictionary<string, int> OpponentDeltas { get; set; } = EmptyDeltas;
    private static readonly IReadOnlyDictionary<string, int> EmptyDeltas = new Dictionary<string, int>(StringComparer.Ordinal);
}

public static class BattleUseTimelineBuilder
{
    private const int MaxPriorityLagFrames = 6;
    private static readonly string[] EffectOrder = { "damage", "shield", "burn", "poison", "healing", "regen" };

    // Backward-compatible overload when ability priorities are unavailable (all treated as same unknown priority).
    public static void Fill(BattleUseSource source, IEnumerable<string> firedEffectIds, IEnumerable<ItemUseEvidence> evidence)
    {
        Fill(source, firedEffectIds.Select(id => new FiredAbility { EffectId = id }), evidence);
    }

    // A fired ability may hit several targets, or coexist with other fired abilities. Each
    // execution context counts once per ability. Only mutually consistent anchors that match
    // the game's authoritative UseCount can produce a complete timeline.
    // Abilities with different native EEffectPriority values execute in strict priority order
    // (Immediate > Highest > High > Medium > Low > Lowest) with a small per-priority frame lag:
    // same-priority anchors must match frame-for-frame, while lower-priority anchors must align
    // monotonically within MaxPriorityLagFrames of the highest-priority anchor.
    public static void Fill(BattleUseSource source, IEnumerable<FiredAbility> firedAbilities, IEnumerable<ItemUseEvidence> evidence)
    {
        var priorityByEffect = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ability in firedAbilities) {
            if (string.IsNullOrEmpty(ability.EffectId)) continue;
            var rank = PriorityRank(ability.Priority);
            if (!priorityByEffect.TryGetValue(ability.EffectId, out var existing) || rank > existing) {
                priorityByEffect[ability.EffectId] = rank;
            }
        }
        if (source.totalUses == 0) {
            source.coverage = evidence.Any(item => item.SourceId == source.sourceInstanceId && priorityByEffect.ContainsKey(item.EffectId)) ? "partial" : "exact";
            return;
        }
        var candidates = evidence.Where(item => item.SourceId == source.sourceInstanceId
                && priorityByEffect.ContainsKey(item.EffectId) && !string.IsNullOrEmpty(item.ContextId))
            .GroupBy(item => item.EffectId, StringComparer.Ordinal)
            .Select(group => (
                Rank: priorityByEffect[group.Key],
                Frames: group.GroupBy(item => item.ContextId, StringComparer.Ordinal)
                    .Select(context => context.Min(item => item.Frame)).OrderBy(frame => frame).ToArray()))
            .Where(candidate => candidate.Frames.Length == source.totalUses)
            .ToList();
        if (candidates.Count == 0) return;

        // Every complete candidate within the same priority tier must agree frame-for-frame.
        var tiers = new List<(int Rank, int[] Frames)>();
        foreach (var tier in candidates.GroupBy(c => c.Rank).OrderByDescending(g => g.Key)) {
            var first = tier.First().Frames;
            if (tier.Any(c => !c.Frames.SequenceEqual(first))) return;
            tiers.Add((tier.Key, first));
        }

        if (tiers.Count > 1) {
            // Only known EEffectPriority tiers may differ by priority lag.
            if (tiers.Any(t => t.Rank < 0)) return;
            var earliest = tiers[0].Frames;
            for (var tierIndex = 1; tierIndex < tiers.Count; tierIndex++) {
                var prev = tiers[tierIndex - 1].Frames;
                var curr = tiers[tierIndex].Frames;
                for (var useIndex = 0; useIndex < source.totalUses; useIndex++) {
                    if (curr[useIndex] < prev[useIndex] || curr[useIndex] - earliest[useIndex] > MaxPriorityLagFrames) {
                        return;
                    }
                }
            }
        }

        source.useFrames = tiers[0].Frames;
        source.coverage = "exact";
    }

    private static int PriorityRank(string? priority) => priority switch {
        "Immediate" or "5" => 5,
        "Highest" or "4" => 4,
        "High" or "3" => 3,
        "Medium" or "2" => 2,
        "Low" or "1" => 1,
        "Lowest" or "0" => 0,
        _ => -1,
    };

    // Attribute per-frame effect values (damage, shield, burn, poison, healing, regen) back to
    // each opening item and gate every series against authoritative CardStats totals.
    public static void FillEffects(
        IReadOnlyList<BattleUseSource> sources,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> cardEffectTotals,
        IReadOnlyList<FrameEffectSnapshot> frames)
    {
        var hitsByKey = new Dictionary<(string SourceId, string Metric), List<BattleEffectHit>>();
        var ambiguous = new HashSet<(string SourceId, string Metric)>();

        void AddHit(string sourceId, string metric, int frame, int value, bool crit)
        {
            if (string.IsNullOrEmpty(sourceId) || value < 0) return;
            var key = (sourceId, metric);
            if (!hitsByKey.TryGetValue(key, out var list)) {
                list = new List<BattleEffectHit>();
                hitsByKey[key] = list;
            }
            list.Add(new BattleEffectHit { frame = frame, value = value, crit = crit });
        }

        void MarkAmbiguous(IEnumerable<FrameEffectAction> actions, string metric)
        {
            foreach (var action in actions) {
                if (!string.IsNullOrEmpty(action.SourceId)) ambiguous.Add((action.SourceId, metric));
            }
        }

        foreach (var snapshot in frames) {
            foreach (var targetSide in new[] { "player", "opponent" }) {
                var sideDeltas = targetSide == "player" ? snapshot.PlayerDeltas : snapshot.OpponentDeltas;
                var sideAdjustments = snapshot.Adjustments.Where(a => a.TargetSide == targetSide).ToList();

                // 1. Damage: align PlayerDamage events with Damage HealthAdjustments (collapsing Shield+Health splits)
                var dmgActions = snapshot.Actions.Where(a => a.TargetSide == targetSide && a.ActionType == "PlayerDamage").ToList();
                if (dmgActions.Count > 0) {
                    var dmgAdjs = sideAdjustments.Where(a => a.DamageType == "Damage").ToList();
                    var collapsed = CollapseDamageSplits(dmgAdjs, dmgActions.Count);
                    if (collapsed != null && collapsed.Count == dmgActions.Count) {
                        for (var i = 0; i < dmgActions.Count; i++) {
                            AddHit(dmgActions[i].SourceId, "damage", snapshot.Frame, collapsed[i].Value, collapsed[i].Crit);
                        }
                    } else {
                        MarkAmbiguous(dmgActions, "damage");
                    }
                }

                // 2. Shield: align PlayerShieldApply with Shield HealthAdjustments (fallback single-event Shield delta)
                var shieldActions = snapshot.Actions.Where(a => a.TargetSide == targetSide && a.ActionType == "PlayerShieldApply").ToList();
                if (shieldActions.Count > 0) {
                    var shieldAdjs = sideAdjustments.Where(a => a.DamageType == "Shield" && a.Amount > 0).ToList();
                    if (shieldAdjs.Count == shieldActions.Count) {
                        for (var i = 0; i < shieldActions.Count; i++) {
                            AddHit(shieldActions[i].SourceId, "shield", snapshot.Frame, shieldAdjs[i].Amount, shieldAdjs[i].IsCrit);
                        }
                    } else if (shieldActions.Count == 1 && sideDeltas.TryGetValue("Shield", out var shieldDelta) && shieldDelta > 0) {
                        AddHit(shieldActions[0].SourceId, "shield", snapshot.Frame, shieldDelta, false);
                    } else {
                        MarkAmbiguous(shieldActions, "shield");
                    }
                }

                // 3. Healing: align PlayerHeal with Heal HealthAdjustments
                var healActions = snapshot.Actions.Where(a => a.TargetSide == targetSide && a.ActionType == "PlayerHeal").ToList();
                if (healActions.Count > 0) {
                    var healAdjs = sideAdjustments.Where(a => a.DamageType == "Heal" && a.Amount >= 0).ToList();
                    if (healAdjs.Count == healActions.Count) {
                        for (var i = 0; i < healActions.Count; i++) {
                            AddHit(healActions[i].SourceId, "healing", snapshot.Frame, healAdjs[i].Amount, healAdjs[i].IsCrit);
                        }
                    } else {
                        MarkAmbiguous(healActions, "healing");
                    }
                }

                // 4. Burn / Poison / Regen: use target attribute delta (+1 for Burn when Burn ticked on this frame)
                var hasBurnTick = sideAdjustments.Any(a => a.DamageType == "Burn");
                AttributeDeltaEffect(snapshot.Frame, snapshot.Actions, targetSide, "PlayerBurnApply", "burn", sideDeltas, "Burn", hasBurnTick ? 1 : 0, AddHit, MarkAmbiguous);
                AttributeDeltaEffect(snapshot.Frame, snapshot.Actions, targetSide, "PlayerPoisonApply", "poison", sideDeltas, "Poison", 0, AddHit, MarkAmbiguous);
                AttributeDeltaEffect(snapshot.Frame, snapshot.Actions, targetSide, "PlayerRegenApply", "regen", sideDeltas, "HealthRegen", 0, AddHit, MarkAmbiguous);
            }
        }

        foreach (var source in sources) {
            if (!cardEffectTotals.TryGetValue(source.sourceInstanceId, out var totals) || totals.Count == 0) continue;
            var list = new List<BattleEffectTimeline>();
            foreach (var metric in EffectOrder) {
                if (!totals.TryGetValue(metric, out var total) || total <= 0) continue;
                var key = (source.sourceInstanceId, metric);
                var hits = hitsByKey.TryGetValue(key, out var raw) ? raw : null;
                var exact = !ambiguous.Contains(key) && hits != null && hits.Count > 0 && hits.Sum(h => (long)h.value) == total;
                list.Add(new BattleEffectTimeline {
                    metric = metric,
                    total = total,
                    coverage = exact ? "exact" : "partial",
                    hits = exact ? hits!.ToArray() : Array.Empty<BattleEffectHit>(),
                });
            }
            if (list.Count > 0) source.effects = list;
        }
    }

    private static void AttributeDeltaEffect(
        int frame,
        IReadOnlyList<FrameEffectAction> actions,
        string targetSide,
        string actionType,
        string metric,
        IReadOnlyDictionary<string, int> sideDeltas,
        string deltaKey,
        int tickCompensation,
        Action<string, string, int, int, bool> addHit,
        Action<IEnumerable<FrameEffectAction>, string> markAmbiguous)
    {
        var matched = actions.Where(a => a.TargetSide == targetSide && a.ActionType == actionType).ToList();
        if (matched.Count == 0) return;
        var distinctSources = matched.Select(a => a.SourceId).Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        if (distinctSources.Count == 1 && sideDeltas.TryGetValue(deltaKey, out var delta)) {
            var applied = delta + tickCompensation;
            if (applied >= 0) {
                addHit(distinctSources[0], metric, frame, applied, false);
                return;
            }
        }
        markAmbiguous(matched, metric);
    }

    private static List<(int Value, bool Crit)>? CollapseDamageSplits(IReadOnlyList<FrameHealthAdjustment> adjs, int expectedCount)
    {
        var result = adjs.Select(a => (Value: Math.Abs(a.Amount), Crit: a.IsCrit, Attr: a.AttributeChanged)).ToList();
        if (result.Count == expectedCount) {
            return result.Select(r => (r.Value, r.Crit)).ToList();
        }
        var i = 0;
        while (result.Count > expectedCount && i < result.Count - 1) {
            var a = result[i];
            var b = result[i + 1];
            if (a.Crit == b.Crit && !string.Equals(a.Attr, b.Attr, StringComparison.Ordinal)
                && (a.Attr == "Health" || a.Attr == "Shield") && (b.Attr == "Health" || b.Attr == "Shield")) {
                result[i] = (a.Value + b.Value, a.Crit, "Combined");
                result.RemoveAt(i + 1);
            } else {
                i++;
            }
        }
        return result.Count == expectedCount ? result.Select(r => (r.Value, r.Crit)).ToList() : null;
    }
}
