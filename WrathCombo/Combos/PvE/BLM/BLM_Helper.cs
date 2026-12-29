using Dalamud.Game.ClientState.JobGauge.Types;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.ClientState.Statuses;
using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Client.Game;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using WrathCombo.Combos.PvE.ALL;
using WrathCombo.Combos.PvE.Enums;
using WrathCombo.CustomComboNS;
using WrathCombo.CustomComboNS.Functions;
using WrathCombo.Data;
using WrathCombo.Extensions;
using WrathCombo.Services;
using static WrathCombo.Combos.PvE.BLM.Config;
using static WrathCombo.CustomComboNS.Functions.CustomComboFunctions;
namespace WrathCombo.Combos.PvE;

internal partial class BLM
{
    #region Misc

    private static int MaxPolyglot =>
        TraitLevelChecked(Traits.EnhancedPolyglotII) ? 3 :
        TraitLevelChecked(Traits.EnhancedPolyglot) ? 2 : 1;

    private static bool IsPolyglotCapped =>
        PolyglotStacks == MaxPolyglot;

    private static int BossHpThreshold(int hpBossOption, int hpOption, bool isBoss) =>
        hpBossOption == 1 || !isBoss ? hpOption : 0;

    private static int LeyLinesHPThreshold =>
        BossHpThreshold(BLM_ST_LeyLinesHPBossOption, BLM_ST_LeyLinesHPOption, InBossEncounter());

    private static bool HasPolyglot =>
        PolyglotStacks > 0;

    #endregion

    #region Polyglot

    private static uint PolyglotSpell =>
        ActionLearned(Xenoglossy) ? Xenoglossy : Foul;

    private static bool OvercapPolyglotProtection =>
        IsPolyglotCapped && PolyglotTimer <= 5;

    private static bool ShouldSpendPolyglotInFire(
        bool alwaysSpend = true,
        int polyglotMovementThreshold = 0,
        int polyglotSaveUsage = 0)
    {
        if (!HasPolyglot)
            return false;

        if (alwaysSpend)
            return true;

        return PolyglotStacks > polyglotMovementThreshold &&
               PolyglotStacks > polyglotSaveUsage;
    }

    #endregion

    #region Fire Phase

    private static bool CanFlareStar() =>
        ActionLearned(FlareStar) && AstralSoulStacks is 6;

    private static float TimeSinceFirestarterBuff =>
        LocalPlayer.HasStatus(Buffs.Firestarter) ? GetPartyMembers().First().TimeSinceBuffApplied(Buffs.Firestarter) : 0;

    private static uint FireSpam =>
        ActionReady(Fire4)
            ? Fire4
            : Fire;

    private static bool CanFire3 =>
        ActionLearned(Fire3) && LocalPlayer.HasStatus(Buffs.Firestarter) &&
        (AstralFireStacks < 3 || !ActionLearned(Fire4) && TimeSinceFirestarterBuff >= GCD * 3);

    private static bool CanFireParadox =>
        IsParadoxActive && MP.Cur >= MP.FireParadox &&
        (!LocalPlayer.HasStatus(Buffs.Firestarter) && AstralFireStacks < 3 ||
         JustUsed(FlareStar, GCD * 4) ||
         !ActionLearned(FlareStar) && ActionReady(Despair));

    private static bool IsEndOfFirePhase =>
        IsInFirePhase && !ActionReady(Despair) && !ActionReady(FireSpam) && !ActionReady(FlareStar);

    private static bool UseFlareHandoff()
    {
        if (!ActionLearned(FlareStar))
            return false;

        // An AoE Transpose can leave just enough MP for two Flares with hearts,
        // but not the 8,000 MP needed for six Fire IVs and Despair.
        bool startPair = AstralFireStacks == 1 && IsUmbralHeartCapped &&
                         AstralSoulStacks == 0 && MP.Cur is >= 2400 and < 8000;
        if (!startPair)
        {
            // Only rescue an actual Flare chain, not an ordinary string of Fire IVs.
            int souls = AstralSoulStacks;
            if (souls is < 3 or >= 6 || UmbralHearts != 0 ||
                MP.Cur >= (6 - souls) * 1600 + 800 || !LastSoulBuilderWasFlare())
                return false;
        }

        // The ST button must not introduce a cleave when balancing two bosses.
        return HasBattleTarget() && ActionReady(Flare) && InActionRange(Flare) &&
               NumberOfEnemiesInRange(Flare, CurrentTarget) == 1;
    }

    private static bool LastSoulBuilderWasFlare()
    {
        // Neutral fillers and weaves between Flares don't change the decision.
        var actions = ActionWatching.CombatActions;
        for (int i = actions.Count - 1; i >= 0; i--)
        {
            uint id = actions[i].ActionID;
            if (id is Flare or Fire4 or FlareStar or Transpose or Blizzard3 or Manafont)
                return id == Flare;
        }
        return false;
    }

    #endregion

    #region Ice Phase

    private static uint BlizzardSpam =>
        ActionReady(Blizzard4)
            ? Blizzard4
            : Blizzard;

    private static bool IsUmbralHeartCapped =>
        UmbralHearts is 3;

    private static bool NeedsUmbralHearts =>
        !IsUmbralHeartCapped && ActionLearned(Blizzard4);

    private static bool HasPendingIceRefill()
    {
        if (LocalPlayer is not { } player)
            return false;

        foreach (var member in GetPartyMembers())
            if (member.GameObjectId == player.GameObjectId)
                return member.MPUpdatePending && member.CurrentMP == player.MaxMp;

        return false;
    }

    private static bool IsEndOfIcePhaseAoE =>
        IsInIcePhase && IsUmbralHeartCapped && TraitLevelChecked(Traits.EnhancedAstralFire);

    private static bool JustUsedFreezeOrBlizzard =>
        JustUsed(Freeze, GCD) || JustUsed(Blizzard4, GCD);

    #endregion

    #region Thunder

    private static IStatus? ThunderDebuffST =>
        CurrentTarget.Status(ThunderList[OriginalHook(Thunder)]);

    private static IStatus? ThunderDebuffAoE =>
        CurrentTarget.Status(ThunderList[OriginalHook(Thunder2)]);

    private const float ThunderApplicationDelay = 0.76f;

    private enum ThunderTiming { NotDue, Now, NextGcd, InTwoGcds }

    private static ThunderTiming SingleTargetThunder(bool advanced = false, bool forecastManafont = false)
    {
        if (advanced && !IsEnabled(Preset.BLM_ST_Thunder))
            return ThunderTiming.NotDue;

        return GetThunderTiming(OriginalHook(Thunder), advanced ? ThunderHPThreshold() : 0,
            advanced && !BLM_ST_ThunderAuto ? BLM_ST_ThunderRefresh.Value : null, forecastManafont);
    }

