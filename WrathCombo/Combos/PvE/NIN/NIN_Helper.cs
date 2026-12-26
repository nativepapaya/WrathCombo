using Dalamud.Game.ClientState.JobGauge.Types;
using ECommons.DalamudServices;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using WrathCombo.Combos.PvE.ALL;
using WrathCombo.Combos.PvE.Enums;
using WrathCombo.Core;
using WrathCombo.CustomComboNS;
using WrathCombo.CustomComboNS.Functions;
using WrathCombo.Data;
using WrathCombo.Extensions;
using static WrathCombo.Combos.PvE.NIN.Config;
using static WrathCombo.CustomComboNS.Functions.CustomComboFunctions;
namespace WrathCombo.Combos.PvE;

internal partial class NIN
{
    private static NINGauge gauge = GetJobGauge<NINGauge>();
    public static FrozenSet<uint> MudraSigns = [Ten, Chi, Jin, TenCombo, ChiCombo, JinCombo];
    public static FrozenSet<uint> NormalJutsus = [FumaShuriken, Raiton, Katon, Hyoton, Doton, Suiton, Huton, HyoshoRanryu, GokaMekkyaku, Rabbit];
    public static FrozenSet<uint> TCJJutsus = [TCJFumaShurikenChi, TCJFumaShurikenJin, TCJFumaShurikenTen, TCJRaiton, TCJKaton, TCJHyoton, TCJHuton, TCJSuiton, TCJDoton];
    public static bool DontCountForWeave(uint actionId) => actionId != Ninjutsu && !NormalJutsus.Contains(actionId) && !MudraSigns.Contains(actionId) && !TCJJutsus.Contains(actionId);
    internal static bool STSimpleMode => IsEnabled(Preset.NIN_ST_SimpleMode);
    internal static bool AoESimpleMode => IsEnabled(Preset.NIN_AoE_SimpleMode);

    #region Mudra Logic

    [Flags]
    public enum MudraFlags
    {
        None = 0,
        TenFirst = 1,
        ChiFirst = 2,
        JinFirst = 3,
        TenSecond = 4,
        ChiSecond = 8,
        JinSecond = 12,
        TenThird = 16,
        ChiThird = 32,
        JinThird = 48,
        Rabbit = 255
    }

    public static uint CurrentNinjutsu => OriginalHook(Ninjutsu);
    internal static bool InMudra => LocalPlayer.HasStatus(Buffs.Mudra);

    private static bool WaitingForMudraUpdate()
    {
        if (ActionWatching.AwaitingMudraEffect)
            return true;

        // An effect can arrive a frame before the corresponding status change.
        if (ActionWatching.TimeSinceLastAction.TotalSeconds >= BaseAnimationLock)
            return false;

        var last = ActionWatching.LastAction;
        return MudraSigns.Contains(last)
            ? MudraToBase(last) != MudraToBase(LastMudra) && !FailedJutsu
            : NormalJutsus.Contains(last) && InMudra;
    }

    private static bool TryNinjaSequence(ref uint actionID, MudraCasting mudra, bool onAoE, bool advanced)
    {
        if (WaitingForMudraUpdate())
        {
            actionID = All.Cease;
            return true;
        }

        if (advanced && !onAoE && IsEnabled(Preset.NIN_ST_AdvancedMode_BalanceOpener) &&
            TryOpenerSequence(ref actionID))
            return true;

        if (onAoE
                ? (!advanced || NIN_AoE_AdvancedMode_TenChiJin_Auto) && AoETenChiJin(ref actionID, advanced)
                : (!advanced || NIN_ST_AdvancedMode_TenChiJin_Auto) && STTenChiJin(ref actionID))
            return true;

        return (!advanced || IsEnabled(onAoE ? Preset.NIN_AoE_AdvancedMode_Ninjitsus : Preset.NIN_ST_AdvancedMode_Ninjitsus)) &&
               mudra.ContinueCurrentMudra(ref actionID);
    }

    private static bool TryOpenerSequence(ref uint actionID)
    {
        var opener = Opener();
        var next = actionID;
        if (!opener.FullOpener(ref next))
            return false;

        if (next != All.Cease)
        {
            bool afterSign = MudraSigns.Contains(opener.PreviousOpenerAction);
            if (InMudra)
            {
                var ready = JutsuFromFlags;
                if (ready == 0)
                    next = All.Cease;
                else if (next != ready && (ready == Rabbit || !afterSign || !MudraSigns.Contains(next) || MudraUsed(next)))
                {
                    // Never weave or start a second sequence on top of live signs.
                    opener.CurrentState = OpenerState.FailedOpener;
                    next = ready;
                }
            }
            else if (afterSign || NormalJutsus.Contains(next))
            {
                // The sequence expired. Resume the rotation instead of using an orphaned combo sign.
                opener.CurrentState = OpenerState.FailedOpener;
                return false;
            }
        }

        actionID = next;
        return true;
    }

    internal static MudraFlags Flags => LocalPlayer.HasStatus(Buffs.Mudra) ? (MudraFlags)LocalPlayer.Status(Buffs.Mudra).Param : LocalPlayer.HasStatus(Buffs.TenChiJin) ? (MudraFlags)LocalPlayer.Status(Buffs.TenChiJin).Param : MudraFlags.None;
    internal static MudraFlags FirstMudra => Flags & MudraFlags.JinFirst;
    internal static MudraFlags SecondMudra => Flags & MudraFlags.JinSecond;
    internal static MudraFlags ThirdMudra => Flags & MudraFlags.JinThird;

    internal static uint LastMudra
    {
        get
        {
            return ThirdMudra switch
            {
                not MudraFlags.None => ThirdMudra switch
                {
                    MudraFlags.TenThird => TenCombo,
                    MudraFlags.ChiThird => ChiCombo,
                    MudraFlags.JinThird => JinCombo,
                    _ => 0
                },

                _ => SecondMudra switch
                {
                    not MudraFlags.None => SecondMudra switch
                    {
                        MudraFlags.TenSecond => TenCombo,
                        MudraFlags.ChiSecond => ChiCombo,
                        MudraFlags.JinSecond => JinCombo,
                        _ => 0
                    },

                    _ => FirstMudra switch
                    {
                        MudraFlags.TenFirst => HasKassatsu ? TenCombo : Ten,
                        MudraFlags.ChiFirst => HasKassatsu ? ChiCombo : Chi,
                        MudraFlags.JinFirst => HasKassatsu ? JinCombo : Jin,
                        _ => 0
                    }
                }
            };
        }
    }

    internal static uint JutsuFromFlags
    {
        get
        {
            if (FailedJutsu || Flags == MudraFlags.Rabbit)
                return Rabbit;

            return ThirdMudra switch
            {
                not MudraFlags.None => ThirdMudra switch
                {
                    MudraFlags.TenThird => Huton,
                    MudraFlags.ChiThird => Doton,
                    MudraFlags.JinThird => Suiton,
                    _ => 0
                },

                _ => SecondMudra switch
                {
                    not MudraFlags.None => SecondMudra switch
                    {
                        MudraFlags.TenSecond => ActionLearned(GokaMekkyaku) && HasKassatsu ? GokaMekkyaku : Katon,
                        MudraFlags.ChiSecond => Raiton,
                        MudraFlags.JinSecond => ActionLearned(HyoshoRanryu) && HasKassatsu ? HyoshoRanryu : Hyoton,
                        _ => 0
                    },

                    _ => FirstMudra switch
                    {
                        MudraFlags.TenFirst => FumaShuriken,
                        MudraFlags.ChiFirst => FumaShuriken,
                        MudraFlags.JinFirst => FumaShuriken,
                        _ => 0
                    }
                }
            };
        }
    }

