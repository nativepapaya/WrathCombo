using Dalamud.Game.ClientState.Conditions;
using ECommons.DalamudServices;
using ECommons.ExcelServices;
using ECommons.GameHelpers;
using ECommons.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using WrathCombo.Combos.PvE;
using WrathCombo.Combos.PvE.ALL;
using WrathCombo.Combos.PvE.Enums;
using WrathCombo.CustomComboNS.Functions;
using WrathCombo.Data;
using WrathCombo.Extensions;
using WrathCombo.Services;
using static WrathCombo.CustomComboNS.Functions.CustomComboFunctions;
namespace WrathCombo.CustomComboNS;

public abstract class WrathOpener
{
    private OpenerState currentState = OpenerState.OpenerNotReady;
    private int openerStep;
    private static WrathOpener? currentOpener;
    private uint lastEffectSequence;

    internal virtual bool RequiresActionEffect(uint actionId) => false;

    public virtual void ProgressOpener(uint actionId, bool item = false, uint? effectSequence = null)
    {
        // A late effect can still finish a live mudra after the script has timed out.
        if (currentState is OpenerState.FailedOpener or OpenerState.OpenerFinished)
            return;

        if (item)
        {
            var normalisedAction = actionId >= 1_000_000 ? actionId -= 1_000_000 : actionId;
            var normalisedCustom = CurrentOpenerAction >= All.Items ? CurrentOpenerAction -= All.Items : CurrentOpenerAction;

            if (normalisedAction == normalisedCustom)
            {
                OpenerStep++;
                if (OpenerStep > OpenerActions.Count)
                {
                    CurrentState = OpenerState.OpenerFinished;
                    return;
                }

                PreviousOpenerAction = CurrentOpenerAction;
                CurrentOpenerAction = OpenerActions[OpenerStep - 1].Invoke();
            }
        }
        else
        {
            // A cast counted on its effect must not also advance on send (including instant casts).
            if (RequiresActionEffect(actionId) != effectSequence.HasValue)
                return;

            if (effectSequence is uint sequence && sequence != 0)
            {
                if (lastEffectSequence != 0 && unchecked((int)(sequence - lastEffectSequence)) <= 0)
                    return;
                lastEffectSequence = sequence;
            }

            if (actionId == CurrentOpenerAction ||
                this is NIN.NINOpenerBase && NIN.MudraSigns.Contains(actionId) && NIN.MudraToBase(actionId) == NIN.MudraToBase(CurrentOpenerAction) ||
                AllowUpgradeSteps.Contains(OpenerStep) && OriginalHook(CurrentOpenerAction) == actionId)
            {
                OpenerStep++;
                if (OpenerStep > OpenerActions.Count)
                {
                    CurrentState = OpenerState.OpenerFinished;
                    return;
                }

                PreviousOpenerAction = CurrentOpenerAction;
                CurrentOpenerAction = OpenerActions[OpenerStep - 1].Invoke();
            }
        }
    }

    public virtual OpenerState CurrentState
    {
        get => currentState switch
        {
            OpenerState.OpenerReady when openerStep > 1 &&
                                         openerStep <= OpenerActions.Count &&
                                         !Enumerable.Range(0, openerStep - 1)
                                             .All(i => OpenerActions[i].Invoke() == All.Cease) =>
                OpenerState.InOpener,
            _ => currentState,
        };
        set
        {
            if (value != currentState)
            {
                currentState = value;

                if (value == OpenerState.OpenerNotReady)
                    Svc.Log.Debug($"Opener Not Ready");

                if (value == OpenerState.OpenerReady)
                {
                    if (Service.Configuration.OutputOpenerLogs && !SilenceOutput)
                        DuoLog.Information("Opener Now Ready");
                    else
                        Svc.Log.Debug($"Opener Now Ready");
                }

                if (value == OpenerState.FailedOpener)
                {
                    if (Service.Configuration.OutputOpenerLogs && !SilenceOutput)
                        DuoLog.Error($"Opener Failed at step {OpenerStep}, {CurrentOpenerAction.ActionName()}");
                    else
                        Svc.Log.Information($"Opener Failed at step {OpenerStep}, {CurrentOpenerAction.ActionName()}");

                    if (AllowReopener || !InCombat())
                        ResetOpener();
                }

                if (value == OpenerState.OpenerFinished)
                {
                    if (Service.Configuration.OutputOpenerLogs && !SilenceOutput)
                        DuoLog.Information("Opener Finished");
                    else
                        Svc.Log.Debug($"Opener Finished");

                    if (AllowReopener)
                        ResetOpener();
                }
            }
        }
    }