    private static ThunderTiming GetThunderTiming(
        uint spell, int hpThreshold, float? manualRefresh = null, bool forecastManafont = false)
    {
        if (!HasBattleTarget() || !LocalPlayer.HasStatus(Buffs.Thunderhead) ||
            !ActionReady(spell) || GetTargetHPPercent() <= hpThreshold ||
            JustUsedOn(spell, CurrentTarget, 5f) || !CurrentTarget.CanApplyStatus(ThunderList[spell]))
            return ThunderTiming.NotDue;

        // Both forms replace the same caster's DoT, including when switching ST/AoE.
        var dot = ThunderDebuffST ?? ThunderDebuffAoE;
        if (dot is null)
            return ThunderTiming.Now;

        float remaining = dot.RemainingTimeOrZero();
        if (manualRefresh is float seconds && !forecastManafont)
            return remaining <= seconds ? ThunderTiming.Now : ThunderTiming.NotDue;

        // Project the normal refresh threshold from the first available spell slot.
        // Manual refresh still uses the saved timer, not the automatic midpoint.
        float gcd = GCD;
        float threshold = Math.Max(RemainingGCD, AnimationLock) +
                          (manualRefresh ?? ThunderApplicationDelay + gcd * 0.5f);
        if (remaining <= threshold)
            return ThunderTiming.Now;

        if (remaining <= threshold + gcd)
            return ThunderTiming.NextGcd;

        return forecastManafont && remaining <= threshold + 2 * gcd
            ? ThunderTiming.InTwoGcds : ThunderTiming.NotDue;
    }

    internal static int ThunderHPThreshold()
    {
        if (InBossEncounter())
            return TargetIsBoss() ? BLM_ST_ThunderBossHPOption : BLM_ST_ThunderBossAddsHPOption;

        return BLM_ST_ThunderTrashHPOption;
    }

    private static ThunderTiming AoEThunderTiming(uint spell, int hpThreshold) =>
        !IsInIcePhase || JustUsedFreezeOrBlizzard || IsEndOfIcePhaseAoE || !ActionReady(Freeze)
            ? GetThunderTiming(spell, hpThreshold)
            : ThunderTiming.NotDue;

    #endregion

    #region Phase GCDs

    private static bool UseFirePhaseGcd(
        ref uint actionID,
        bool useFlareStar = true,
        bool useDespair = true,
        bool useTranspose = true,
        bool usePolyglot = true,
        bool alwaysSpendPolyglot = true,
        int polyglotMovementThreshold = 0,
        int polyglotSaveUsage = 0,
        bool advanced = false)
    {
        if (useDespair && usePolyglot && TryExtendedManafont(ref actionID, advanced))
            return true;

        if (usePolyglot &&
            ShouldSpendPolyglotInFire(alwaysSpendPolyglot, polyglotMovementThreshold, polyglotSaveUsage))
        {
            actionID = PolyglotSpell;
            return true;
        }

        if (CanFireParadox)
        {
            actionID = OriginalHook(Fire);
            return true;
        }

        if (CanFire3)
        {
            actionID = Fire3;
            return true;
        }

        if (useFlareStar && CanFlareStar())
        {
            actionID = FlareStar;
            return true;
        }

        if (ActionReady(FireSpam) &&
            (ActionLearned(Despair) && MP.Cur - MP.FireI >= 800 || !ActionLearned(Despair)))
        {
            actionID = FireSpam;
            return true;
        }

        if (ActionReady(Flare) && !ActionLearned(Fire4) && MP.Cur <= 800)
        {
            actionID = Flare;
            return true;
        }

        if (useDespair && ActionReady(Despair))
        {
            actionID = Despair;
            return true;
        }

        if (ActionReady(Blizzard3) && IsEndOfFirePhase)
        {
            actionID = Blizzard3;
            return true;
        }

        if (useTranspose && ActionReady(Transpose) &&
            !ActionLearned(Fire3) && MP.Cur < MP.FireI)
        {
            actionID = Transpose;
            return true;
        }

        return false;
    }

    private static bool UseIcePhaseGcd(ref uint actionID, bool useTranspose = true)
    {
        bool fullIce = UmbralIceStacks is 3;
        if (fullIce && IsUmbralHeartCapped && IsParadoxActive)
        {
            actionID = OriginalHook(Blizzard);
            return true;
        }

        bool needsHearts = NeedsUmbralHearts;
        bool fullMP = MP.Full;
        if ((fullIce && needsHearts) || (!fullMP && ActionLearned(Blizzard4)))
        {
            // The MP update trails the hearts by about 1.16s. Without Paradox,
            // keep the Fire III queue open only for a confirmed full refill.
            const float mpUpdateWindow = 1.25f;
            if (fullIce && !needsHearts && WasLastSpell(Blizzard4) && JustUsed(Blizzard4, mpUpdateWindow))
            {
                actionID = HasPendingIceRefill() ? Fire3 : All.Cease;
                return true;
            }

            // Blizzard IV grants hearts even at UI1/2, but only UI3 gives a full refill.
            uint recovery = fullIce ? Blizzard4 : Blizzard3;
            actionID = JustUsed(recovery, BaseAnimationLock) ? All.Cease : recovery;
            return true;
        }

        if (!needsHearts && fullMP)
        {
            if (ActionLearned(Fire3))
            {
                actionID = Fire3;
                return true;
            }

            if (useTranspose && ActionReady(Transpose) && !ActionReady(Blizzard3))
            {
                actionID = Transpose;
                return true;
            }

            if (!ActionReady(Transpose) && ActionLearned(Fire))
            {
                actionID = Fire;
                return true;
            }
        }

        if (ActionReady(Blizzard3) && !fullIce &&
            (LocalPlayer.HasStatus(Role.Buffs.Swiftcast) ||
             LocalPlayer.HasStatus(Buffs.Triplecast) ||
             JustUsed(Freeze, 10f)))
        {
            actionID = Blizzard3;
            return true;
        }

        uint blizzard = BlizzardSpam;
        if (ActionReady(blizzard))
        {
            actionID = blizzard;
            return true;
        }

        // At UI1/2, don't let a readiness gap fall through to out-of-phase Fire III.
        if (needsHearts)
        {
            actionID = Blizzard3;
            return true;
        }

        return false;
    }

    private static bool UseOutOfPhaseGcd(ref uint actionID)
    {
        if (ActionLearned(Blizzard3))
        {
            actionID = MP.Cur < 7500 ? Blizzard3 : Fire3;
            return true;
        }

        if (ActionLearned(Fire) && !ActionReady(Transpose) && MP.Cur > MP.FireI)
        {
            actionID = Fire;
            return true;
        }

        return false;
    }

    #endregion

    #region Amplifier

    private enum AmplifierPlan { Normal, SaveLast, MakeRoom, CreateWeave }

    private static bool HasAmplifierRoom(float untilNextSpend)
    {
        // Leave room for a natural tick that would arrive before we could spend again.
        int freeSlots = MaxPolyglot - PolyglotStacks;
        return freeSlots > 1 || freeSlots == 1 && Gauge.EnochianTimer > (untilNextSpend + BaseActionQueue) * 1000f;
    }

    private static bool UseAmplifier() =>
        ActionReady(Amplifier) && HasAmplifierRoom(RemainingGCD);