    internal static bool FailedJutsu =>
        (FirstMudra == MudraFlags.TenFirst ? 1 : 0) +
        (SecondMudra == MudraFlags.TenSecond ? 1 : 0) +
        (ThirdMudra == MudraFlags.TenThird ? 1 : 0) > 1
        ||
        (FirstMudra == MudraFlags.ChiFirst ? 1 : 0) +
        (SecondMudra == MudraFlags.ChiSecond ? 1 : 0) +
        (ThirdMudra == MudraFlags.ChiThird ? 1 : 0) > 1
        ||
        (FirstMudra == MudraFlags.JinFirst ? 1 : 0) +
        (SecondMudra == MudraFlags.JinSecond ? 1 : 0) +
        (ThirdMudra == MudraFlags.JinThird ? 1 : 0) > 1;

    internal static List<uint> UnusedJutsus
    {
        get
        {
            List<uint> output = [];
            if (FirstMudra != MudraFlags.TenFirst && SecondMudra != MudraFlags.TenSecond && ThirdMudra != MudraFlags.TenThird)
                output.Add(Ten);
            if (FirstMudra != MudraFlags.ChiFirst && SecondMudra != MudraFlags.ChiSecond && ThirdMudra != MudraFlags.ChiThird)
                output.Add(Chi);
            if (FirstMudra != MudraFlags.JinFirst && SecondMudra != MudraFlags.JinSecond && ThirdMudra != MudraFlags.JinThird)
                output.Add(Jin);

            return output;
        }
    }

    internal static bool MudraUsed(uint actionId) => MudraToBase(actionId) switch
    {
        Ten => FirstMudra == MudraFlags.TenFirst || SecondMudra == MudraFlags.TenSecond || ThirdMudra == MudraFlags.TenThird,
        Chi => FirstMudra == MudraFlags.ChiFirst || SecondMudra == MudraFlags.ChiSecond || ThirdMudra == MudraFlags.ChiThird,
        Jin => FirstMudra == MudraFlags.JinFirst || SecondMudra == MudraFlags.JinSecond || ThirdMudra == MudraFlags.JinThird,
        _ => false
    };

    internal static uint MudraToBase(uint actionId)
    {
        uint baseMudra = actionId switch
        {
            Ten or TenCombo => Ten,
            Chi or ChiCombo => Chi,
            Jin or JinCombo => Jin,
            _ => 0u
        };

        return baseMudra;
    }
    internal static bool Rabbitting => LocalPlayer.Status(Buffs.Mudra)?.Param == 255;
    internal static bool MudraPhase => InMudra || ActionWatching.AwaitingMudraEffect;
    internal static uint MudraCharges => GetRemainingCharges(Ten);
    internal static bool MudraAlmostReady => MudraCharges == 1 && GetCooldownChargeRemainingTime(Ten) < 3;

    #endregion

    #region Ninjutsu Logic

    internal static bool HasDoton => LocalPlayer.HasStatus(Buffs.Doton);
    internal static float DotonRemaining => LocalPlayer.Status(Buffs.Doton).RemainingTimeOrZero();
    internal static bool DotonStoppedMoving => TimeStoodStill >= TimeSpan.FromSeconds(DotonTimeStill);
    internal static float DotonTimeStill => AoESimpleMode ? 1.5f : NIN_AoE_AdvancedMode_Ninjitsus_Doton_TimeStill;

    internal static bool CanUseRaiton => ActionLearned(Raiton) && ActionReady(Ten) &&
                                         (!HasKassatsu || IsNotEnabled(Preset.NIN_ST_AdvancedMode_Ninjitsus_Hyosho) && !STSimpleMode || !ActionLearned(HyoshoRanryu)) && //Use kassatsu on it if Hyosho isn't selected.
                                         (TrickDebuff || // Buff Window
                                          !ActionLearned(Suiton) || //Dont Pool because of Suiton not learned yet
                                          GetCooldownChargeRemainingTime(Ten) < 1 && TrickCD > 18 || // Spend to avoid cap
                                          !NIN_ST_AdvancedMode_Ninjitsus_Raiton_Pooling && !STSimpleMode || //Dont Pool because of Raiton Option
                                          NIN_ST_AdvancedMode_Ninjitsus_Raiton_Uptime && !InMeleeRange() && GetCooldownChargeRemainingTime(Ten) <= TrickCD - 10); //Uptime option

    internal static bool CanUseKaton
    {
        get
        {
            if (!ActionLearned(Katon))
                return false;

            if (HasKassatsu)
            {
                if (ActionLearned(GokaMekkyaku) && (AoESimpleMode || IsEnabled(Preset.NIN_AoE_AdvancedMode_Ninjitsus_Goka)))
                    return false;

                // Kassatsu supplies the mudras even when no regular charge is ready.
                if (ShouldSpendAoEKassatsu)
                    return true;
            }

            return ActionReady(Ten) &&
                   (TrickDebuff || !ActionLearned(Huton) ||
                    GetCooldownChargeRemainingTime(Ten) < 1 ||
                    !NIN_AoE_AdvancedMode_Ninjitsus_Katon_Pooling && !AoESimpleMode ||
                    NIN_AoE_AdvancedMode_Ninjitsus_Katon_Uptime && !InMeleeRange() &&
                    GetCooldownChargeRemainingTime(Ten) <= TrickCD - 10);
        }
    }

    internal static bool CanUseDoton => ActionLearned(Doton) && ActionReady(Ten) && DotonStoppedMoving && !JustUsed(Doton, 1) &&
                                        (!HasDoton || DotonRemaining <= 2) && //No doton down
                                        (TrickDebuff || GetCooldownChargeRemainingTime(Ten) < 3); //Pool for buff window

    internal static bool CanUseSuiton => ActionLearned(Suiton) && ActionReady(Ten) && !LocalPlayer.HasStatus(Buffs.ShadowWalker);

    internal static bool CanUseHuton => ActionLearned(Huton) && ActionReady(Ten) && !LocalPlayer.HasStatus(Buffs.ShadowWalker);

    internal static bool CanUseHyoshoRanryu => ActionLearned(HyoshoRanryu) && HasKassatsu &&
                                               (BuffWindow || IsNotEnabled(Preset.NIN_ST_AdvancedMode_TrickAttack) && !STSimpleMode || KassatsuRemaining < 3);

    // Budget a weaponskill and both mudras if the burst window never arrives.
    private static bool ShouldSpendAoEKassatsu => BuffWindow || TrickDisabledAoE || KassatsuRemaining is > 0 and <= 4;

    internal static bool CanUseGokaMekkyaku => ActionLearned(GokaMekkyaku) && HasKassatsu && ShouldSpendAoEKassatsu;

    #endregion

    #region GCD Logic

