using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using ECommons.ExcelServices;
using System;
using WrathCombo.Attributes;
using WrathCombo.Core;
using WrathCombo.CustomComboNS.Functions;
using WrathCombo.Services;

namespace WrathCombo;

public partial class WrathCombo
{
    private const string BurstDtrName = "Wrath Combo Burst";
    private readonly record struct BurstStatus(Job Job, bool Custom, int Enabled, int Total);
    private BurstStatus? displayedBurst;
    private long nextBurstUpdate;

    private void InvalidateBurstDtr() => nextBurstUpdate = 0;

    private static BurstStatus GetBurstStatus(Job job)
    {
        var config = Service.Configuration;
        var hasPreference = config.BurstDtrCustom.TryGetValue(job, out bool custom);
        int enabled = 0, total = 0;

        if (!hasPreference || custom)
        {
            bool excluded = false;
            foreach (var (preset, included) in config.BurstPresets)
            {
                if (!IsBurstOptionForJob(job, preset))
                    continue;

                if (included)
                    Count(preset);
                else
                    excluded = true;
            }

            // Opening the settings page includes every option by default. That alone
            // doesn't mean the player uses the custom command.
            if (custom || total > 0 && (excluded || !BurstPresetMap.ContainsKey(job)))
                return new(job, true, enabled, total);

            enabled = total = 0;
        }

        if (BurstPresetMap.TryGetValue(job, out var presets))
            foreach (var preset in presets)
                Count(preset);

        return new(job, false, enabled, total);

        void Count(Preset preset)
        {
            var data = PresetStorage.AllPresets[preset];
            var root = PresetStorage.AllPresets[data.RootParent];
            if (root.IsPvP || root.ComboType != ComboType.AdvancedDPS || !CustomComboFunctions.IsEnabled(root.Preset))
                return;

            // Ignore inactive rotations, but count a held parent as off even if
            // its children are still checked. Include effective IPC overrides.
            total++;
            while (data != root)
            {
                if (!CustomComboFunctions.IsEnabled(data.Preset))
                    return;
                data = PresetStorage.AllPresets[data.Parent!.Value];
            }
            enabled++;
        }
    }

    private void UpdateBurstDtr(Job? job)
    {
        if (job is null || burstDtr.UserHidden)
        {
            if (displayedBurst is not null)
            {
                burstDtr.Shown = false;
                displayedBurst = null;
            }
            return;
        }

        // Commands refresh next frame; also catch manual edits and IPC changes.
        long now = Environment.TickCount64;
        if (now < nextBurstUpdate && displayedBurst?.Job == job)
            return;
        nextBurstUpdate = now + 250;

        var status = GetBurstStatus(job.Value);
        if (displayedBurst == status)
            return;
        displayedBurst = status;
        if (status.Total == 0)
        {
            burstDtr.Shown = false;
            return;
        }

        var (icon, label) = status.Enabled == 0 ? (BitmapFontIcon.RedStar, " Burst: Off")
            : status.Enabled == status.Total ? (BitmapFontIcon.GreenDot, " Burst: On")
            : (BitmapFontIcon.OrangeDiamond, " Burst: Mixed");
        burstDtr.Text = new SeString(new IconPayload(icon), new TextPayload(label));
        var command = status.Custom ? "/wrath burst custom" : "/wrath burst";
        burstDtr.Tooltip = new SeString(new TextPayload(
            $"{status.Job} — {status.Enabled}/{status.Total} burst options enabled\n" +
            $"{command} hold  |  {command} resume\n" +
            "Read-only. Hide in /xlsettings → Server Info Bar."));
        burstDtr.Shown = true;
    }
}