    private static AmplifierPlan PlanAmplifier(uint spender, bool thunderNextGcd = false)
    {
        if (RemainingGCD > BaseActionQueue || !HasPolyglot || !ActionLearned(Amplifier) ||
            !InCombat() || !(IsInFirePhase || IsInIcePhase) || Service.Configuration.MaximumWeavesPerWindow == 0)
            return AmplifierPlan.Normal;

        // The next instant spell must leave enough time for Amplifier's animation lock.
        float cooldown = GetCooldownRemainingTime(Amplifier);
        float gcd = GCD;
        float nextWindowEnd = RemainingGCD + gcd;
        float weaveEnd = cooldown + BaseAnimationLock;
        if (weaveEnd >= nextWindowEnd)
        {
            float followingWindowEnd = nextWindowEnd + gcd;
            if (weaveEnd >= followingWindowEnd)
                return AmplifierPlan.Normal;

            // Spend now if waiting for Thunder's weave would force Xenoglossy
            // into its GCD. Include the natural Polyglot tick before that weave ends.
            if (thunderNextGcd && !HasAmplifierRoom(followingWindowEnd) &&
                ActionReady(spender) && InActionRange(spender) &&
                Services.ActionRequestIPC.ActionRequestIPCProvider.GetArtificialCooldown(ActionType.Action, Amplifier) <= 0)
                return AmplifierPlan.MakeRoom;

            return PolyglotStacks == 1 ? AmplifierPlan.SaveLast : AmplifierPlan.Normal;
        }

        if (cooldown <= 0 && !ActionReady(Amplifier) ||
            !HasBattleTarget() || !InActionRange(spender) || !ActionReady(spender))
            return AmplifierPlan.Normal;

        if (!HasAmplifierRoom(nextWindowEnd))
            return AmplifierPlan.MakeRoom;

        // Don't chain reserved spenders if the previous weave was missed.
        return JustUsed(spender, gcd + BaseActionQueue)
            ? AmplifierPlan.Normal
            : AmplifierPlan.CreateWeave;
    }

    private static unsafe uint WithAmplifierWeave(uint action, uint spender, AmplifierPlan plan)
    {
        if (plan != AmplifierPlan.CreateWeave || action == All.Cease)
            return action;

        // Keep a natural weave (e.g. Paradox, Despair or a Triplecast spell) when possible.
        float cast = ActionManager.GetAdjustedCastTime(ActionType.Action, action) / 1000f;
        return cast + BaseAnimationLock >= GCD ? spender : action;
    }

    #endregion

    #region ST Weaves

    private static bool UseLeyLines(
        int minCharges = 1,
        bool allowMoving = true,
        double timeStillSeconds = 2.5,
        int hpThreshold = 0) =>
        ActionReady(LeyLines) && !LocalPlayer.HasStatus(Buffs.LeyLines) &&
        !JustUsed(LeyLines) &&
        GetRemainingCharges(LeyLines) > minCharges &&
        (allowMoving || !IsMoving() && TimeStoodStill > TimeSpan.FromSeconds(timeStillSeconds)) &&
        GetTargetHPPercent() > hpThreshold;

    // Keep checking the bridge in the GCD queue, after the weave window closes.
    private static bool CanBridgeManafont => WasLastSpell(Despair) || WasLastSpell(HighThunder);

    private static bool CanBridgeWithXenoglossy(bool usePolyglot) =>
        usePolyglot && HasPolyglot && ActionReady(Xenoglossy) && InActionRange(Xenoglossy);

    private static bool UsedSpellAfter(uint previousSpell, uint spell, float gcd)
    {
        if (!WasLastSpell(spell) || !JustUsedOn(spell, CurrentTarget, gcd + BaseActionQueue) ||
            !JustUsed(previousSpell, 2 * gcd + BaseActionQueue))
            return false;

        // Only consecutive spells count. An intervening ability doesn't break the pair.
        var actions = ActionWatching.CombatActions;
        int spells = 0;
        for (int i = actions.Count - 1; i >= 0; i--)
        {
            var (id, type) = actions[i];
            if (type != ActionType.Action || id.ActionAttackType() != ActionWatching.ActionAttackType.Spell)
                continue;

            if (++spells == 2)
                return id == previousSpell;
        }
        return false;
    }

    private static bool TryExtendedManafont(ref uint actionID, bool advanced)
    {
        // Only extend a finished fire line. Never displace Fire IV, Paradox or Flare Star.
        if (MP.Cur is < 800 or >= 1600 || AstralFireStacks != 3 || AstralSoulStacks != 0 ||
            !HasPolyglot || !TraitLevelChecked(Traits.EnhancedAstralFire) ||
            Service.Configuration.MaximumWeavesPerWindow == 0 ||
            advanced && (!BLM_ST_ManafontExtendedBridge || !IsEnabled(Preset.BLM_ST_Manafont)))
            return false;

        // After the first Xeno, reserve the remaining stack for after Thunder rather
        // than spending it immediately in Simple mode. No sequence state is latched.
        bool afterXeno = WasLastSpell(Xenoglossy);
        if (!afterXeno && PolyglotStacks < 2)
            return false;

        float gcd = GCD;
        float lead = Math.Max(RemainingGCD, AnimationLock);
        float cooldown = GetCooldownRemainingTime(Manafont);
        // Xeno -> Despair -> High Thunder -> Xeno -> Manafont. The shorter
        // bridge already covers a cooldown that fits one spell sooner.
        // Compare at the game's millisecond resolution so a boundary isn't shifted
        // by floating-point subtraction of the queue lead.
        int slots = afterXeno ? 3 : 4;
        float recastMs = MathF.Round(gcd * 1000);
        float weaveEndMs = MathF.Round((cooldown - lead + BaseAnimationLock) * 1000);
        if (weaveEndMs < (slots - 1) * recastMs || weaveEndMs >= slots * recastMs ||
            !ActionLearned(Manafont) ||
            Services.ActionRequestIPC.ActionRequestIPCProvider.GetArtificialCooldown(ActionType.Action, Manafont) > 0)
            return false;

        if (!ActionReady(Despair) || !InActionRange(Despair) || !ActionReady(Xenoglossy) ||
            !InActionRange(Xenoglossy) || !InActionRange(HighThunder) ||
            afterXeno && !JustUsedOn(Xenoglossy, CurrentTarget, gcd + BaseActionQueue))
            return false;

        var due = afterXeno ? ThunderTiming.NextGcd : ThunderTiming.InTwoGcds;
        if (SingleTargetThunder(advanced, forecastManafont: true) != due)
            return false;

        actionID = afterXeno ? Despair : Xenoglossy;
        return true;
    }

    private static bool UseManafont(
        ref uint actionID,
        bool canWeave,
        bool amplify,
        bool usePolyglot = true,
        bool advanced = false)
    {
        int weaveLimit = Service.Configuration.MaximumWeavesPerWindow;
        if (weaveLimit == 0 || !ActionLearned(Manafont))
            return false;

        bool ready = ActionReady(Manafont);
        if (canWeave && ready)
        {
            actionID = Manafont;
            return true;
        }

        float cooldown = GetCooldownRemainingTime(Manafont);
        if (!ready && (cooldown <= 0 || Services.ActionRequestIPC.ActionRequestIPCProvider.GetArtificialCooldown(ActionType.Action, Manafont) > 0))
            return false;

        // Keep the current weave free if Manafont will fit. Don't spend a GCD just to wait.
        float remaining = RemainingGCD;
        float weaveEnd = cooldown + BaseAnimationLock;
        if (canWeave && weaveEnd < remaining)
        {
            if (amplify && CanWeave(2 * BaseAnimationLock, weaveLimit - 1))
                return false;

            actionID = All.Cease;
            return true;
        }

        float gcd = GCD;
        float nextWindowEnd = remaining + gcd;
        if (amplify || weaveEnd >= nextWindowEnd + gcd || !HasBattleTarget())
            return false;

        if (WasLastSpell(Despair))
        {
            // The manual timer can still be above its threshold during Despair's
            // weave. Only project it to the reserved Thunder slot after Xeno.
            bool projectManual = advanced && !BLM_ST_ThunderAuto && BLM_ST_ManafontExtendedBridge &&
                                 UsedSpellAfter(Xenoglossy, Despair, gcd);
            if (SingleTargetThunder(advanced, projectManual) == ThunderTiming.Now)
            {
                uint thunder = OriginalHook(Thunder);
                if (InActionRange(thunder) && (weaveEnd < nextWindowEnd ||
                    thunder == HighThunder && CanBridgeWithXenoglossy(usePolyglot)))
                {
                    actionID = thunder;
                    return true;
                }
            }
        }
        else if (advanced && !IsEnabled(Preset.BLM_ST_Thunder) || !UsedSpellAfter(Despair, HighThunder, gcd))
            return false;

        // Recheck the remaining window and stack after Thunder; never chain Xenoglossies.
        if (weaveEnd >= nextWindowEnd || !CanBridgeWithXenoglossy(usePolyglot))
            return false;

        actionID = Xenoglossy;
        return true;
    }