    internal static bool TNArmorCrush => !MudraPhase && !OnTargetsFlank() && TargetNeedsPositionals() && Role.CanTrueNorth();
    internal static bool TNAeolianEdge => !MudraPhase && !OnTargetsRear() && TargetNeedsPositionals() && Role.CanTrueNorth();
    internal static bool CanPhantomKamaitachi => !MudraPhase && LocalPlayer.HasStatus(Buffs.PhantomReady) &&
                                                 (TrickDebuff && ComboAction != GustSlash ||
                                                  !TrickDebuff);
    internal static bool CanThrowingDaggers => !MudraPhase && ActionReady(ThrowingDaggers) && HasTarget() && !InMeleeRange();
    internal static bool CanThrowingDaggersAoE => !MudraPhase && ActionReady(ThrowingDaggers) && HasTarget() && GetTargetDistance() >= 4.5 && InActionRange(ThrowingDaggers) &&
                                                  !LocalPlayer.HasStatus(Buffs.RaijuReady);
    internal static bool CanRaiju => !MudraPhase && LocalPlayer.HasStatus(Buffs.RaijuReady);

    #endregion

    #region Buff Window Logic

    internal static bool TrickDisabledST => IsNotEnabled(Preset.NIN_ST_AdvancedMode_TrickAttack) && !STSimpleMode;
    internal static bool TrickDisabledAoE => IsNotEnabled(Preset.NIN_AoE_AdvancedMode_TrickAttack) && !AoESimpleMode;
    internal static bool MugDisabledST => IsNotEnabled(Preset.NIN_ST_AdvancedMode_Mug) && !STSimpleMode;
    internal static bool MugDisabledAoE => IsNotEnabled(Preset.NIN_AoE_AdvancedMode_Mug) && !AoESimpleMode;
    internal static int STMugThreshold => NIN_ST_AdvancedMode_Mug_SubOption == 1 || !InBossEncounter() ? NIN_ST_AdvancedMode_Mug_Threshold : 0;
    internal static int AoEMugThreshold => NIN_AoE_AdvancedMode_Mug_SubOption == 1 || !InBossEncounter() ? NIN_AoE_AdvancedMode_Mug_Threshold : 0;
    internal static int STTrickThreshold => NIN_ST_AdvancedMode_TrickAttack_SubOption == 1 || !InBossEncounter() ? NIN_ST_AdvancedMode_TrickAttack_Threshold : 0;
    internal static int AoETrickThreshold => NIN_AoE_AdvancedMode_TrickAttack_SubOption == 1 || !InBossEncounter() ? NIN_AoE_AdvancedMode_TrickAttack_Threshold : 0;
    internal static bool BuffWindow => TrickDebuff || MugDebuff && TrickCD >= 30;
    internal static float TrickCD => GetCooldownRemainingTime(OriginalHook(TrickAttack));
    internal static float MugCD => GetCooldownRemainingTime(OriginalHook(Mug));

    internal static bool CanTrickST => ActionReady(OriginalHook(TrickAttack)) && CanWeave() && CurrentTarget.CanApplyStatus([Debuffs.TrickAttack, Debuffs.KunaisBane]) && LocalPlayer.HasStatus(Buffs.ShadowWalker) && !MudraPhase &&
                                       (MugDebuff || MugCD >= 45 || MugDisabledST);
    internal static bool CanTrickAoE => ActionReady(OriginalHook(TrickAttack)) && CanWeave() && CurrentTarget.CanApplyStatus([Debuffs.TrickAttack, Debuffs.KunaisBane]) && LocalPlayer.HasStatus(Buffs.ShadowWalker) && !MudraPhase &&
                                        (MugDebuff || MugCD >= 45 || MugDisabledAoE);

    internal static bool CanMugST => ActionReady(OriginalHook(Mug)) && CurrentTarget.CanApplyStatus([Debuffs.Mug, Debuffs.Dokumori]) && CanDelayedWeave(1.25f, .6f, 10) && !MudraPhase &&
                                     (TrickCD <= 6 || TrickDisabledST) &&
                                     (ActionLearned(Dokumori) && InActionRange(Dokumori) || InMeleeRange());
    internal static bool CanMugAoE => ActionReady(OriginalHook(Mug)) && CurrentTarget.CanApplyStatus([Debuffs.Mug, Debuffs.Dokumori]) && CanDelayedWeave(1.25f, .6f, 10) && !MudraPhase &&
                                      (TrickCD <= 6 || TrickDisabledAoE) &&
                                      (ActionLearned(Dokumori) && InActionRange(Dokumori) || InMeleeRange());

    internal static bool TrickDebuff => CurrentTarget.HasStatus(Debuffs.TrickAttack) || CurrentTarget.HasStatus(Debuffs.KunaisBane) || JustUsed(OriginalHook(TrickAttack));
    internal static bool MugDebuff => CurrentTarget.HasStatus(Debuffs.Mug) || CurrentTarget.HasStatus(Debuffs.Dokumori) || JustUsed(OriginalHook(Mug));

    #endregion

    #region Ninki Use Logic

    private static bool CanTargetNinkiSpender => !MudraPhase && !LocalPlayer.HasStatus(Buffs.TenChiJin) &&
                                                HasBattleTarget() && CurrentTarget is { IsDead: false, IsTargetable: true };

    private static bool TrySpendHigi(uint spender, out uint action)
    {
        action = 0;
        if (gauge.Ninki < 50 || !LocalPlayer.HasStatus(Buffs.Higi, out var higi) ||
            !CanWeave() || !CanTargetNinkiSpender)
            return false;

        // Preserve normal pooling unless this is the last weave or the next Trick is too late.
        float latestStart = higi.RemainingTimeOrZero() - (BaseAnimationLock + BaseActionQueue);
        if (latestStart > RemainingGCD && (BuffWindow || TrickCD < latestStart))
            return false;

        action = OriginalHook(spender);
        return action != spender && ActionReady(action) && InActionRange(action);
    }

    internal static bool CanBunshin => gauge.Ninki >= 50 && CanWeave() && !MudraPhase &&
                                       !LocalPlayer.HasStatus(Buffs.TenChiJin) && ActionReady(Bunshin);

    private static bool TryNinki(bool onAoE, bool advanced, out uint action)
    {
        action = 0;
        if (!CanTargetNinkiSpender)
            return false;

        bool meisui = (!advanced || IsEnabled(onAoE ? Preset.NIN_AoE_AdvancedMode_Meisui : Preset.NIN_ST_AdvancedMode_Meisui)) &&
                      (onAoE ? CanMeisuiAoE : CanMeisui);
        bool mugEnabled = !meisui && (!advanced ||
            IsEnabled(onAoE ? Preset.NIN_AoE_AdvancedMode_Mug : Preset.NIN_ST_AdvancedMode_Mug) &&
            GetTargetHPPercent() > (onAoE ? AoEMugThreshold : STMugThreshold));

        if (meisui)
            action = OriginalHook(Meisui);
        else if (mugEnabled && (onAoE ? CanMugAoE : CanMugST) && CombatEngageDuration().TotalSeconds > 5)
            action = OriginalHook(Mug);

        int ninki = gauge.Ninki;
        if (ninki < 50 || !ShouldSpendNinki(ninki, onAoE, advanced, mugEnabled, action))
            return action != 0;

        if (CanWeave())
        {
            uint spender = OriginalHook(!onAoE && ActionLearned(Bhavacakra) ? Bhavacakra : HellfrogMedium);
            if (ActionReady(spender) && InActionRange(spender))
            {
                action = spender;
                return true;
            }
        }

        // Dokumori can reach farther than Bhavacakra. Keep it if the gain fits.
        return action != 0 && ninki + GeneratorNinki(action) <= 100;
    }

