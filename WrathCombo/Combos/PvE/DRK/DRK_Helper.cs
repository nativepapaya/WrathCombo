#region

using Dalamud.Game.ClientState.JobGauge.Types;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.GameFunctions;
using System;
using System.Collections.Generic;
using System.Linq;
using WrathCombo.AutoRotation;
using WrathCombo.Combos.PvE.ALL;
using WrathCombo.CustomComboNS;
using WrathCombo.CustomComboNS.Functions;
using WrathCombo.Data;
using static WrathCombo.Combos.PvE.DRK.Config;
using static WrathCombo.CustomComboNS.Functions.CustomComboFunctions;
using EZ = ECommons.Throttlers.EzThrottler;
using TS = System.TimeSpan;
using WrathCombo.Extensions;

// ReSharper disable ReturnTypeCanBeNotNullable
// ReSharper disable InconsistentNaming
// ReSharper disable ClassNeverInstantiated.Global
// ReSharper disable CheckNamespace
// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable MemberHidesStaticFromOuterClass

#endregion

namespace WrathCombo.Combos.PvE;

internal partial class DRK
{
    /// <summary>
    ///     Checking if there is space to weave an oGCD, with consideration for
    ///     whether triple weaves should be avoided or not.
    /// </summary>
    /// <seealso cref="CustomComboFunctions.CanWeave(float, int?)" />
    /// <seealso cref="CanDelayedWeave(float,float,int?)" />
    private static bool CanWeave => CanWeave() || CanDelayedWeave();

    /// <summary>
    ///     DRK's job gauge.
    /// </summary>
    internal static DRKGauge Gauge => GetJobGauge<DRKGauge>();

    /// <summary>
    ///     DRK's GCD, truncated to two decimal places.
    /// </summary>
    private static double GCD => GetCooldown(HardSlash).CooldownTotal;

    #region Burst Phase

    #region Variables

    /// When the current burst phase is set to truly start.
    private static long burstStartTime;

    /// When the current burst phase is set to end.
    private static long burstEndTime;

    #endregion

    /// <summary>
    /// Whether the DRK is in an even-minute Burst phase.
    /// </summary>
    internal static bool IsBursting
    {
        get
        {
            // Only run every .8 seconds at most
            if (!EZ.Throttle("drkBurstCheck", TS.FromSeconds(0.8)))
                return field;

            var burstAbility = LivingShadow;
            var burstAbilityCDWindow = 90;
            if (!ActionLearned(LivingShadow))
            {
                burstAbilityCDWindow = 40;
                burstAbility = ActionLearned(Delirium) ? Delirium : BloodWeapon;
            }

            // Fallback resetting of burst
            if (GetCooldownRemainingTime(burstAbility) < 2 || !InCombat())
            {
                burstStartTime = 0;
                burstEndTime = 0;
                field = false;
            }

            if (GetCooldownRemainingTime(burstAbility) >= burstAbilityCDWindow)
            {
                // If the buff is active, start burst in 4s
                if (burstStartTime == 0)
                    burstStartTime = Environment.TickCount64 + 4000;

                // If the buff is active, set end time to 30s away
                if (burstEndTime == 0)
                    burstEndTime = Environment.TickCount64 + 30000;

                // Set to bursting
                if ((burstStartTime > 0 &&
                     Environment.TickCount64 > burstStartTime) ||
                    Bursting.PartyIsBursting)
                {
                    burstStartTime = 0;
                    field = true;
                }
            }

            // Reset bursting
            if (burstEndTime > 0 && Environment.TickCount64 > burstEndTime)
            {
                burstEndTime = 0;
                field = false;
            }

            return field;
        }
    }

    #endregion

    /// <summary>
    ///     Method for getting the player's target more reliably.
    /// </summary>
    /// <param name="flags">
    ///     The flags to describe the combo executing this method.
    /// </param>
    /// <param name="restrictToHostile">
    ///     Whether to restrict the target to hostile targets.<br />
    ///     Defaults to <c>true</c>.
    /// </param>
    /// <returns>
    ///     The player's current target, or the nearest target if AoE.
    /// </returns>
    private static IGameObject? Target(Combo flags, bool restrictToHostile = true)
    {
        var target = SimpleTarget.HardTarget ?? SimpleTarget.LastHostileHardTarget;
        if (target is not null)
            switch (restrictToHostile)
            {
                case true when target.IsHostile():
                case false:
                    return target;
            }

        if (flags.HasFlag(Combo.AoE))
            return AutoRotationController.DPSTargeting.BaseSelection
                .OrderByDescending(x => GetTargetDistance(x))
                .FirstOrDefault();

        return null;
    }