    private static bool UseEndOfFireWeave(
        ref uint actionID,
        bool useSwiftcast = true,
        bool useTriplecast = true,
        bool triplecastIgnoreLeyLines = true,
        bool triplecastRequireChargeReserve = false,
        bool useTranspose = true,
        bool transposeIncludeLowMp = false,
        uint fallbackWhenNoTranspose = 0)
    {
        if (useSwiftcast &&
            ActionReady(Role.Swiftcast) && JustUsed(Despair) &&
            GetCooldownRemainingTime(Manafont) > GCD &&
            !LocalPlayer.HasStatus(Buffs.Triplecast) &&
            InActionRange(Fire) && HasBattleTarget())
        {
            actionID = Role.Swiftcast;
            return true;
        }

        if (useTriplecast &&
            ActionReady(Triplecast) && IsOnCooldown(Role.Swiftcast) &&
            !LocalPlayer.HasStatus(Role.Buffs.Swiftcast) && !LocalPlayer.HasStatus(Buffs.Triplecast) &&
            InActionRange(Fire) && HasBattleTarget() &&
            (triplecastIgnoreLeyLines || !LocalPlayer.HasStatus(Buffs.LeyLines)) &&
            (!triplecastRequireChargeReserve || HasTriplecastChargesForMovement()) &&
            JustUsed(Despair) && !JustUsed(Triplecast) && !JustUsed(Manafont))
        {
            actionID = Triplecast;
            return true;
        }

        // Transpose loses the fast opposite-element cast. The instant must
        // still be available when Blizzard III starts, not just during the weave.
        float nextGcd = RemainingGCD;
        if (useTranspose &&
            ActionReady(Transpose) &&
            (LocalPlayer.Status(Role.Buffs.Swiftcast).RemainingTimeOrZero() > nextGcd ||
             LocalPlayer.Status(Buffs.Triplecast).RemainingTimeOrZero() > nextGcd ||
             transposeIncludeLowMp && !ActionLearned(Fire3) && MP.Cur < MP.FireI))
        {
            actionID = Transpose;
            return true;
        }

        if (fallbackWhenNoTranspose != 0 && !ActionReady(Transpose))
        {
            actionID = fallbackWhenNoTranspose;
            return true;
        }

        return false;
    }

    private static bool ThunderBeforeTranspose(bool advanced)
    {
        if (!WasLastSpell(Paradox) || UmbralIceStacks != 3 || OriginalHook(Thunder) != HighThunder ||
            SingleTargetThunder(advanced) != ThunderTiming.Now || !InActionRange(HighThunder))
            return false;

        // Keep the normal spender priority and don't compete for Amplifier's next weave.
        if ((!advanced || IsEnabled(Preset.BLM_ST_UsePolyglot)) && OvercapPolyglotProtection)
            return false;

        return advanced && !IsEnabled(Preset.BLM_ST_Amplifier) ||
               GetCooldownRemainingTime(Amplifier) + BaseAnimationLock >= RemainingGCD + GCD;
    }

    private static bool UseIceWeave(
        ref uint actionID,
        bool useTranspose = true,
        bool useSwiftcast = true,
        bool useTriplecast = false,
        bool triplecastIgnoreLeyLines = true,
        bool triplecastRequireChargeReserve = false,
        bool advanced = false)
    {
        if (!IsInIcePhase)
            return false;

        if (useTranspose && MP.Full && !NeedsUmbralHearts &&
            (JustUsed(Paradox) || UsedSpellAfter(Paradox, HighThunder, GCD)) && ActionReady(Transpose))
        {
            // Spend an already-due Thunderhead before the swap grants a fresh one.
            // After High Thunder, Paradox can be older than JustUsed's usual three seconds.
            actionID = ThunderBeforeTranspose(advanced) ? HighThunder : Transpose;
            return true;
        }

        if (ActionReady(Blizzard3) && UmbralIceStacks < 3)
        {
            if (useSwiftcast &&
                ActionReady(Role.Swiftcast) && !LocalPlayer.HasStatus(Buffs.Triplecast) &&
                HasBattleTarget() && InActionRange(Blizzard))
            {
                actionID = Role.Swiftcast;
                return true;
            }

            if (useTriplecast &&
                ActionReady(Triplecast) && IsOnCooldown(Role.Swiftcast) &&
                HasBattleTarget() && InActionRange(Blizzard) && !JustUsed(Triplecast) &&
                !LocalPlayer.HasStatus(Role.Buffs.Swiftcast) && !LocalPlayer.HasStatus(Buffs.Triplecast) &&
                (triplecastIgnoreLeyLines || !LocalPlayer.HasStatus(Buffs.LeyLines)) &&
                (!triplecastRequireChargeReserve || HasTriplecastChargesForMovement()) &&
                JustUsed(Despair) && !JustUsed(Manafont))
            {
                actionID = Triplecast;
                return true;
            }
        }

        return false;
    }

    private static bool UseManaward(
        int hpThreshold = 60,
        bool simpleLogic = true,
        int triggerMode = 0,
        bool soloOption = false) =>
        ActionReady(Manaward) && !LocalPlayer!.HasShield() &&
        (simpleLogic
            ? PlayerHealthPercentageHp() < hpThreshold && !IsInParty() || GroupDamageIncoming()
            : triggerMode == 0 && PlayerHealthPercentageHp() <= hpThreshold && GroupDamageIncoming() ||
              (triggerMode == 1 || triggerMode == 0 && soloOption && !IsInParty()) &&
              PlayerHealthPercentageHp() <= hpThreshold ||
              triggerMode == 2 && GroupDamageIncoming());

    private static bool UseAddle() =>
        Role.CanAddle() && GroupDamageIncoming();

    #endregion

    #region ST GCD Utilities

    private static bool UseScathe() =>
        IsMoving() && !ActionLearned(Triplecast) && ActionReady(Scathe);

    private static bool UsePolyglotOvercap() =>
        OvercapPolyglotProtection;