    private static int GeneratorNinki(uint generator) => generator switch
    {
        Meisui => 50,
        Dokumori => 40,
        _ => 0
    };

    private static bool ShouldSpendNinki(int ninki, bool onAoE, bool advanced, bool mugEnabled, uint generator)
    {
        var preset = onAoE ? Preset.NIN_AoE_AdvancedMode_HellfrogMedium : Preset.NIN_ST_AdvancedMode_Bhavacakra;
        if (advanced && !IsEnabled(preset))
        {
            if (!(onAoE ? NIN_AoE_AdvancedMode_HellfrogMedium_Overcap : NIN_ST_AdvancedMode_Bhavacakra_Overcap) ||
                !PresetStorage.IsBurstHeld(preset))
                return false;

            // A held spender only makes room for the next gain, not for the whole burst.
            int gain = GeneratorNinki(generator);
            return gain > 0 ? ninki + gain > 100 : ninki >= 100 - NextWeaponskillNinki(onAoE);
        }

        if (generator == Meisui)
            return ninki > 50;
        if (generator == Dokumori && ninki > 50)
            return true;
        if (LocalPlayer.HasStatus(Buffs.Higi) && !BuffWindow && !(onAoE ? TrickDisabledAoE : TrickDisabledST))
            return false;

        return advanced && !(onAoE ? NIN_AoE_AdvancedMode_HellfrogMedium_Pooling : NIN_ST_AdvancedMode_Bhavacakra_Pooling) ||
               ninki >= NinkiPool(onAoE, advanced, mugEnabled);
    }

    private static int NextWeaponskillNinki(bool onAoE)
    {
        int gain = 5;
        if (!onAoE && ComboAction == GustSlash && ComboTimer > 1f)
            gain = TraitLevelChecked(Traits.ShukihoIII) ? 15 : TraitLevelChecked(Traits.ShukihoII) ? 10 : 5;

        return LocalPlayer.HasStatus(Buffs.Bunshin) ? gain + 5 : gain;
    }

    private static int NinkiPool(bool onAoE, bool advanced, bool mugEnabled)
    {
        if (TrickDebuff)
            return 50;
        if (mugEnabled && TraitLevelChecked(Traits.MugMastery) && ActionLearned(Dokumori) && MugCD < 5)
            return 60;
        if (ActionLearned(Bunshin) && (!advanced || IsEnabled(onAoE ? Preset.NIN_AoE_AdvancedMode_Bunshin : Preset.NIN_ST_AdvancedMode_Bunshin)) &&
            GetCooldownRemainingTime(Bunshin) < 15)
            return 85;
        if (LocalPlayer.HasStatus(Buffs.Bunshin))
            return ComboAction == GustSlash ? 65 : 85;
        return ComboAction == GustSlash ? 80 : 90;
    }

    #endregion

    #region Kassatsu, Meisui, Assassinate, TenChiJin Logic

    internal static bool HasKassatsu => LocalPlayer.HasStatus(Buffs.Kassatsu) || JustUsed(Kassatsu, 1);
    internal static bool HasShadowWalker => LocalPlayer.HasStatus(Buffs.ShadowWalker) || JustUsed(Suiton, 1) || JustUsed(Huton, 1) || JustUsed(TCJSuiton, 1) || JustUsed(TCJHuton, 1);
    internal static float KassatsuRemaining => LocalPlayer.Status(Buffs.Kassatsu).RemainingTimeOrZero();
    internal static bool CanKassatsu => !MudraPhase && ActionReady(Kassatsu) && CanWeave() &&
                                        TrickCD < 10 && (HasShadowWalker ||
                                                         BuffWindow ||
                                                         TrickDisabledST);

    internal static bool CanKassatsuAoE => !MudraPhase && ActionReady(Kassatsu) && CanWeave() &&
                                           (TrickCD < 10 && HasShadowWalker ||
                                            BuffWindow ||
                                            TrickDisabledAoE);

    internal static bool CanMeisui => !MudraPhase && ActionReady(Meisui) && CanWeave() && HasShadowWalker &&
                                      (BuffWindow || TrickDisabledST);
    internal static bool CanMeisuiAoE => !MudraPhase && ActionReady(Meisui) && CanWeave() && HasShadowWalker &&
                                         (BuffWindow || TrickDisabledAoE);

    internal static bool CanAssassinate => !MudraPhase && ActionReady(OriginalHook(Assassinate)) && CanWeave() &&
                                           (BuffWindow || TrickDisabledST || !ActionLearned(Suiton));
    internal static bool CanAssassinateAoE => !MudraPhase && ActionReady(OriginalHook(Assassinate)) && CanWeave() &&
                                              (BuffWindow || TrickDisabledAoE || !ActionLearned(Huton));

    internal static bool CanTenChiJin => !MudraPhase && !MudraAlmostReady && ActionReady(TenChiJin) && CanWeave() &&
                                         (BuffWindow || TrickDisabledST);
    internal static bool CanTenChiJinAoE => !MudraPhase && !MudraAlmostReady && ActionReady(TenChiJin) && CanWeave() &&
                                            (BuffWindow || TrickDisabledAoE);

    internal static bool CanTenriJindo => CanWeave() && LocalPlayer.HasStatus(Buffs.TenriJendoReady);

    internal static uint OriginalTen => HasKassatsu ? TenCombo : Ten;
    internal static uint OriginalJin => HasKassatsu ? JinCombo : Jin;
    internal static uint OriginalChi => HasKassatsu ? ChiCombo : Chi;

    #endregion

    #region TCJ Methods

    internal static bool STTenChiJin(ref uint actionID)
    {
        if (LocalPlayer.HasStatus(Buffs.TenChiJin))
        {
            if (FirstMudra == MudraFlags.None)
            {
                actionID = TCJFumaShurikenTen;
                return true;
            }

            if (SecondMudra == MudraFlags.None)
            {
                if (FirstMudra == MudraFlags.TenFirst)
                    actionID = TCJRaiton;
                else if (FirstMudra == MudraFlags.JinFirst)
                    actionID = TCJKaton;
                else
                    actionID = TCJHyoton;

                return true;
            }
            else
            {
                if (UnusedJutsus.Contains(Ten))
                    actionID = TCJHuton;
                else if (UnusedJutsus.Contains(Chi))
                    actionID = TCJDoton;
                else
                    actionID = TCJSuiton;

                return true;
            }

        }
        return false;
    }
    internal static bool AoETenChiJin(ref uint actionID, bool advancedMode)
    {
        if (LocalPlayer.HasStatus(Buffs.TenChiJin))
        {
            if (FirstMudra == MudraFlags.None)
            {
                if (DotonRemaining >= (advancedMode ? NIN_AoE_AdvancedMode_TCJ_Doton_Timer : 3))
                    actionID = TCJFumaShurikenTen;
                else
                    actionID = TCJFumaShurikenJin;

                return true;
            }

            if (SecondMudra == MudraFlags.None)
            {
                if (FirstMudra == MudraFlags.TenFirst)
                    actionID = TCJRaiton;
                else if (FirstMudra == MudraFlags.JinFirst)
                    actionID = TCJKaton;
                else
                    actionID = TCJHyoton;

                return true;
            }
            else
            {
                if (UnusedJutsus.Contains(Ten))
                    actionID = TCJHuton;
                else if (UnusedJutsus.Contains(Chi))
                    actionID = TCJDoton;
                else
                    actionID = TCJSuiton;

                return true;
            }

        }
        return false;
    }