    public virtual int OpenerStep
    {
        get => openerStep;
        set
        {
            if (value != openerStep)
            {
                Svc.Log.Debug($"Opener Step {value}");
                openerStep = value;
            }
        }
    }

    public abstract List<Func<uint>> OpenerActions { get; set; }

    public virtual List<int> DelayedWeaveSteps { get; set; } = new List<int>();
    public virtual List<int> VeryDelayedWeaveSteps { get; set; } = new List<int>(); //for very late-weaving

    public virtual List<(int[] Steps, Func<float> HoldDelay)> PrepullDelays { get; set; } = new();

    public virtual List<(int[] Steps, Func<bool> Condition)> SkipSteps { get; set; } = new();

    public virtual List<int> AllowUpgradeSteps { get; set; } = new();

    public int DelayedStep = 0;
    public DateTime DelayedAt;
    public float DelayedSecs = 0;
    public int SkippingStep = 0;
    public DateTime? StopSkippingAt;

    public uint CurrentOpenerAction
    {
        get;
        set
        {
            if (value != All.Cease)
                field = value;
        }
    }
    public uint PreviousOpenerAction { get; set; }

    public abstract int MinOpenerLevel { get; }

    public abstract int MaxOpenerLevel { get; }

    public virtual bool AllowReopener { get; set; } = false;

    internal abstract UserData? ContentCheckConfig { get; }

    internal abstract bool IncludePot { get; }

    public bool LevelChecked => Svc.PlayerState.EffectiveLevel >= MinOpenerLevel && Svc.PlayerState.EffectiveLevel <= MaxOpenerLevel;

    public abstract Preset Preset { get; }

    public bool Enabled => Preset.FullLineageEnabled();

    public abstract bool HasCooldowns();

    public bool CacheReady = false;

    private bool SilenceOutput = false;