    private static bool UseMovementGcd(ref uint actionID, bool useConfiguredPriority = false, bool finishFlare = false)
    {
        if (!IsMoving() || !InCombat() || !HasBattleTarget() || !InActionRange(Fire))
            return false;

        if (useConfiguredPriority)
        {
            foreach(int priority in BLM_ST_MovementPriority.OrderBy(x => x))
            {
                int index = BLM_ST_MovementPriority.IndexOf(priority);
                if (finishFlare && index == MovementDespair)
                    continue;
                if (TryMovementAction(index, ref actionID))
                    return true;
            }

            return false;
        }

        if (ActionReady(Triplecast) &&
            !LocalPlayer.HasStatus(Buffs.Triplecast) &&
            !LocalPlayer.HasStatus(Role.Buffs.Swiftcast) &&
            !LocalPlayer.HasStatus(Buffs.LeyLines) &&
            !JustUsed(Triplecast))
        {
            actionID = Triplecast;
            return true;
        }

        if (ActionLearned(Paradox) &&
            IsInFirePhase && IsParadoxActive &&
            MP.Cur >= MP.FireParadox &&
            !LocalPlayer.HasStatus(Buffs.Firestarter) &&
            !LocalPlayer.HasStatus(Buffs.Triplecast) &&
            !LocalPlayer.HasStatus(Role.Buffs.Swiftcast))
        {
            actionID = OriginalHook(Fire);
            return true;
        }

        if (ActionReady(Role.Swiftcast) &&
            !LocalPlayer.HasStatus(Buffs.Triplecast))
        {
            actionID = Role.Swiftcast;
            return true;
        }

        if (HasPolyglot &&
            !LocalPlayer.HasStatus(Buffs.Triplecast) &&
            !LocalPlayer.HasStatus(Role.Buffs.Swiftcast))
        {
            actionID = PolyglotSpell;
            return true;
        }

        return false;
    }

    #endregion

    #region AoE Weaves

    private static bool UseAoETriplecastMovement() =>
        IsMoving() && InCombat() &&
        InActionRange(Fire2) && HasBattleTarget() &&
        ActionReady(Triplecast) &&
        !LocalPlayer.HasStatus(Buffs.Triplecast) &&
        !JustUsed(Triplecast);

    private static bool UseAoEManafont() =>
        ActionReady(Manafont) && IsEndOfFirePhase;

    private static bool UseAoETranspose() =>
        ActionReady(Transpose) && (IsEndOfFirePhase || IsEndOfIcePhaseAoE);

    #endregion

    #region AoE GCDs

    private static (int Count, IGameObject? Secondary) AoETargets()
    {
        if (!HasBattleTarget() || CurrentTarget is not { } primary)
            return default;

        // Freeze, Foul and High Thunder II share a target-centred 5y circle.
        // Only distinguish one, two or three-plus enemies, without retargeting.
        int count = 0;
        bool includesPrimary = false;
        IGameObject? secondary = null;
        foreach (var enemy in EnemiesInRange(Freeze, primary))
        {
            if (++count == 3)
                return (count, null);

            if (enemy.GameObjectId == primary.GameObjectId)
                includesPrimary = true;
            else
                secondary = enemy;
        }

        return (count, includesPrimary ? secondary : null);
    }

    private static uint AoEThunderSpell(int targets, IGameObject? secondary)
    {
        uint spell = OriginalHook(targets == 1 ? Thunder : Thunder2);
        if (spell != HighThunder2 || secondary?.Status(Debuffs.HighThunder) is not { } dot)
            return spell;

        // Check our own DoT at cast time, not when the button is first queried.
        const float protectSeconds = 12f;
        return dot.RemainingTimeOrZero() >= protectSeconds + Math.Max(RemainingGCD, AnimationLock)
            ? HighThunder
            : spell;
    }

    private static uint AoEGcd(bool useAmplifier, bool advanced)
    {
        bool useTranspose = !advanced || IsEnabled(Preset.BLM_AoE_Transpose);
        bool usePolyglot = HasPolyglot && (!advanced || IsEnabled(Preset.BLM_AoE_UsePolyglot));
        bool useThunder = (!advanced || IsEnabled(Preset.BLM_AoE_Thunder)) && LocalPlayer.HasStatus(Buffs.Thunderhead);

        var (targets, secondary) = usePolyglot || useThunder || IsInIcePhase ? AoETargets() : default;
        uint spender = targets == 1 ? PolyglotSpell : Foul;
        AmplifierPlan plan = useAmplifier && usePolyglot ? PlanAmplifier(spender) : AmplifierPlan.Normal;
        bool canSpend = usePolyglot && ActionReady(spender);
        if (plan == AmplifierPlan.MakeRoom || canSpend && OvercapPolyglotProtection)
            return spender;

        uint thunder = useThunder ? AoEThunderSpell(targets, secondary) : 0;
        var timing = useThunder ? AoEThunderTiming(thunder, advanced ? BLM_AoE_ThunderHP : 0) : ThunderTiming.NotDue;
        if (timing == ThunderTiming.Now)
            return thunder;

        bool iceFiller = IsInIcePhase && (IsEndOfIcePhaseAoE || JustUsedFreezeOrBlizzard);
        bool paradox = iceFiller && IsParadoxActive && (!advanced || IsEnabled(Preset.BLM_AoE_ParadoxFiller));
        // Spend the Ice Paradox before the last discretionary Polyglot so it
        // can bridge a later short Transpose window. Overcap takes priority above.
        if (canSpend && plan != AmplifierPlan.SaveLast && (iceFiller || IsEndOfFirePhase) &&
            (!paradox || !useTranspose || PolyglotStacks > 1 || plan == AmplifierPlan.CreateWeave))
            return spender;

        if (paradox)
            return OriginalHook(Blizzard);

        uint action = 0;
        if (IsInFirePhase && UseAoEFirePhaseGcd(ref action,
                !advanced || IsEnabled(Preset.BLM_AoE_Triplecast),
                advanced ? BLM_AoE_TriplecastHoldCharges : 0, useTranspose, !useTranspose))
            return WithAmplifierWeave(action, spender, plan);

        if (IsInIcePhase && UseAoEIcePhaseGcd(ref action, targets, useTranspose,
                !advanced || IsEnabled(Preset.BLM_AoE_Blizzard4Sub), timing, thunder))
            return WithAmplifierWeave(action, spender, plan);

        return OriginalHook(Blizzard2);
    }

    private static bool UseAoEFirePhaseGcd(
        ref uint actionID,
        bool useTriplecast = true,
        int triplecastHoldCharges = 0,
        bool useTranspose = true,
        bool useBlizzard2Fallback = false)
    {
        if (CanFlareStar())
        {
            actionID = FlareStar;
            return true;
        }

        if (ActionReady(Fire2) && !TraitLevelChecked(Traits.UmbralHeart))
        {
            actionID = OriginalHook(Fire2);
            return true;
        }

        if (useTriplecast &&
            !LocalPlayer.HasStatus(Buffs.Triplecast) && ActionReady(Triplecast) &&
            HasBattleTarget() && InActionRange(Fire2) && !JustUsed(Triplecast) &&
            GetRemainingCharges(Triplecast) > triplecastHoldCharges &&
            IsUmbralHeartCapped && GetCooldownRemainingTime(Manafont) > GCD * 3)
        {
            actionID = Triplecast;
            return true;
        }

        if (ActionReady(Flare))
        {
            actionID = Flare;
            return true;
        }

        if (useBlizzard2Fallback &&
            ActionLearned(Blizzard2) &&
            TraitLevelChecked(Traits.AspectMasteryIII) &&
            !TraitLevelChecked(Traits.UmbralHeart))
        {
            actionID = OriginalHook(Blizzard2);
            return true;
        }

        if (useTranspose && ActionReady(Transpose) && MP.Cur < MP.FireAoE)
        {
            actionID = Transpose;
            return true;
        }

        return false;
    }