    #endregion

    #region Mudra

    internal class MudraCasting
    {
        #region Mudra State Stuff

        public MudraState CurrentMudra = MudraState.None;

        public bool PresetEnabled => AssociatedPreset is { } pre && IsEnabled(pre);
        internal Preset? AssociatedPreset;

        public MudraCasting()
        {
            OnStatusChanged += StatusChanged;
        }

        private void StatusChanged(uint statusId, bool onPlayer)
        {
            if (!PresetEnabled) return;

            if (statusId == Buffs.Mudra)
            {
                if (onPlayer)
                {
                    Svc.Log.Debug($"{AssociatedPreset} -> {CurrentMudra} set");
                }
                else
                {
                    Svc.Log.Debug($"{AssociatedPreset} -> {CurrentMudra} reset to none");
                    CurrentMudra = MudraState.None;
                }
            }
        }

        public enum MudraState
        {
            None,
            CastingFumaShuriken,
            CastingKaton,
            CastingRaiton,
            CastingHuton,
            CastingDoton,
            CastingSuiton,
            CastingGokaMekkyaku,
            CastingHyoshoRanryu
        }

        public bool ContinueCurrentMudra(ref uint actionID)
        {
            if (!InMudra)
            {
                CurrentMudra = MudraState.None;
                return false;
            }

            var ready = JutsuFromFlags;
            if (ready is 0 or Rabbit || ThirdMudra != MudraFlags.None)
            {
                actionID = ready == 0 ? All.Cease : ready;
                return true;
            }

            // Ten → Chi can be a finished Raiton or the prefix of Suiton.
            // Keep the intended third sign, but never start over on a live sequence.
            bool continuing = CurrentMudra switch
            {
                MudraState.None => false,
                MudraState.CastingFumaShuriken => CastFumaShuriken(ref actionID),
                MudraState.CastingKaton => CastKaton(ref actionID),
                MudraState.CastingRaiton => CastRaiton(ref actionID),
                MudraState.CastingHuton => CastHuton(ref actionID),
                MudraState.CastingDoton => CastDoton(ref actionID),
                MudraState.CastingSuiton => CastSuiton(ref actionID),
                MudraState.CastingGokaMekkyaku => CastGokaMekkyaku(ref actionID),
                MudraState.CastingHyoshoRanryu => CastHyoshoRanryu(ref actionID),
                _ => false
            };
            if (!continuing || !MudraSigns.Contains(actionID) || MudraUsed(actionID))
                actionID = ready;
            return true;
        }

        #endregion

        #region Fuma Shuriken

        public bool CastFumaShuriken(ref uint actionID) // Ten
        {
            if (ActionLearned(FumaShuriken) && CurrentMudra is MudraState.None or MudraState.CastingFumaShuriken)
            {
                if (FirstMudra is not MudraFlags.None)
                {
                    actionID = FumaShuriken;
                    return true;
                }

                if (!ActionReady(Ten)) return false;

                CurrentMudra = MudraState.CastingFumaShuriken;
                actionID = LocalPlayer.HasStatus(Buffs.Kassatsu) ? TenCombo : Ten;
                return true;
            }
            CurrentMudra = MudraState.None;
            return false;
        }

        #endregion

        #region Raiton

        public bool CastRaiton(ref uint actionID) // Ten Chi
        {
            if (ActionLearned(Raiton) && CurrentMudra is MudraState.None or MudraState.CastingRaiton)
            {
                if (MudraUsed(Chi))
                {
                    actionID = JutsuFromFlags;
                    return true;
                }

                if (FirstMudra is not MudraFlags.None)
                {
                    actionID = ChiCombo;
                    return true;
                }

                CurrentMudra = MudraState.CastingRaiton;
                actionID = LocalPlayer.HasStatus(Buffs.Kassatsu) ? TenCombo : Ten;
                return true;
            }
            CurrentMudra = MudraState.None;
            return false;
        }

        #endregion

        #region Suiton

        public bool CastSuiton(ref uint actionID) //Ten Chi Jin
        {
            if (ActionLearned(Suiton) && CurrentMudra is MudraState.None or MudraState.CastingSuiton)
            {
                if (MudraUsed(Jin))
                {
                    actionID = JutsuFromFlags;
                    return true;
                }

                if (SecondMudra is not MudraFlags.None)
                {
                    actionID = JinCombo;
                    return true;
                }

                if (FirstMudra is not MudraFlags.None)
                {
                    switch (FirstMudra)
                    {
                        case MudraFlags.TenFirst:
                            actionID = ChiCombo;
                            return true;
                        case MudraFlags.ChiFirst:
                            actionID = TenCombo;
                            return true;
                    }
                }

                CurrentMudra = MudraState.CastingSuiton;
                actionID = LocalPlayer.HasStatus(Buffs.Kassatsu) ? TenCombo : Ten; // Start with Ten, but handle alternative Chi starter above cause users gonna user
                return true;
            }
            CurrentMudra = MudraState.None;
            return false;
        }

        #endregion

        #region Hyosho Ranryu

        public bool CastHyoshoRanryu(ref uint actionID) // Ten Jin
        {
            if (ActionLearned(HyoshoRanryu) && CurrentMudra is MudraState.None or MudraState.CastingHyoshoRanryu)
            {
                if (MudraUsed(Jin))
                {
                    actionID = JutsuFromFlags;
                    return true;
                }

                if (FirstMudra is not MudraFlags.None)
                {
                    actionID = JinCombo;
                    return true;
                }

                CurrentMudra = MudraState.CastingHyoshoRanryu;
                actionID = LocalPlayer.HasStatus(Buffs.Kassatsu) ? TenCombo : Ten;
                return true;
            }
            CurrentMudra = MudraState.None;
            return false;
        }

        #endregion

        #region Katon

        public bool CastKaton(ref uint actionID) // Jin Ten
        {
            if (ActionLearned(Katon) && CurrentMudra is MudraState.None or MudraState.CastingKaton)
            {
                if (MudraUsed(Ten))
                {
                    actionID = JutsuFromFlags;
                    return true;
                }

                if (FirstMudra is not MudraFlags.None)
                {
                    actionID = TenCombo;
                    return true;
                }

                CurrentMudra = MudraState.CastingKaton;
                actionID = LocalPlayer.HasStatus(Buffs.Kassatsu) ? ChiCombo : Chi;
                return true;
            }
            CurrentMudra = MudraState.None;
            return false;
        }

        #endregion

        #region Doton

        public bool CastDoton(ref uint actionID) // Jin Ten Chi
        {
            if (ActionLearned(Doton) && CurrentMudra is MudraState.None or MudraState.CastingDoton)
            {
                if (MudraUsed(Chi))
                {
                    actionID = JutsuFromFlags;
                    return true;
                }

                if (SecondMudra is not MudraFlags.None)
                {
                    actionID = ChiCombo;
                    return true;
                }

                if (FirstMudra is not MudraFlags.None)
                {
                    switch (FirstMudra)
                    {
                        case MudraFlags.TenFirst:
                            actionID = JinCombo;
                            return true;
                        case MudraFlags.JinFirst:
                            actionID = TenCombo;
                            return true;
                    }
                }

                CurrentMudra = MudraState.CastingDoton;
                actionID = LocalPlayer.HasStatus(Buffs.Kassatsu) ? JinCombo : Jin;
                return true;
            }
            CurrentMudra = MudraState.None;
            return false;
        }