    /// <summary>
    ///     Select the opener to use.
    /// </summary>
    /// <returns>A valid <see cref="WrathOpener">Opener</see>.</returns>
    internal static WrathOpener Opener()
    {
        if (Lvl70.LevelChecked)
            return Lvl70;

        if (Lvl80.LevelChecked)
            return Lvl80;

        if (Lvl90.LevelChecked)
            return Lvl90;

        if (DRK_SelectedOpener == 1 && OpenerEarlyBuff.LevelChecked)
            return OpenerEarlyBuff;

        return Opener1.LevelChecked ? Opener1 : WrathOpener.Dummy;
    }

    #region Mitigation

    #region TBN

    /// <summary>
    ///     Whether the player has a shield from TBN from themselves.
    /// </summary>
    /// <seealso cref="Buffs.BlackestNightShield" />
    private static bool HasOwnTBN
    {
        get
        {
            var has = false;
            if (LocalPlayer is not null)
                has = LocalPlayer.HasStatus(Buffs.BlackestNightShield);

            return has;
        }
    }

    /// <summary>
    ///     Whether the player has a shield from TBN from anyone.
    /// </summary>
    /// <seealso cref="Buffs.BlackestNightShield" />
    private static bool HasAnyTBN
    {
        get
        {
            var has = false;
            if (LocalPlayer is not null)
                has = LocalPlayer.HasStatus(Buffs.BlackestNightShield, true);

            return has;
        }
    }

    #endregion

    private static bool InSavagePlus => ContentCheck.IsInSavagePlusContent;

    /// <summary>
    ///     Whether mitigation was very recently used, depending on the duration and
    ///     strength of the mitigation.
    /// </summary>
    private static bool JustUsedMitigation =>
        JustUsed(DarkMind) ||
        JustUsed(Role.Reprisal) ||
        JustUsed(Role.Rampart) ||
        JustUsed(Role.ArmsLength, (InSavagePlus ? 0f : 3f)) ||
        JustUsed(OriginalHook(ShadowWall)) ||
        JustUsed(LivingDead);

    internal static bool MitigationRunning =>
        LocalPlayer.HasStatus(Role.Buffs.ArmsLength) ||
        LocalPlayer.HasStatus(Role.Buffs.Rampart) ||
        LocalPlayer.HasStatus(Buffs.LivingDead) ||
        LocalPlayer.HasStatus(Buffs.UndeadRebirth) ||
        LocalPlayer.HasStatus(Buffs.DarkMind) ||
        LocalPlayer.HasStatus(Buffs.ShadowedVigil) ||
        LocalPlayer.HasStatus(Buffs.ShadowWall) ||
        CurrentTarget.HasStatus(Role.Debuffs.Reprisal);

    #endregion

    #region Openers

    private static uint WeaveOpenerEdge(uint action) =>
        action is ScarletDelirium or Comeuppance or Torcleaver or Bloodspiller &&
        (Gauge.HasDarkArts || LocalPlayer.CurrentMp >= 3000) && !HasWeaved(2) && CanWeave()
            ? OriginalHook(EdgeOfDarkness)
            : action;

    private static readonly DRKSyncedOpener Lvl70 = new(70);
    private static readonly DRKSyncedOpener Lvl80 = new(80);
    private static readonly DRKSyncedOpener Lvl90 = new(90);
    internal static DRKOpenerMaxLevel1 Opener1 = new();
    internal static DRKOpenerEarlyBuff OpenerEarlyBuff = new();

    internal abstract class DRKOpenerBase : WrathOpener
    {
        public override int MinOpenerLevel => 100;
        public override int MaxOpenerLevel => 109;

        public override Preset Preset => Preset.DRK_ST_BalanceOpener;

        internal override UserData? ContentCheckConfig => DRK_ST_OpenerDifficulty;

        internal override bool IncludePot => DRK_Opener_Potion;

        protected static bool HasBurstCooldowns() =>
            IsOffCooldown(Delirium) && IsOffCooldown(CarveAndSpit) &&
            IsOffCooldown(SaltedEarth) &&
            (!InCombat() || CombatEngageDuration().TotalSeconds < 3);