    private static bool UseAoEIcePhaseGcd(
        ref uint actionID, int targets, bool useTranspose, bool useBlizzard4Sub,
        ThunderTiming timing, uint thunder)
    {
        // After learning Umbral Heart, even a full MP bar only buys one Flare without hearts.
        if (IsUmbralHeartCapped ||
            MP.Cur >= 5000 && ActionLearned(Flare) && !TraitLevelChecked(Traits.UmbralHeart) ||
            MP.Full && !ActionLearned(Flare))
        {
            if (useTranspose && ActionReady(Transpose))
            {
                actionID = Transpose;
                return true;
            }

            // At fast GCDs the next cast can come up just before Transpose.
            // Prefer a near-due DoT or the imminent swap to a redundant refill.
            if (useTranspose && IsEndOfIcePhaseAoE && HasBattleTarget())
            {
                float cooldown = GetCooldownRemainingTime(Transpose);
                if (cooldown > 0 && Services.ActionRequestIPC.ActionRequestIPCProvider.GetArtificialCooldown(ActionType.Action, Transpose) <= 0)
                {
                    if (timing == ThunderTiming.NextGcd && cooldown + BaseAnimationLock >= RemainingGCD)
                    {
                        actionID = thunder;
                        return true;
                    }

                    if (cooldown <= RemainingGCD + BaseAnimationLock)
                    {
                        actionID = Transpose;
                        return true;
                    }
                }
            }

            if (!useTranspose &&
                ActionLearned(Fire2) &&
                TraitLevelChecked(Traits.AspectMasteryIII))
            {
                actionID = OriginalHook(Fire2);
                return true;
            }
        }

        if (ActionReady(Freeze))
        {
            actionID = (targets == 1 || targets == 2 && useBlizzard4Sub) && ActionReady(Blizzard4)
                ? Blizzard4
                : Freeze;
            return true;
        }

        if (!ActionReady(Freeze) && ActionLearned(Blizzard2))
        {
            actionID = OriginalHook(Blizzard2);
            return true;
        }

        return false;
    }

    #endregion

    #region Movement Prio

    private const int MovementDespair = 0;
    private const int MovementTriplecast = 1;
    private const int MovementParadox = 2;
    private const int MovementSwiftcast = 3;
    private const int MovementXenoglossy = 4;
    private const int MovementFire3 = 5;
    private const int MovementScathe = 6;

    private static bool HasTriplecastChargesForMovement() =>
        !BLM_ST_MovementOption[MovementTriplecast] ||
        GetRemainingCharges(Triplecast) > BLM_ST_TriplecastMovementCharges;

    private static (uint Action, Preset Preset, Func<bool> Logic)[]
        PrioritizedMovement =>
    [
        (Despair, Preset.BLM_ST_Movement,
            () => BLM_ST_MovementOption[MovementDespair] &&
                  ActionReady(Despair) &&
                  TraitLevelChecked(Traits.EnhancedAstralFire) &&
                  IsInFirePhase && MP.Cur is >= 800 and < 1500 &&
                  !LocalPlayer.HasStatus(Buffs.Triplecast) &&
                  !LocalPlayer.HasStatus(Role.Buffs.Swiftcast)),

        (Triplecast, Preset.BLM_ST_Movement,
            () => BLM_ST_MovementOption[MovementTriplecast] &&
                  ActionReady(Triplecast) &&
                  !LocalPlayer.HasStatus(Buffs.Triplecast) &&
                  !LocalPlayer.HasStatus(Role.Buffs.Swiftcast) &&
                  !LocalPlayer.HasStatus(Buffs.LeyLines) &&
                  !JustUsed(Triplecast)),

        (OriginalHook(Fire), Preset.BLM_ST_Movement,
            () => BLM_ST_MovementOption[MovementParadox] &&
                  ActionReady(OriginalHook(Paradox)) &&
                  IsInFirePhase && IsParadoxActive &&
                  MP.Cur >= MP.FireParadox &&
                  !LocalPlayer.HasStatus(Buffs.Firestarter) &&
                  !LocalPlayer.HasStatus(Buffs.Triplecast) &&
                  !LocalPlayer.HasStatus(Role.Buffs.Swiftcast)),

        (Role.Swiftcast, Preset.BLM_ST_Movement,
            () => BLM_ST_MovementOption[MovementSwiftcast] &&
                  ActionReady(Role.Swiftcast) &&
                  !LocalPlayer.HasStatus(Buffs.Triplecast)),

        (Xenoglossy, Preset.BLM_ST_Movement,
            () => BLM_ST_MovementOption[MovementXenoglossy] &&
                  ActionReady(Xenoglossy) &&
                  HasPolyglot &&
                  !LocalPlayer.HasStatus(Buffs.Triplecast) &&
                  !LocalPlayer.HasStatus(Role.Buffs.Swiftcast)),

        (Fire3, Preset.BLM_ST_Movement,
            () => BLM_ST_MovementOption[MovementFire3] &&
                  ActionReady(Fire3) &&
                  IsInFirePhase &&
                  LocalPlayer.HasStatus(Buffs.Firestarter) &&
                  !LocalPlayer.HasStatus(Buffs.Triplecast) &&
                  !LocalPlayer.HasStatus(Role.Buffs.Swiftcast)),

        (Scathe, Preset.BLM_ST_Movement,
            () => BLM_ST_MovementOption[MovementScathe] &&
                  ActionReady(Scathe) &&
                  !LocalPlayer.HasStatus(Buffs.Triplecast) &&
                  !LocalPlayer.HasStatus(Role.Buffs.Swiftcast))
    ];

    private static bool TryMovementAction(int index, ref uint actionID)
    {
        uint action = PrioritizedMovement[index].Action;
        if (!(ActionReady(action) && ActionLearned(action) && PrioritizedMovement[index].Logic()))
            return false;

        actionID = action;
        return true;
    }

    #endregion

    #region Openers

    // Fire III also needs a live cast-time check as Ley Lines or instant-cast effects change.
    private static unsafe bool ReadyToPrecastFire3() =>
        !BLM_Opener_PrepullBlock || InCombat() || PartyInCombat() ||
        CountdownActive && CountdownRemaining <= ActionManager.GetAdjustedCastTime(ActionType.Action, Fire3) / 1000f;

    private static bool TryOpenerSequence(ref uint actionID)
    {
        var opener = Opener();
        // A hotbar lookup can advance past Cease before Fire III is sent.
        // Re-arm the hold if haste changes or the countdown is cancelled.
        if (opener.OpenerStep == 2 && !ReadyToPrecastFire3() && opener.CurrentState == OpenerState.OpenerReady)
            opener.ResetOpener(stayReady: true);

        var next = actionID;
        if (!opener.FullOpener(ref next))
            return false;

        if (opener is BLMLevel100Opener endgame && endgame.ShouldInsertThunder(next))
            next = HighThunder; // Leave the displaced spell pending until it actually lands.

        if (next == FlareStar && !CanFlareStar())
        {
            // Gauge updates can follow the spell effect. Decide only when the next GCD can queue.
            if (RemainingGCD > BaseActionQueue)
                next = All.Cease;
            else if (IsInFirePhase && ActionReady(Fire4))
                next = Fire4; // Keep the Flare Star step pending until the gauge is full.
            else
            {
                opener.CurrentState = OpenerState.FailedOpener;
                return false;
            }
        }

        actionID = next;
        return true;
    }