    public unsafe bool FullOpener(ref uint actionID)
    {
        if (IsOccupied())
            return false;

        if (CurrentOpener != this)
            SelectOpener();

        bool inContent = ContentCheckConfig is UserBoolArray ? ContentCheck.IsInConfiguredContent((UserBoolArray)ContentCheckConfig, ContentCheck.ListSet.BossOnly) : ContentCheckConfig is UserInt ? ContentCheck.IsInConfiguredContent((UserInt)ContentCheckConfig, ContentCheck.ListSet.BossOnly) : false;
        if (!LevelChecked || OpenerActions.Count == 0 || !inContent || !CacheReady)
        {
            return false;
        }


        if (CurrentState == OpenerState.OpenerNotReady)
        {
            if (HasCooldowns() && (!InCombat() || AllowReopener))
            {
                CurrentState = OpenerState.OpenerReady;
                SilenceOutput = false;
                OpenerStep = 1;
                CurrentOpenerAction = OpenerActions.First().Invoke();
            }
        }

        if (CurrentState is not (OpenerState.OpenerReady or OpenerState.InOpener))
            return false;

        if (OpenerStep == 1 && !ActionWatching.UpdatingActions && !HasCooldowns())
        {
            ResetOpener();
            return false;
        }

        // Casted actions advance on send. Until that spell lands, its cast time
        // isn't an idle gap before the next step.
        bool castingPrevious = OpenerStep > 1 && LocalPlayer is { IsCasting: true } caster &&
                               caster.CastActionId == PreviousOpenerAction;

        // A skipped step must not hand the button back to the normal rotation,
        // especially before a countdown hold or between combo actions.
        while (OpenerStep <= OpenerActions.Count)
        {
            foreach (var (Steps, HoldDelay) in PrepullDelays)
            {
                if (Array.IndexOf(Steps, OpenerStep) < 0)
                    continue;

                if (DelayedStep != OpenerStep)
                {
                    DelayedAt = DateTime.Now;
                    DelayedStep = OpenerStep;
                    DelayedSecs = HoldDelay();
                }

                if (DelayedStep == OpenerStep && (DateTime.Now - DelayedAt).TotalSeconds < DelayedSecs && !PartyInCombat())
                {
                    ActionWatching.TimeLastActionUsed = DateTime.Now; //Hacky workaround for TN jobs
                    actionID = All.Cease;
                    return true;
                }
            }

            bool prevStepSkipping = false;
            if (OpenerStep > 1)
            {
                bool skipStepFound = SkipSteps.FindFirst(x => x.Steps.FindFirst(y => y == OpenerStep - 1, out var t), out var p);

                if (skipStepFound)
                {
                    prevStepSkipping = p.Condition();

                    if (SkippingStep != OpenerStep && prevStepSkipping)
                    {
                        SkippingStep = OpenerStep;
                        StopSkippingAt = DateTime.Now.AddSeconds(20);
                    }
                }

                if (StopSkippingAt is not null && SkippingStep != OpenerStep)
                {
                    StopSkippingAt = null;
                    SkippingStep = 0;
                }

                if (StopSkippingAt is not null && DateTime.Now > StopSkippingAt)
                {
                    Svc.Log.Debug($"Stopping skipping at step {OpenerStep} after 20 seconds");
                    StopSkippingAt = null;
                    SilenceOutput = true;
                    CurrentState = OpenerState.FailedOpener;
                    return false;
                }

                if (!prevStepSkipping && !castingPrevious)
                {
                    bool delay = PrepullDelays.FindFirst(x => x.Steps.Any(y => y == DelayedStep && y == OpenerStep), out var hold);
                    if ((!delay && ActionWatching.TimeSinceLastAction.TotalSeconds >= Service.Configuration.OpenerTimeout) || (delay && (DateTime.Now - DelayedAt).TotalSeconds > DelayedSecs + Service.Configuration.OpenerTimeout))
                    {
                        CurrentState = OpenerState.FailedOpener;
                        return false;
                    }
                }
            }

            var action = OpenerActions[OpenerStep - 1]();
            if (AllowUpgradeSteps.Contains(OpenerStep))
                action = OriginalHook(action);
            CurrentOpenerAction = action;

            if ((action >= All.Items && (action == All.Items || !IncludePot || !Items.ItemReady(action - All.Items))) ||
                SkipSteps.Any(x => Array.IndexOf(x.Steps, OpenerStep) >= 0 && x.Condition()) ||
                (action == RoleActions.Melee.TrueNorth && !TargetNeedsPositionals()))
            {
                Svc.Log.Debug($"Skipping opener step {OpenerStep}");
                OpenerStep++;
                continue;
            }

            bool veryLate = VeryDelayedWeaveSteps.Contains(OpenerStep);
            if ((veryLate || DelayedWeaveSteps.Contains(OpenerStep)) &&
                !CanDelayedWeave(veryLate ? 1f : 1.25f, 0) && RemainingGCD > 0)
            {
                actionID = All.Cease;
                return true;
            }

            if (!castingPrevious && OpenerStep > 1 && OpenerStep < OpenerActions.Count &&
                ActionWatching.TimeSinceLastAction.TotalSeconds > Service.Configuration.OpenerTimeout &&
                !SkipSteps.Any(x => Array.IndexOf(x.Steps, OpenerStep) >= 0) &&
                ActionWatching.TimeSinceLastAction.TotalSeconds > Math.Max(GCDTotal, Player.Object.TotalCastTime + 0.2f) &&
                !ActionReady(action))
            {
                // Skipping an unconfirmed sign or ninjutsu invalidates the rest of the sequence.
                if (this is NIN.NINOpenerBase && (NIN.MudraSigns.Contains(action) || NIN.NormalJutsus.Contains(action)))
                {
                    CurrentState = OpenerState.FailedOpener;
                    return false;
                }
                Svc.Log.Debug($"Skipping {action.ActionName()}");
                OpenerStep++;
                continue;
            }

            actionID = action;
            return true;
        }

        CurrentState = OpenerState.OpenerFinished;
        return false;
    }

