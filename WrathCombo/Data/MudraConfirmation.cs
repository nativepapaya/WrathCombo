using System;
using WrathCombo.Combos.PvE;
namespace WrathCombo.Data;

internal struct MudraConfirmation
{
    private uint requested;
    private ulong target;
    private long sentAt;
    private uint lastSequence;

    // A lost response must not block retries. A late success still counts until another send supersedes it.
    internal readonly bool AwaitingEffect(long now) => requested != 0 && now - sentAt < 600;

    internal bool OnSend(uint actionId, ulong targetId, long now)
    {
        if (actionId != NIN.Ninjutsu && !NIN.MudraSigns.Contains(actionId) && !NIN.NormalJutsus.Contains(actionId))
        {
            requested = 0;
            return false;
        }

        requested = actionId;
        target = targetId;
        sentAt = now;
        return true;
    }

    internal bool TryConfirm(uint casterId, uint playerId, uint actionId, uint globalSequence,
        ReadOnlySpan<ActionEffect> effects, out uint confirmedId, out ulong targetId)
    {
        confirmedId = requested == NIN.Ninjutsu ? actionId : requested;
        targetId = target;
        if (requested == 0 || casterId != playerId)
            return false;

        var sign = NIN.MudraToBase(requested);
        var matches = requested switch
        {
            NIN.Ninjutsu => NIN.NormalJutsus.Contains(actionId),
            _ when sign != 0 => sign == NIN.MudraToBase(actionId),
            _ => requested == actionId
        };
        if (!matches)
            return false;

        // The server's action serial identifies duplicates even across retries of the same sign.
        if (globalSequence != 0)
        {
            if (lastSequence != 0 && unchecked((int)(globalSequence - lastSequence)) <= 0)
                return false;
            lastSequence = globalSequence;
        }

        requested = 0;
        foreach (ref readonly var effect in effects)
        {
            if (effect.Type is ActionEffectType.ApplyStatusEffectTarget or ActionEffectType.ApplyStatusEffectSource &&
                (sign == 0 || effect.Value == NIN.Buffs.Mudra))
                return true;

            if (sign == 0 && effect.Type is ActionEffectType.Damage or ActionEffectType.BlockedDamage or
                ActionEffectType.ParriedDamage or ActionEffectType.Miss or ActionEffectType.FullResist or ActionEffectType.Invulnerable)
                return true;
        }
        return false;
    }
}