    internal static WrathOpener Opener()
    {
        if (Lvl70.LevelChecked)
            return Lvl70;

        if (Lvl80.LevelChecked)
            return Lvl80;

        if (Lvl90.LevelChecked)
            return Lvl90;

        if (StandardOpener.LevelChecked &&
            BLM_SelectedOpener == 0)
            return StandardOpener;

        if (FlareOpener.LevelChecked &&
            BLM_SelectedOpener == 1)
            return FlareOpener;

        return WrathOpener.Dummy;
    }

    private static readonly BLMSyncedOpener Lvl70 = new(70);
    private static readonly BLMSyncedOpener Lvl80 = new(80);
    private static readonly BLMLvl90Opener Lvl90 = new();
    internal static BLMStandardOpener StandardOpener = new();
    internal static BLMFlareOpener FlareOpener = new();

    internal abstract class BLMOpenerBase : WrathOpener
    {
        public override int MinOpenerLevel => 100;
        public override int MaxOpenerLevel => 100;

        public override Preset Preset => Preset.BLM_ST_Opener;

        // The level 100 sequences depend on these spells actually building or spending stacks.
        internal override bool RequiresActionEffect(uint actionId) =>
            MinOpenerLevel == 100 && actionId is Fire4 or Flare or FlareStar or Blizzard4;

        internal override UserData ContentCheckConfig => BLM_Balance_Content;
        internal override bool IncludePot => BLM_Opener_Potion;

        protected static bool SkipTriplecast(int casts)
        {
            // Manual weaves can spend the last charge after the opener starts.
            if (GetRemainingCharges(Triplecast) == 0)
                return true;

            var buff = LocalPlayer.Status(Buffs.Triplecast);
            if (buff.Stacks < casts)
                return false;

            // Each stack is consumed when its spell starts, not when the GCD ends.
            float lastCastStart = Math.Max(RemainingGCD, AnimationLock) + (casts - 1) * GCD;
            return buff.RemainingTimeOrZero() > lastCastStart;
        }

        public override List<(int[] Steps, Func<bool> Condition)> SkipSteps { get; set; } =
        [
            ([1], ReadyToPrecastFire3),
            ([8], () => HasStatusEffect(Buffs.LeyLines))
        ];

        public override List<int> DelayedWeaveSteps { get; set; } = [8];

        public override bool HasCooldowns() =>
            MP.Full &&
            IsOffCooldown(Manafont) &&
            GetRemainingCharges(Triplecast) >= 1 &&
            GetRemainingCharges(LeyLines) >= 1 &&
            IsOffCooldown(Role.Swiftcast) &&
            (MinOpenerLevel < 86 || IsOffCooldown(Amplifier));
    }

    private sealed class BLMSyncedOpener : BLMOpenerBase
    {
        public override int MinOpenerLevel { get; }
        public override int MaxOpenerLevel => MinOpenerLevel;

        public override bool HasCooldowns() =>
            !IsInFirePhase && !IsInIcePhase && base.HasCooldowns();

        public override List<Func<uint>> OpenerActions { get; set; }

        public BLMSyncedOpener(int level)
        {
            MinOpenerLevel = level;
            SkipSteps.Add(([5], static () => SkipTriplecast(3)));

            // Triplecast covers three Fire IVs; Swiftcast makes the Manafont weave instant.
            OpenerActions =
            [
                () => All.Cease, // 1
                () => Fire3, // 2
                () => Fire4, // 3
                () => Thunder3, // 4
                () => Triplecast, // 5
                () => Fire4, // 6
                () => Items.UseItem(Items.GetStrongestPotionRow(Items.PotionType.Int)), // 7
                () => LeyLines, // 8
                () => Fire4, // 9
                () => Fire4, // 10
                () => Role.Swiftcast, // 11
                () => level == 70 ? Fire4 : Despair, // 12
                () => Manafont, // 13
                () => Fire4, // 14
                () => Fire4, // 15
                () => Fire4, // 16
                () => Fire4, // 17
                () => Fire4, // 18
                () => Fire4, // 19
                () => Fire4, // 20
                () => Thunder3 // 21
            ];

            if (level == 80)
                OpenerActions.Add(() => Despair);

            OpenerActions.Add(() => Blizzard3);
            OpenerActions.Add(() => Blizzard4);
            // Natural Polyglot can arrive after the ice phase at high spell speeds.
            OpenerActions.Add(() => HasPolyglot ? PolyglotSpell : Fire3);
        }
    }

    private sealed class BLMLvl90Opener : BLMOpenerBase
    {
        public BLMLvl90Opener() => SkipSteps.Add(([22], static () => SkipTriplecast(3)));

        public override int MinOpenerLevel => 90;
        public override int MaxOpenerLevel => 90;

        public override bool HasCooldowns() =>
            !IsInFirePhase && !IsInIcePhase && base.HasCooldowns();

        public override List<Func<uint>> OpenerActions { get; set; } =
        [
            () => All.Cease, // 1
            () => Fire3, // 2
            () => Thunder3, // 3
            () => Role.Swiftcast, // 4
            () => Amplifier, // 5
            () => Fire4, // 6
            () => Items.UseItem(Items.GetStrongestPotionRow(Items.PotionType.Int)), // 7
            () => LeyLines, // 8
            () => Fire4, // 9
            () => Fire4, // 10
            () => Fire4, // 11
            () => Despair, // 12
            () => Xenoglossy, // 13
            () => Manafont, // 14
            () => Fire4, // 15
            () => Fire4, // 16
            () => Fire4, // 17
            () => Paradox, // 18
            () => Fire4, // 19
            () => Fire4, // 20
            () => Thunder3, // 21
            () => Triplecast, // 22
            () => Fire4, // 23
            () => Despair, // 24
            () => Transpose, // 25
            () => Blizzard3, // 26
            () => Blizzard4, // 27
            () => Paradox, // 28
            () => Transpose, // 29
            () => Fire3 // 30 - Firestarter from the Astral Fire Paradox
        ];
    }

    internal abstract class BLMLevel100Opener : BLMOpenerBase
    {
        private const float SnapshotMargin = 0.30f;
        private bool movedThunder;

        protected BLMLevel100Opener() => SkipSteps.Add(([19], () => movedThunder));

        public override int OpenerStep
        {
            get => base.OpenerStep;
            set
            {
                if (value <= 1)
                    movedThunder = false;
                base.OpenerStep = value;
            }
        }

        public override void ProgressOpener(uint actionId, bool item = false, uint? effectSequence = null)
        {
            // Only a sent Thunder changes the script. Hotbar previews can change before the press.
            // The opening and handoff Thunders clear the flag; the early one replaces step 19.
            if (!item && effectSequence is null && actionId == HighThunder)
                movedThunder = OpenerStep is 17 or 18 && CurrentOpenerAction == Fire4 && BLM_Opener_DynamicThunder;

            base.ProgressOpener(actionId, item, effectSequence);
        }