        public override bool HasCooldowns() =>
            LocalPlayer.CurrentMp > 7000 && IsOffCooldown(LivingShadow) &&
            (Pull != Shadowstride || HasCharges(Shadowstride)) &&
            HasBurstCooldowns() && GetRemainingCharges(Shadowbringer) >= 2;

        public override List<(int[] Steps, Func<bool> Condition)> SkipSteps { get; set; } =
        [
            ([1], () => CountdownActive || InCombat() || !DRK_Opener_PrepullBlock),
        ];

        public static uint Pull => DRK_ST_OpenerAction.Value switch
        {
            1 => Shadowstride,
            2 => HardSlash,
            _ => Unmend
        };

        protected static uint Potion() => Items.UseItem(Items.GetStrongestPotionRow(Items.PotionType.Strength));

        // Unmend gives the potion a GCD of its own. For melee pulls, pot before
        // engaging so the first Hard Slash window is free for Darkside and burst.
        protected static uint UnmendOrPrepot() => Pull is Unmend ? Unmend : Potion();
        protected static uint PotionOrMeleePull() => Pull is Unmend ? Potion() : Pull;

        protected static float UnmendOrPrepotDelay() =>
            !DRK_Opener_PrepullBlock ? 0 : Math.Max(0, CountdownRemaining - (Pull is Unmend ? 1 : 2));

        protected static float MeleePullDelay() =>
            !DRK_Opener_PrepullBlock || Pull is Unmend ? 0 : Math.Max(0, CountdownRemaining - (Pull is Shadowstride ? 0.7f : 0));

        protected static bool MissingScorn() => !LocalPlayer.HasStatus(Buffs.Scorn) && RemainingGCD <= BaseActionQueue;

        // Souleater's 20 Blood can arrive after the opener has already advanced.
        protected static bool MissingBlood() => Gauge.Blood < 50 && RemainingGCD <= BaseActionQueue;
    }

    private sealed class DRKSyncedOpener : DRKOpenerBase
    {
        public override int MinOpenerLevel { get; }
        public override int MaxOpenerLevel => MinOpenerLevel;

        private static bool Early => DRK_SelectedOpener == 1;

        public override bool HasCooldowns() =>
            LocalPlayer.CurrentMp >= 7000 && HasBurstCooldowns() &&
            (Pull != Shadowstride || HasCharges(Shadowstride)) &&
            (MinOpenerLevel < 80 || IsOffCooldown(LivingShadow)) &&
            (MinOpenerLevel < 90 || GetRemainingCharges(Shadowbringer) >= 2);

        public override List<Func<uint>> OpenerActions { get; set; }

        public DRKSyncedOpener(int level)
        {
            MinOpenerLevel = level;
            OpenerActions = [() => All.Cease];

            void AddOptional(Func<uint> action, Func<bool> skip)
            {
                OpenerActions.Add(action);
                SkipSteps.Add(([OpenerActions.Count], skip));
            }

            if (level >= 80)
            {
                AddOptional(() => LivingShadow, () => !Early);
                PrepullDelays.Add(([OpenerActions.Count], () => !Early || !DRK_Opener_PrepullBlock ? 0 : Math.Max(0, CountdownRemaining - 3)));
            }

            OpenerActions.Add(() => Pull);
            PrepullDelays.Add(([OpenerActions.Count], () => !DRK_Opener_PrepullBlock ? 0 : Math.Max(0, CountdownRemaining - (Pull is Unmend ? 1 : Pull is Shadowstride ? 0.7f : 0))));

            // Start the GCD before potting, even on a Shadowstride pull.
            OpenerActions.Add(() => Pull is Shadowstride ? HardSlash : Potion());
            AddOptional(() => Pull is Shadowstride ? Potion() : HardSlash, () => Pull is HardSlash);
            OpenerActions.Add(() => level == 70 ? EdgeOfDarkness : EdgeOfShadow);

            if (level >= 80)
                AddOptional(() => LivingShadow, () => Early || Pull is not Unmend);
            OpenerActions.Add(() => SyphonStrike);
            if (level >= 80)
                AddOptional(() => LivingShadow, () => Early || Pull is Unmend);

            AddOptional(() => Souleater, () => Early);
            OpenerActions.Add(() => Delirium);
            AddOptional(() => HardSlash, () => Early || Pull is Unmend || Bursting.PartyIsBursting);
            OpenerActions.Add(() => SaltedEarth);

            // Until Enhanced Delirium the three free spenders are ordinary Bloodspillers.
            OpenerActions.Add(() => Bloodspiller);
            if (level == 90)
                OpenerActions.Add(() => Shadowbringer);
            OpenerActions.Add(() => Bloodspiller);
            OpenerActions.Add(() => CarveAndSpit);
            OpenerActions.Add(() => Bloodspiller);
            if (level == 90)
                AddOptional(() => SaltAndDarkness, () => !ActionReady(SaltAndDarkness));

            // Early burst resumes the combo here. Souleater (20) + Blood Weapon (30) funds the fourth.
            AddOptional(() => Souleater, () => !Early);
            OpenerActions.Add(() => Bloodspiller);
            if (level == 90)
                OpenerActions.Add(() => Shadowbringer);
        }
    }