        #endregion

        #region Huton

        public bool CastHuton(ref uint actionID) // Jin Chi Ten
        {
            if (ActionLearned(Huton) && CurrentMudra is MudraState.None or MudraState.CastingHuton)
            {
                if (MudraUsed(Ten))
                {
                    actionID = JutsuFromFlags;
                    return true;
                }

                if (SecondMudra is not MudraFlags.None)
                {
                    actionID = TenCombo;
                    return true;
                }

                if (FirstMudra is not MudraFlags.None)
                {
                    switch (FirstMudra)
                    {
                        case MudraFlags.JinFirst:
                            actionID = ChiCombo;
                            return true;
                        case MudraFlags.ChiFirst:
                            actionID = JinCombo;
                            return true;
                    }
                }

                CurrentMudra = MudraState.CastingHuton;
                actionID = LocalPlayer.HasStatus(Buffs.Kassatsu) ? JinCombo : Jin;
                return true;
            }
            CurrentMudra = MudraState.None;
            return false;
        }

        #endregion

        #region Goka Mekkyaku

        public bool CastGokaMekkyaku(ref uint actionID) // Jin Ten
        {
            if (ActionLearned(GokaMekkyaku) && CurrentMudra is MudraState.None or MudraState.CastingGokaMekkyaku)
            {
                if (MudraUsed(Ten))
                {
                    actionID = JutsuFromFlags;
                    return true;
                }

                if (FirstMudra is not MudraFlags.None)
                {
                    actionID = TenCombo;
                    return true;
                }

                CurrentMudra = MudraState.CastingGokaMekkyaku;
                actionID = LocalPlayer.HasStatus(Buffs.Kassatsu) ? JinCombo : Jin;
                return true;
            }
            CurrentMudra = MudraState.None;
            return false;
        }

        #endregion
    }

    #endregion

    #region Mudra Standalone Logic

    // Single Target
    internal static uint UseFumaShuriken(ref uint actionId)
    {
        return actionId = LastMudra is Ten or Chi or Jin ? FumaShuriken : Ten;
    }
    internal static uint UseRaiton(ref uint actionId) // Ten Chi
    {
        if (LastMudra == OriginalTen || LastMudra == OriginalJin)
            actionId = ChiCombo;
        else if (LastMudra == ChiCombo)
            actionId = Raiton;

        return actionId;
    }
    internal static uint UseHyoshoRanryu(ref uint actionId) // Ten Jin
    {
        if (LastMudra is TenCombo or ChiCombo)
            actionId = JinCombo;
        else if (LastMudra == JinCombo)
            actionId = HyoshoRanryu;

        return actionId;
    }
    internal static uint UseSuiton(ref uint actionId) // Ten Chi Jin
    {
        if (LastMudra == OriginalTen)
            actionId = ChiCombo;
        else if (LastMudra == ChiCombo)
            actionId = JinCombo;
        else if (LastMudra == JinCombo)
            actionId = Suiton;

        return actionId;
    }
    //Multi Target
    internal static uint UseGokaMekkyaku(ref uint actionId) // Chi Ten
    {
        if (LastMudra == OriginalChi)
            actionId = TenCombo;
        else if (LastMudra is TenCombo)
            actionId = GokaMekkyaku;

        return actionId;
    }
    internal static uint UseKaton(ref uint actionId) // Chi Ten
    {
        if (LastMudra == OriginalChi)
            actionId = TenCombo;
        else if (LastMudra is TenCombo)
            actionId = Katon;

        return actionId;
    }
    internal static uint UseDoton(ref uint actionId) //Jin Ten Chi
    {
        if (LastMudra == OriginalJin)
            actionId = TenCombo;
        else if (LastMudra is TenCombo)
            actionId = ChiCombo;
        else if (LastMudra is ChiCombo)
            actionId = Doton;

        return actionId;
    }

    internal static uint UseHuton(ref uint actionId) // Jin Chi Ten
    {
        if (LastMudra == OriginalChi)
            actionId = JinCombo;
        else if (LastMudra is JinCombo)
            actionId = TenCombo;
        else if (LastMudra is TenCombo)
            actionId = Huton;

        return actionId;
    }

    #endregion

    #region Opener

    private static readonly NINSyncedOpener Lvl70 = new(70);
    private static readonly NINSyncedOpener Lvl80 = new(80);
    private static readonly NINSyncedOpener Lvl90 = new(90);
    internal static NINOpenerMaxLevel4thGCDKunai Opener1 = new();
    internal static NINOpenerMaxLevel3rdGCDDokumori Opener2 = new();
    internal static NINOpenerMaxLevel3rdGCDKunai Opener3 = new();
    internal static NINOpenerMaxLevelBuffRush Opener4 = new();

    internal static WrathOpener Opener()
    {
        if (Lvl70.LevelChecked)
            return Lvl70;

        if (Lvl80.LevelChecked)
            return Lvl80;

        if (Lvl90.LevelChecked)
            return Lvl90;

        if (IsEnabled(Preset.NIN_ST_AdvancedMode))
        {
            int selection = NIN_Adv_Opener_Selection;
            switch (selection)
            {
                case 0 when Opener1.LevelChecked:
                    return Opener1;
                case 1 when Opener2.LevelChecked:
                    return Opener2;
                case 2 when Opener3.LevelChecked:
                    return Opener3;
                case 3 when Opener4.LevelChecked:
                    return Opener4;
            }
        }

        return Opener1.LevelChecked ? Opener1 : WrathOpener.Dummy;
    }

    internal abstract class NINOpenerBase : WrathOpener
    {
        public override int MinOpenerLevel => 100;
        public override int MaxOpenerLevel => 109;
        internal override UserData ContentCheckConfig => NIN_Balance_Content;
        internal override bool IncludePot => NIN_Opener_Potion;

        protected bool HasOpeningMudra() => CurrentNinjutsu switch
        {
            Ninjutsu => MudraCharges == 2,
            var prepared => prepared == (MinOpenerLevel == 70 ? Raiton : Suiton) && MudraCharges >= 1
        };

        public override bool HasCooldowns()
        {
            if (!HasOpeningMudra()) return false;
            if (IsOnCooldown(Meisui)) return false;
            if (IsOnCooldown(Mug)) return false;
            if (IsOnCooldown(TenChiJin)) return false;
            if (IsOnCooldown(PhantomKamaitachi)) return false;
            if (IsOnCooldown(Bunshin)) return false;
            if (IsOnCooldown(DreamWithinADream)) return false;
            if (IsOnCooldown(Kassatsu)) return false;
            if (IsOnCooldown(TrickAttack)) return false;

            return true;
        }
        public override List<(int[] Steps, Func<bool> Condition)> SkipSteps
        { get; set; } =
        [
            ([1], () => CountdownActive || InCombat() || !NIN_Opener_PrepullBlock),
            ([2, 3, 4], () => OriginalHook(Ninjutsu) == Suiton)
        ];

        public override List<(int[] Steps, Func<float> HoldDelay)> PrepullDelays { get; set; } =
        [
            ([2], () => !NIN_Opener_PrepullBlock ? 0 : Math.Max(0, CountdownRemaining - (OriginalHook(Ninjutsu) == Suiton ? 0.9f : 6.5f))),
            ([3], () => !NIN_Opener_PrepullBlock ? 0 : Math.Max(0, CountdownRemaining - 6f)),
            ([4], () => !NIN_Opener_PrepullBlock ? 0 : Math.Max(0, CountdownRemaining - 5.5f)),
            ([5], () => !NIN_Opener_PrepullBlock ? 0 : Math.Max(0, CountdownRemaining - 0.9f))
        ];