        internal bool ShouldInsertThunder(uint next)
        {
            // After the first Flare Star: two Fire IV slots in Standard, one in Flare.
            // After the final Transpose: Standard ends in Paradox, Fire III; Flare in Fire III.
            bool second = !movedThunder && OpenerStep is 17 or 18 && next == Fire4;
            bool third = movedThunder && OpenerStep >= 32 && next is Paradox or Fire3;
            if (!(second || third) || !BLM_Opener_DynamicThunder ||
                !HasBattleTarget() || !LocalPlayer.HasStatus(Buffs.Thunderhead) || !ActionReady(HighThunder) ||
                JustUsedOn(HighThunder, CurrentTarget, 5f) || !CurrentTarget.CanApplyStatus(Debuffs.HighThunder))
                return false;

            float snapshotIn = Math.Max(RemainingGCD, AnimationLock) + SnapshotMargin;
            if (second)
                return Bursting.LastRaidBuffGcd(snapshotIn, GCD);

            // Refresh before the next instant only if waiting through it would risk a gap.
            return ThunderDebuffST.RemainingTimeOrZero() <= snapshotIn + GCD + ThunderApplicationDelay;
        }
    }

    internal class BLMStandardOpener : BLMLevel100Opener
    {
        // Blizzard III and IV are followed by instant Paradoxes.
        public BLMStandardOpener() => SkipSteps.Add(([27], static () => SkipTriplecast(2)));

        public override List<Func<uint>> OpenerActions { get; set; } =
        [
            () => All.Cease, // 1
            () => Fire3, // 2
            () => HighThunder, // 3
            () => Role.Swiftcast, // 4
            () => Amplifier, // 5
            () => Fire4, // 6
            () => Items.UseItem(Items.GetStrongestPotionRow(Items.PotionType.Int)), // 7
            () => LeyLines, // 8
            () => Fire4, // 9
            () => Fire4, // 10
            () => Fire4, // 11
            () => Fire4, // 12
            () => Xenoglossy, // 13
            () => Manafont, // 14
            () => Fire4, // 15
            () => FlareStar, // 16
            () => Fire4, // 17
            () => Fire4, // 18
            () => HighThunder, // 19
            () => Fire4, // 20
            () => Fire4, // 21
            () => Fire4, // 22
            () => Fire4, // 23
            () => FlareStar, // 24
            () => Despair, // 25
            () => Transpose, // 26
            () => Triplecast, // 27
            () => Blizzard3, // 28
            () => Blizzard4, // 29
            () => Paradox, // 30
            () => Transpose, // 31
            () => Paradox, // 32
            () => Fire3 // 33
        ];
    }

    internal class BLMFlareOpener : BLMLevel100Opener
    {
        public BLMFlareOpener() => SkipSteps.Add(([24], static () => SkipTriplecast(3)));

        public override List<Func<uint>> OpenerActions { get; set; } =
        [
            () => All.Cease, // 1
            () => Fire3, // 2
            () => HighThunder, // 3
            () => Role.Swiftcast, // 4
            () => Amplifier, // 5
            () => Fire4, // 6
            () => Items.UseItem(Items.GetStrongestPotionRow(Items.PotionType.Int)), // 7
            () => LeyLines, // 8
            () => Fire4, // 9
            () => Xenoglossy, // 10
            () => Fire4, // 11
            () => Fire4, // 12
            () => Despair, // 13
            () => Manafont, // 14
            () => Fire4, // 15
            () => Fire4, // 16
            () => FlareStar, // 17
            () => Fire4, // 18
            () => HighThunder, // 19
            () => Fire4, // 20
            () => Fire4, // 21
            () => Fire4, // 22
            () => Paradox, // 23
            () => Triplecast, // 24
            () => Flare, // 25
            () => FlareStar, // 26
            () => Transpose, // 27
            () => Blizzard3, // 28
            () => Blizzard4, // 29
            () => Paradox, // 30
            () => Transpose, // 31
            () => Fire3 // 32
        ];
    }

  #endregion

    #region Gauge

    private static BLMGauge Gauge => GetJobGauge<BLMGauge>();

    private static bool IsInFirePhase => Gauge.InAstralFire;

    private static byte AstralFireStacks => Gauge.AstralFireStacks;

    private static bool IsInIcePhase => Gauge.InUmbralIce;

    private static byte UmbralIceStacks => Gauge.UmbralIceStacks;

    private static byte UmbralHearts => Gauge.UmbralHearts;

    private static bool IsParadoxActive => Gauge.IsParadoxActive;

    private static int AstralSoulStacks => Gauge.AstralSoulStacks;

    private static byte PolyglotStacks => Gauge.PolyglotStacks;

    private static int PolyglotTimer => Gauge.EnochianTimer / 1000;

    private static class MP
    {
        private static unsafe uint Max => Player.Character->MaxMana;

        internal static bool Full => Max == Cur;

        internal static unsafe uint Cur => Player.Character->Mana;

        internal static int FireI => GetResourceCost(OriginalHook(Fire));

        internal static int FireAoE => GetResourceCost(OriginalHook(Fire2));

        internal static int FireParadox => GetResourceCost(Paradox);
    }

    private static readonly FrozenDictionary<uint, ushort> ThunderList = new Dictionary<uint, ushort>
    {
        { Thunder, Debuffs.Thunder },
        { Thunder2, Debuffs.Thunder2 },
        { Thunder3, Debuffs.Thunder3 },
        { Thunder4, Debuffs.Thunder4 },
        { HighThunder, Debuffs.HighThunder },
        { HighThunder2, Debuffs.HighThunder2 }
    }.ToFrozenDictionary();

    private static float GCD => GetCooldown(OriginalHook(Fire)).CooldownTotal;

    #endregion

    #region ID's

    public const uint
        Fire = 141,
        Blizzard = 142,
        Thunder = 144,
        Fire2 = 147,
        Transpose = 149,
        Fire3 = 152,
        Thunder3 = 153,
        Blizzard3 = 154,
        AetherialManipulation = 155,
        Scathe = 156,
        Manaward = 157,
        Manafont = 158,
        Freeze = 159,
        Flare = 162,
        LeyLines = 3573,
        Blizzard4 = 3576,
        Fire4 = 3577,
        BetweenTheLines = 7419,
        Thunder4 = 7420,
        Triplecast = 7421,
        Foul = 7422,
        Thunder2 = 7447,
        Despair = 16505,
        UmbralSoul = 16506,
        Xenoglossy = 16507,
        Blizzard2 = 25793,
        HighFire2 = 25794,
        HighBlizzard2 = 25795,
        Amplifier = 25796,
        Paradox = 25797,
        HighThunder = 36986,
        HighThunder2 = 36987,
        FlareStar = 36989;

    // Debuff Pairs of Actions and Debuff
    public static class Buffs
    {
        public const ushort
            Firestarter = 165,
            LeyLines = 737,
            CircleOfPower = 738,
            Triplecast = 1211,
            AstralFire = 173, // Do not use, for translation only
            AstralFire2 = 174, // Do not use, for translation only
            AstralFire3 = 175, // Do not use, for translation only
            UmbralIce = 176, // Do not use, for translation only
            UmbralIce2 = 177, // Do not use, for translation only
            UmbralIce3 = 178, // Do not use, for translation only
            Thunderhead = 3870;
    }

    public static class Debuffs
    {
        public const ushort
            Thunder = 161,
            Thunder2 = 162,
            Thunder3 = 163,
            Thunder4 = 1210,
            HighThunder = 3871,
            HighThunder2 = 3872;
    }

    public static class Traits
    {
        public const uint
            UmbralHeart = 295,
            EnhancedPolyglot = 297,
            AspectMasteryIII = 459,
            EnhancedFoul = 461,
            EnhancedManafont = 463,
            Enochian = 460,
            EnhancedPolyglotII = 615,
            EnhancedAstralFire = 616;
    }

    #endregion
}