    public void ResetOpener(bool stayReady = false)
    {
        Svc.Log.Debug($"Opener Reset");
        DelayedStep = 0;
        DelayedAt = DateTime.MinValue;
        DelayedSecs = 0;
        SkippingStep = 0;
        StopSkippingAt = null;
        lastEffectSequence = 0;
        PreviousOpenerAction = 0;
        OpenerStep = stayReady ? 1 : 0;
        CurrentOpenerAction = 0;
        if (stayReady)
            CurrentOpenerAction = OpenerActions[0].Invoke();
        CurrentState = stayReady ? CurrentState : OpenerState.OpenerNotReady;
    }

    internal static void SelectOpener()
    {
        CurrentOpener = Player.Job switch
        {
            Job.AST => AST.Opener(),
            Job.BLM => BLM.Opener(),
            Job.BLU => BLU.Opener(),
            Job.BRD => BRD.Opener(),
            Job.DRG => DRG.Opener(),
            Job.DNC => DNC.Opener(),
            Job.DRK => DRK.Opener(),
            Job.GNB => GNB.Opener(),
            Job.MCH => MCH.Opener(),
            Job.MNK => MNK.Opener(),
            Job.NIN => NIN.Opener(),
            Job.PCT => PCT.Opener(),
            Job.PLD => PLD.Opener(),
            Job.RDM => RDM.Opener(),
            Job.RPR => RPR.Opener(),
            Job.SAM => SAM.Opener(),
            Job.SMN => SMN.Opener(),
            Job.SCH => SCH.Opener(),
            Job.SGE => SGE.Opener(),
            Job.VPR => VPR.Opener(),
            Job.WAR => WAR.Opener(),
            Job.WHM => WHM.Opener(),
            _ => Dummy
        };
        CurrentOpener?.CacheReady = true;
    }

    public static WrathOpener? CurrentOpener
    {
        get => currentOpener;
        set
        {
            if (currentOpener != null && currentOpener != value)
            {
                OnCastInterrupted -= RevertInterruptedCasts;
                Svc.Condition.ConditionChange -= ResetAfterCombat;
                Svc.Log.Debug($"Removed update hook {value.GetType()} {currentOpener.GetType()}");
            }

            if (currentOpener != value)
            {
                Svc.Log.Debug($"Setting CurrentOpener");
                currentOpener = value;
                OnCastInterrupted += RevertInterruptedCasts;
                Svc.Condition.ConditionChange += ResetAfterCombat;
            }
        }
    }

    private static void ResetAfterCombat(ConditionFlag flag, bool value)
    {
        if (flag == ConditionFlag.InCombat && !value)
            CurrentOpener.ResetOpener();
    }

    private static void RevertInterruptedCasts(uint interruptedAction)
    {
        if (CurrentOpener?.CurrentState is OpenerState.OpenerReady or OpenerState.InOpener)
        {
            if (CurrentOpener?.OpenerStep > 1 && interruptedAction == CurrentOpener.PreviousOpenerAction &&
                !CurrentOpener.RequiresActionEffect(interruptedAction))
                CurrentOpener.OpenerStep -= 1;
        }
    }

    public static string OpenerStatus()
    {
        if (CurrentOpener is null || CurrentOpener == Dummy || !CurrentOpener.Enabled)
            return "No valid opener active.";

        return CurrentOpener?.CurrentState switch
        {
            OpenerState.OpenerNotReady => $"Opener Not Ready Yet",
            OpenerState.OpenerReady => "Opener Ready to Start",
            OpenerState.InOpener => "Opener In Progress",
            OpenerState.OpenerFinished => "Opener Finished",
            OpenerState.FailedOpener => "Opener Failed",
            _ => "Unknown"
        };
    }

    public static WrathOpener Dummy = new DummyOpener();
}

public class DummyOpener : WrathOpener
{
    public override List<Func<uint>> OpenerActions { get; set; } = new List<Func<uint>>();
    public override int MinOpenerLevel => 1;
    public override int MaxOpenerLevel => 10000;

    public override Preset Preset { get; } = default;

    internal override UserData? ContentCheckConfig => null;
    internal override bool IncludePot => false;

    public override bool HasCooldowns() => false;
}