        public override Preset Preset => Preset.NIN_ST_AdvancedMode_BalanceOpener;
    }

    private sealed class NINSyncedOpener : NINOpenerBase
    {
        public override int MinOpenerLevel { get; }
        public override int MaxOpenerLevel => MinOpenerLevel;

        public override bool HasCooldowns() =>
            HasOpeningMudra() &&
            ActionLearned(TenChiJin) &&
            IsOffCooldown(TenChiJin) &&
            IsOffCooldown(Dokumori) &&
            IsOffCooldown(TrickAttack) &&
            IsOffCooldown(DreamWithinADream) &&
            IsOffCooldown(Kassatsu) &&
            (MinOpenerLevel == 70 || IsOffCooldown(Bunshin) && IsOffCooldown(Meisui)) &&
            (MinOpenerLevel != 90 || IsOffCooldown(PhantomKamaitachi));

        public override List<Func<uint>> OpenerActions { get; set; }

        public NINSyncedOpener(int level)
        {
            MinOpenerLevel = level;
            if (level == 70)
            {
                // TCJ supplies Shadow Walker for Trick Attack, so prep Raiton instead of Suiton.
                SkipSteps =
                [
                    ([1], () => CountdownActive || InCombat() || !NIN_Opener_PrepullBlock),
                    ([2, 3], () => CurrentNinjutsu == Raiton)
                ];
                PrepullDelays =
                [
                    ([2], () => !NIN_Opener_PrepullBlock ? 0 : Math.Max(0, CountdownRemaining - (CurrentNinjutsu == Raiton ? 0.9f : 6.5f))),
                    ([3], () => !NIN_Opener_PrepullBlock ? 0 : Math.Max(0, CountdownRemaining - 6f)),
                    ([4], () => !NIN_Opener_PrepullBlock ? 0 : Math.Max(0, CountdownRemaining - 0.9f))
                ];
                OpenerActions =
                [
                    () => All.Cease, // 1
                    () => Ten,
                    () => ChiCombo,
                    () => Raiton, // 4
                    () => SpinningEdge,
                    () => Items.UseItem(Items.GetStrongestPotionRow(Items.PotionType.Dex)),
                    () => GustSlash,
                    () => Dokumori,
                    () => TenChiJin,
                    () => TCJFumaShurikenTen,
                    () => TCJRaiton,
                    () => TCJSuiton,
                    () => TrickAttack,
                    () => ArmorCrush,
                    () => DreamWithinADream,
                    () => Kassatsu,
                    () => TenCombo,
                    () => ChiCombo,
                    () => Raiton,
                    () => Bhavacakra,
                    () => Ten,
                    () => ChiCombo,
                    () => Raiton,
                    // Allow the opening mudra to recharge even without a countdown.
                    () => SpinningEdge,
                    () => GustSlash,
                    () => Ten,
                    () => ChiCombo,
                    () => Raiton,
                    () => AeolianEdge
                ];
                return;
            }

            OpenerActions =
            [
                () => All.Cease, // 1
                () => Ten,
                () => ChiCombo,
                () => JinCombo,
                () => Suiton, // 5
                () => Kassatsu,
                () => SpinningEdge,
                () => Items.UseItem(Items.GetStrongestPotionRow(Items.PotionType.Dex)),
                () => GustSlash,
                () => Dokumori,
                () => Bunshin
            ];

            if (level == 90)
            {
                OpenerActions.Add(() => PhantomKamaitachi);
                SkipSteps.Add(([12], () => !LocalPlayer.HasStatus(Buffs.PhantomReady) && !JustUsed(Bunshin)));
            }

            OpenerActions.Add(() => ArmorCrush);
            if (level == 80)
                OpenerActions.Add(() => SpinningEdge);

            OpenerActions.AddRange(
            [
                () => TrickAttack, // 14
                () => DreamWithinADream,
                () => ChiCombo,
                () => JinCombo,
                () => HyoshoRanryu,
                () => Ten,
                () => ChiCombo,
                () => Raiton,
                () => TenChiJin,
                () => TCJFumaShurikenTen,
                () => TCJRaiton,
                () => TCJSuiton,
                () => Meisui // 26
            ]);

            if (level == 80)
            {
                OpenerActions.AddRange(
                [
                    () => Ten,
                    () => ChiCombo,
                    () => Raiton,
                    () => Bhavacakra,
                    () => GustSlash,
                    () => AeolianEdge,
                    () => SpinningEdge,
                    () => GustSlash
                ]);
                return;
            }

            OpenerActions.AddRange(
            [
                () => FleetingRaiju, // 27
                () => Bhavacakra,
                () => FleetingRaiju,
                () => Bhavacakra, // 30
                () => Ten,
                () => ChiCombo,
                () => Raiton,
                () => FleetingRaiju, // 34
                () => SpinningEdge
            ]);
            SkipSteps.Add(([27, 29, 34], () => !LocalPlayer.HasStatus(Buffs.RaijuReady) && !JustUsed(Raiton, 1) && !JustUsed(TCJRaiton, 1)));
            // Bunshin's second Raiju hit supplies the last 5 Ninki.
            SkipSteps.Add(([30], () => gauge.Ninki < 50 && !JustUsed(FleetingRaiju, 1)));
        }
    }

    internal class NINOpenerMaxLevel4thGCDKunai : NINOpenerBase
    {
        //4th GCD Kunai
        public override List<Func<uint>> OpenerActions { get; set; } =
        [
            () => All.Cease, // 1
            () => Ten, // 2
            () => ChiCombo, // 3
            () => JinCombo, // 4
            () => Suiton, // 5
            () => Kassatsu, // 6
            () => SpinningEdge, // 7
            () => Items.UseItem(Items.GetStrongestPotionRow(Items.PotionType.Dex)), // 8
            () => GustSlash, // 9
            () => Dokumori, // 10
            () => Bunshin, // 11
            () => PhantomKamaitachi, // 12
            () => ArmorCrush, // 13
            () => KunaisBane, // 14
            () => ChiCombo, // 15
            () => JinCombo, // 16
            () => HyoshoRanryu, // 17
            () => DreamWithinADream, // 18
            () => Ten, // 19
            () => ChiCombo, // 20
            () => Raiton, // 21
            () => TenChiJin, // 22
            () => TCJFumaShurikenTen, // 23
            () => TCJRaiton, // 24
            () => TCJSuiton, // 25
            () => Meisui, // 26
            () => FleetingRaiju, // 27
            () => ZeshoMeppo, // 28
            () => TenriJendo, // 29
            () => FleetingRaiju, // 30
            () => Bhavacakra, // 31
            () => Ten, // 32
            () => ChiCombo, // 33
            () => Raiton, // 34
            () => FleetingRaiju, // 35
        ];

        public override List<int> DelayedWeaveSteps { get; set; } =
        [
            14
        ];
    }