    internal class DRKOpenerMaxLevel1 : DRKOpenerBase
    {
        public override List<Func<uint>> OpenerActions { get; set; } =
        [
            () => All.Cease, // 1
            UnmendOrPrepot, // 2
            PotionOrMeleePull, // 3
            () => HardSlash, // 4
            () => EdgeOfShadow, // 5
            () => LivingShadow, // 6
            () => SyphonStrike, // 7
            () => LivingShadow, // 8
            () => Souleater, // 9
            () => Delirium, // 10
            () => HardSlash, // 11
            () => Disesteem, // 12
            () => SaltedEarth, // 13
            () => ScarletDelirium, // 14
            () => Shadowbringer, // 15
            () => Comeuppance, // 16
            () => CarveAndSpit, // 17
            () => Torcleaver, // 18
            () => Shadowbringer, // 19
            () => Bloodspiller, // 20
            () => SaltAndDarkness, // 21
        ];

        public override List<(int[] Steps, Func<float> HoldDelay)> PrepullDelays { get; set; } =
        [
            ([2], UnmendOrPrepotDelay),
            ([3], MeleePullDelay),
        ];

        public DRKOpenerMaxLevel1()
        {
            SkipSteps.Add(([4], () => Pull is HardSlash));
            SkipSteps.Add(([6], () => Pull is not Unmend));
            SkipSteps.Add(([8], () => Pull is Unmend));
            SkipSteps.Add(([11], () => Pull is Unmend || Bursting.PartyIsBursting));
            SkipSteps.Add(([12], MissingScorn));
            SkipSteps.Add(([13], () => IsOnCooldown(SaltedEarth))); // Skip Salted Earth
            SkipSteps.Add(([20], MissingBlood));
            SkipSteps.Add(([21], () => !ActionReady(SaltAndDarkness))); // Skip Salt and Darkness
        }
    }

    internal class DRKOpenerEarlyBuff : DRKOpenerBase
    {
        public override List<Func<uint>> OpenerActions { get; set; } =
        [
            () => All.Cease, // 1
            () => LivingShadow, // 2
            UnmendOrPrepot, // 3
            PotionOrMeleePull, // 4
            () => HardSlash, // 5
            () => EdgeOfShadow, // 6
            () => Delirium, // 7
            () => Disesteem, // 8
            () => SaltedEarth, // 9
            () => CarveAndSpit, // 10
            () => ScarletDelirium, // 11
            () => Shadowbringer, // 12
            () => Comeuppance, // 13
            () => Shadowbringer, // 14
            () => Torcleaver, // 15
            () => SaltAndDarkness, // 16
            () => SyphonStrike, // 17
            () => Souleater, // 18
            () => Bloodspiller, // 19
            () => HardSlash, // 20
        ];

        public override List<(int[] Steps, Func<float> HoldDelay)> PrepullDelays { get; set; } =
        [
            ([2], () => !DRK_Opener_PrepullBlock ? 0 : Math.Max(0, CountdownRemaining - 3)),
            ([3], UnmendOrPrepotDelay),
            ([4], MeleePullDelay),
        ];

        public DRKOpenerEarlyBuff()
        {
            SkipSteps.Add(([5], () => Pull is HardSlash));
            SkipSteps.Add(([8], MissingScorn));
            SkipSteps.Add(([9], () => IsOnCooldown(SaltedEarth)));
            SkipSteps.Add(([16], () => !ActionReady(SaltAndDarkness))); // Skip Salt and Darkness when not ready
            SkipSteps.Add(([19], MissingBlood));
        }
    }

    #endregion

    #region IDs

    #region Actions

    public const uint

    #region Single-Target 1-2-3 Combo

        HardSlash = 3617,
        SyphonStrike = 3623,
        Souleater = 3632,

    #endregion