    internal class NINOpenerMaxLevel3rdGCDDokumori : NINOpenerBase
    {
        //3rd GCD Dokumori
        public override List<Func<uint>> OpenerActions { get; set; } =
        [
            () => All.Cease, // 1
            () => Ten, // 2
            () => ChiCombo, // 3
            () => JinCombo, // 4
            () => Suiton, // 5
            () => Kassatsu, // 6
            () => SpinningEdge, // 7
            () => Items.UseItem(Items.GetStrongestPotionRow(Items.PotionType.Dex)), // 8
            () => GustSlash, // 9
            () => ArmorCrush, // 10
            () => Dokumori, // 11
            () => Bunshin, // 12
            () => PhantomKamaitachi, // 13
            () => KunaisBane, // 14
            () => ChiCombo, // 15
            () => JinCombo, // 16
            () => HyoshoRanryu, // 17
            () => DreamWithinADream, // 18
            () => Ten, // 19
            () => ChiCombo, // 20
            () => Raiton, // 21
            () => TenChiJin, // 22
            () => TCJFumaShurikenTen, // 23
            () => TCJRaiton, // 24
            () => TCJSuiton, // 25
            () => Meisui, // 26
            () => FleetingRaiju, // 27
            () => ZeshoMeppo, // 28
            () => TenriJendo, // 29
            () => FleetingRaiju, // 30
            () => Ten, // 31
            () => ChiCombo, // 32
            () => Raiton, // 33
            () => FleetingRaiju, // 34
            () => Bhavacakra, // 35
            () => SpinningEdge // 36
        ];

        public override List<int> DelayedWeaveSteps { get; set; } =
        [
            14
        ];
    }

    internal class NINOpenerMaxLevel3rdGCDKunai : NINOpenerBase
    {
        //3rd GCD Kunai
        public override List<Func<uint>> OpenerActions { get; set; } =
        [
            () => All.Cease, // 1
            () => Ten, // 2
            () => ChiCombo, // 3
            () => JinCombo, // 4
            () => Suiton, // 5
            () => Kassatsu, // 6
            () => SpinningEdge, // 7
            () => Items.UseItem(Items.GetStrongestPotionRow(Items.PotionType.Dex)), // 8
            () => GustSlash, // 9
            () => Dokumori, // 10
            () => Bunshin, // 11
            () => PhantomKamaitachi, // 12
            () => KunaisBane, // 13
            () => ChiCombo, // 14
            () => JinCombo, // 15
            () => HyoshoRanryu, // 16
            () => DreamWithinADream, // 17
            () => Ten, // 18
            () => ChiCombo, // 19
            () => Raiton, // 20
            () => TenChiJin, // 21
            () => TCJFumaShurikenTen, // 22
            () => TCJRaiton, // 23
            () => TCJSuiton, // 24
            () => Meisui, // 25
            () => FleetingRaiju, // 26
            () => ZeshoMeppo, // 27
            () => TenriJendo, // 28
            () => FleetingRaiju, // 29
            () => ArmorCrush, // 30
            () => Bhavacakra, // 31
            () => Ten, // 32
            () => ChiCombo, // 33
            () => Raiton, // 34
            () => FleetingRaiju, // 35
        ];

        public override List<int> DelayedWeaveSteps { get; set; } =
        [
            13
        ];

    }

    internal class NINOpenerMaxLevelBuffRush : NINOpenerBase
    {
        public override List<Func<uint>> OpenerActions { get; set; } =
        [
            () => All.Cease, // 1
            () => Ten, // 2
            () => ChiCombo, // 3
            () => JinCombo, // 4
            () => Suiton, // 5
            () => Kassatsu, // 6
            () => SpinningEdge, // 7
            () => Items.UseItem(Items.GetStrongestPotionRow(Items.PotionType.Dex)), // 8
            () => Dokumori, // 9
            () => GustSlash, // 10
            () => Bunshin, // 11
            () => KunaisBane, // 12
            () => ChiCombo, // 13
            () => JinCombo, // 14
            () => HyoshoRanryu, // 15
            () => DreamWithinADream, // 16
            () => Ten, // 17
            () => ChiCombo, // 18
            () => Raiton, // 19
            () => TenChiJin, // 20
            () => TCJFumaShurikenTen, // 21
            () => TCJRaiton, // 22
            () => TCJSuiton, // 23
            () => Meisui, // 24
            () => FleetingRaiju, // 25
            () => ZeshoMeppo, // 26
            () => TenriJendo, // 27
            () => FleetingRaiju, // 28
            () => Ten, // 29
            () => ChiCombo, // 30
            () => Raiton, // 31
            () => FleetingRaiju, // 32
            () => PhantomKamaitachi, // 33
            () => ArmorCrush, // 34
            () => Bhavacakra, // 35
        ];

        public override List<int> DelayedWeaveSteps { get; set; } =
        [
            9
        ];
    }

    #endregion

    #region ID's

    public const uint
        SpinningEdge = 2240,
        ShadeShift = 2241,
        GustSlash = 2242,
        Hide = 2245,
        Assassinate = 2246,
        ThrowingDaggers = 2247,
        Mug = 2248,
        DeathBlossom = 2254,
        AeolianEdge = 2255,
        TrickAttack = 2258,
        Shukuchi = 2262,
        Kassatsu = 2264,
        ArmorCrush = 3563,
        DreamWithinADream = 3566,
        TenChiJin = 7403,
        Bhavacakra = 7402,
        HakkeMujinsatsu = 16488,
        Meisui = 16489,
        Bunshin = 16493,
        PhantomKamaitachi = 25774,
        ForkedRaiju = 25777,
        FleetingRaiju = 25778,
        HellfrogMedium = 7401,
        HollowNozuchi = 25776,
        TenriJendo = 36961,
        KunaisBane = 36958,
        ZeshoMeppo = 36960,
        Dokumori = 36957,

        //Mudras
        Ninjutsu = 2260,
        Rabbit = 2272,

        //-- initial state mudras (the ones with charges)
        Ten = 2259,
        Chi = 2261,
        Jin = 2263,

        //-- mudras used for combos (the ones used while you have the mudra buff)
        TenCombo = 18805,
        ChiCombo = 18806,
        JinCombo = 18807,

        //Ninjutsu
        FumaShuriken = 2265,
        Hyoton = 2268,
        Doton = 2270,
        Katon = 2266,
        Suiton = 2271,
        Raiton = 2267,
        Huton = 2269,
        GokaMekkyaku = 16491,
        HyoshoRanryu = 16492,

        //TCJ Jutsus
        TCJFumaShurikenTen = 18873,
        TCJFumaShurikenChi = 18874,
        TCJFumaShurikenJin = 18875,
        TCJKaton = 18876,
        TCJRaiton = 18877,
        TCJHyoton = 18878,
        TCJHuton = 18879,
        TCJDoton = 18880,
        TCJSuiton = 18881;

    public static class Buffs
    {
        public const ushort
            Mudra = 496,
            Kassatsu = 497,
            Higi = 3850,
            TenriJendoReady = 3851,
            ShadowWalker = 3848,
            Hidden = 614,
            TenChiJin = 1186,
            AssassinateReady = 1955,
            RaijuReady = 2690,
            PhantomReady = 2723,
            Meisui = 2689,
            Doton = 501,
            Bunshin = 1954;
    }

    public static class Debuffs
    {
        public const ushort
            Dokumori = 3849,
            TrickAttack = 3254,
            KunaisBane = 3906,
            Mug = 638;
    }

    public static class Traits
    {
        public const uint
            EnhancedKasatsu = 250,
            ShukihoII = 280,
            ShukihoIII = 439,
            MugMastery = 585;
    }

    #endregion
}