    #region AoE 1-2-3 Combo

        Unleash = 3621,
        StalwartSoul = 16468,

    #endregion

    #region Single-Target oGCDs

        CarveAndSpit = 3643, // With AbyssalDrain
        EdgeOfDarkness = 16467, // For MP
        EdgeOfShadow = 16470, // For MP // Upgrade of EdgeOfDarkness
        Bloodspiller = 7392, // For Blood
        ScarletDelirium = 36928, // Under Enhanced Delirium
        Comeuppance = 36929, // Under Enhanced Delirium
        Torcleaver = 36930, // Under Enhanced Delirium
        Shadowstride = 36926, // Dash, basically never

    #endregion

    #region AoE oGCDs

        AbyssalDrain = 3641, // Cooldown shared with CarveAndSpit
        FloodOfDarkness = 16466, // For MP
        FloodOfShadow = 16469, // For MP // Upgrade of FloodOfDarkness
        Quietus = 7391, // For Blood
        SaltedEarth = 3639,
        SaltAndDarkness = 25755, // Recast of Salted Earth
        Impalement = 36931, // Under Delirium

    #endregion

    #region Buffing oGCDs

        BloodWeapon = 3625,
        Delirium = 7390,

    #endregion

    #region Burst Window

        LivingShadow = 16472,
        Shadowbringer = 25757,
        Disesteem = 36932,

    #endregion

    #region Ranged Option

        Unmend = 3624,

    #endregion

    #region Mitigation

        Grit =
            3629, // Lv10, instant, 2.0s CD (group 1), range 0, single-target, targets=Self
        ReleaseGrit =
            32067, // Lv10, instant, 1.0s CD (group 1), range 0, single-target, targets=Self
        ShadowWall =
            3636, // Lv38, instant, 120.0s CD (group 20), range 0, single-target, targets=Self
        DarkMind =
            3634, // Lv45, instant, 60.0s CD (group 8), range 0, single-target, targets=Self
        LivingDead =
            3638, // Lv50, instant, 300.0s CD (group 24), range 0, single-target, targets=Self
        DarkMissionary =
            16471, // Lv66, instant, 90.0s CD (group 14), range 0, AOE 30 circle, targets=Self
        BlackestNight =
            7393, // Lv70, instant, 15.0s CD (group 2), range 30, single-target, targets=Self/Party
        Oblation =
            25754, // Lv82, instant, 60.0s CD (group 18/71) (2 charges), range 30, single-target, targets=Self/Party
        ShadowedVigil =
            36927; // Lv92, instant, 120.0s CD (group 20), range 0, single-target, targets=Self, animLock=???

    #endregion

    #endregion

    public static class Buffs
    {
        #region Main Buffs

        /// Tank Stance
        public const ushort Grit = 743;

        /// The lowest level buff, before Delirium
        public const ushort BloodWeapon = 742;

        /// The lower Delirium buff, with just the blood ability usage
        public const ushort Delirium = 1972;

        /// Different from Delirium, to do the Scarlet Delirium chain
        public const ushort EnhancedDelirium = 3836;

        // Darkside is checked through the gauge

        #endregion

        #region "DoT" or Burst

        /// Ground DoT active status
        public const ushort SaltedEarth = 749;

        /// Charge to be able to use Disesteem
        public const ushort Scorn = 3837;

        #endregion

        #region Mitigation

        /// TBN Active - Dark arts checked through gauge
        public const ushort BlackestNightShield = 1178;

        /// The initial Invuln that needs procc'd
        public const ushort LivingDead = 810;

        /// The real, triggered Invuln that gives heals
        public const ushort WalkingDead = 811;

        /// The Invuln after completely healed
        public const ushort UndeadRebirth = 3255;

        /// Damage Reduction part of Vigil
        public const ushort ShadowedVigil = 3835;

        /// Shadow Wall Active
        public const ushort ShadowWall = 747;

        /// Dark Missionary Active
        public const ushort DarkMissionary = 1894;

        /// DarkMind Active
        public const ushort DarkMind = 746;

        /// The triggered part of Vigil that needs procc'd to heal (happens below 50%)
        public const ushort ShadowedVigilant = 3902;

        /// Oblation Active
        public const ushort Oblation = 2682;

        #endregion
    }

    public static class Traits
    {
        public const uint
            BloodWeaponMastery = 570,
            EnhancedDelirium = 572,
            EnhancedShadowIII = 573;
    }

    #endregion
}


