using System;
using System.Collections.Generic;
using Godot;

// How long a sleep lasts (Sim.Sleep).
public enum ESleepLength
{
    // Wakes at the next sunrise.
    UntilSunrise,
    // Wakes when the controlled member's fatigue is gone, sleeping through a
    // sunrise if it takes that long.
    UntilRested,
    // One hour, cut short by the sunrise.
    Nap,
}

// What the spot slept at gives the sleepers. The default is bare ground: no heal,
// no water.
public readonly record struct SleepComfort(
    // Fraction of max health restored per in-world hour slept, before sleep quality.
    double HealFractionPerHour,
    // A well or waterfall in reach: everyone drinks their fill on lying down and
    // again on waking.
    bool HasWater);

// Sim-side party & member lifecycle: the authoritative roster (recruit / active),
// and the camp / rest / return-home / death time-skips that restore the controlled
// member. The roster and every member-state mutation live here; GameClient owns
// only the Player NODES and mirrors the roster with them (spawning on recruit), so
// the two never share a mutation.
public partial class Sim
{
    // Salts the "well rested" draw (RestToSunrise →
    // Party.AdvanceRestAndPickWellRested) off WorldState.DailyRandom.
    private const int WELL_RESTED_SALT = 0x4E57;

    // Every party member's Player node, controlled or idle — the client's own
    // list, bound read-only (BindPartyNodes) so the two can never drift. The sim
    // reaches the idle members through it for what is theirs to keep: deadlines
    // (idle members don't tick), lantern fuel, the rest-time refresh.
    private IReadOnlyList<Player> _partyNodes;

    public void BindPartyNodes(IReadOnlyList<Player> partyNodes) => _partyNodes = partyNodes;

    // The active roster, or null before it's built. Read access for the client (it
    // reads ActiveIndex / members to drive the party UI); all WRITES go through the
    // Sim methods below so no roster mutation lives in the client.
    public Party Party => _worldState?.SimState?.Party;

    // Ensure the runtime roster exists, building it once from the authored templates.
    // Idempotent: a future disk-load that already carries a party is left intact.
    // Returns the live roster so the client can spawn a Player node per member.
    public Party EnsureParty(IEnumerable<PlayerState> templates)
    {
        SimState sim = _worldState?.SimState;
        if (sim == null)
        {
            return Party.FromTemplates(templates);
        }
        if (sim.Party == null)
        {
            sim.Party = Party.FromTemplates(templates);
        }
        return sim.Party;
    }

    // Clone a recruit template into a new inactive roster member and return it (the
    // client spawns the matching Player node on the campfire ring). Null if there's
    // no roster or no template.
    public PlayerState RecruitMember(PlayerState template)
    {
        Party party = Party;
        if (template == null || party == null)
        {
            return null;
        }
        PlayerState member = PlayerState.FromTemplate(template);
        party.Add(member);
        return member;
    }

    // Point control at a different roster member (data only — the client re-hosts the
    // controlled Player on the next SyncControlToActive). Returns true if it changed.
    public bool SetPartyActive(int index) => Party?.SetActive(index) ?? false;

    // Commit a camp stop: bank the active member's provisional field knowledge into
    // the permanent party pool. Returns the banked knowledge categories so the client can announce them;
    // the map-reveal bookkeeping stays client-side (it's presentation).
    public EKnowledgeCategory CommitCamp()
    {
        return _worldState?.SimState?.BankActiveKnowledge() ?? EKnowledgeCategory.None;
    }

    // Every member blows out their lantern on lying down, so the party wakes in
    // the dark and a wake's autosave records it unlit.
    private void PutOutPartyLanterns()
    {
        if (_partyNodes == null)
        {
            _player?.PutOutLight();
            return;
        }
        for (int i = 0; i < _partyNodes.Count; i++)
        {
            _partyNodes[i]?.PutOutLight();
        }
    }

    // Every member's node, or the controlled one alone before the party is bound.
    public void ForEachPartyNode(System.Action<Player> action)
    {
        if (_partyNodes == null)
        {
            if (_player != null)
            {
                action(_player);
            }
            return;
        }
        for (int i = 0; i < _partyNodes.Count; i++)
        {
            if (_partyNodes[i] != null)
            {
                action(_partyNodes[i]);
            }
        }
    }

    private const double NapHours = 1.0;

    // The ONE way the party sleeps — a bed or tent sleep, the Ruby Rosaries and
    // the death wake all come through here. A sleep that reaches the next sunrise
    // is a REST (RestToSunrise) and wakes there, except UntilRested, which dozes on
    // into the day. A shorter one is only a doze, which integrates the controlled
    // member's effects over its hours. Every sleep heals
    // `comfort`'s share of max health per hour slept, scaled by the sleep's
    // quality. A surviving companion wakes at the player's side (one that died
    // stays dead). Returns true when it was a rest; quality is the
    // controlled member's, read as they lay down.
    public bool Sleep(ESleepLength length, SleepComfort comfort, out ESleepQuality quality)
    {
        quality = ESleepQuality.Restorative;
        if (_worldState == null || _player == null)
        {
            return false;
        }
        ForEachPartyNode(node => node.Inventory?.HoldOverflow());
        PutOutPartyLanterns();
        // Settle the meters as the party lies down, so the sleep itself is
        // drained (and rested) as sleep.
        ForEachPartyNode(node => node.SettleNeeds());
        // Before the quality is read, so nobody sleeps badly for thirst beside water.
        if (comfort.HasWater)
        {
            ForEachPartyNode(node => node.DrinkFill());
        }
        // Read as they lie down.
        quality = _player.ComposeSleepQuality();
        double healPerHour = comfort.HealFractionPerHour * _player.SleepHealMultiplier(quality);
        double hoursToDawn = ComposeHoursToSunrise();
        double hours = ComposeSleepHours(length, hoursToDawn);
        bool rest = hours >= hoursToDawn;
        double slept = 0.0;
        if (rest)
        {
            RestToSunrise((float)(healPerHour * hoursToDawn));
            slept = hoursToDawn;
        }
        if (hours > slept)
        {
            // Heals AFTER the doze's status effects resolve, so a DoT that ran
            // during it lands first — and a player it killed isn't revived by the heal.
            double dozed = Doze(hours - slept);
            slept += dozed;
            if (!_player.IsDead)
            {
                _player.Heal((float)(_player.MaxHealth * healPerHour * dozed));
            }
        }
        ForEachPartyNode(node => node.WakeFromSleep(slept));
        if (comfort.HasWater)
        {
            ForEachPartyNode(node => node.DrinkFill());
        }
        // Effects cleared or expired in the sleep can have taken slots with them.
        ForEachPartyNode(node => node.Inventory?.RefreshCapacity());
        // After the rest, which clears the ground.
        ForEachPartyNode(node =>
        {
            if (node.Inventory == null)
            {
                return;
            }
            foreach (ItemState item in node.Inventory.ReleaseOverflow())
            {
                _player.DropAtFeet(item);
            }
        });
        Companion?.RecallToPlayer(_player.GlobalPosition);
        return rest;
    }

    // Whether a sleep of `length` started now would be a rest, and so save.
    public bool ReachesSunrise(ESleepLength length)
    {
        if (_worldState == null || _player == null)
        {
            return false;
        }
        double hoursToDawn = ComposeHoursToSunrise();
        return ComposeSleepHours(length, hoursToDawn) >= hoursToDawn;
    }

    private double ComposeHoursToSunrise()
    {
        return (_worldState.NextClockAt(WorldState.SunriseTimeOfDay01) - _worldState.WorldClockDays) * HoursPerDay;
    }

    private double ComposeSleepHours(ESleepLength length, double hoursToDawn) => length switch
    {
        ESleepLength.UntilRested => _player.ComposeHoursUntilRested(),
        ESleepLength.Nap => System.Math.Min(NapHours, hoursToDawn),
        _ => hoursToDawn,
    };

    // Sleep's dawn branch: skip to sunrise (rolling that dawn), then everything a
    // rest resets — the controlled member wakes healed by `healFraction` of
    // their max with transient effects cleared (a DoT can't chip or kill them in
    // their sleep), the well-rested draw, summoned pets, and the world's encounters.
    private void RestToSunrise(float healFraction)
    {
        SkipToNextSunrise();
        if (_player != null && !_player.IsDead)
        {
            _player.ClearTransientStatusEffects();
            _player.Heal(_player.MaxHealth * healFraction);
        }
        // The whole party wakes dry, gear and stashes included: an idle member's and
        // a stash's items never tick their own wetness.
        ForEachPartyNode(node => node.DryOff());
        foreach (CampsiteSimState campsite in _campsites)
        {
            if (campsite.Stash != null)
            {
                _player?.DryItems(campsite.Stash.EnumerateAll());
            }
        }
        Party party = Party;
        party?.AdvanceRestAndPickWellRested(_worldState.DailyRandom(WELL_RESTED_SALT));
        if (_partyNodes != null)
        {
            for (int i = 0; i < _partyNodes.Count; i++)
            {
                _partyNodes[i]?.RefreshWellRested();
                _partyNodes[i]?.DismissPet();
            }
        }
        OnRest?.Invoke();
        CleanupOffConditionMobs();
        ResetSpawns();
    }

    // Expire what the in-world clock has reached on the party: effects with a
    // time-of-day deadline and spoiled food, on every member (idle members don't
    // tick their own effects) and in every campsite's stash, and hand over
    // finished crafting jobs (SettleCampsites). Runs on the housekeeping
    // interval and after every clock jump, so a wake's autosave never records
    // something already over. Mobs expire their own effects in Tick.
    private void SweepDeadlines()
    {
        if (_worldState == null)
        {
            return;
        }
        ulong nowMs = _worldState.GameTimeMs;
        double nowClock = _worldState.WorldClockDays;
        if (_partyNodes == null)
        {
            _player?.ExpireDue(nowMs, nowClock);
        }
        else
        {
            for (int i = 0; i < _partyNodes.Count; i++)
            {
                _partyNodes[i]?.ExpireDue(nowMs, nowClock);
            }
        }
        SettleCampsites();
        OnDeadlinesSwept?.Invoke();
    }

    // Teleport the controlled member to `pos` (their standing spot beside
    // home — never in the bed itself) and sleep there until dawn, healing nothing. Does NOT bank: the Ruby Rosaries bank first
    // (GameClient.ReturnHome), a death wake does not. The client keeps the
    // camera reframe and the fade.
    public void ReturnHomeToSunrise(Vector3 pos)
    {
        if (_player == null)
        {
            return;
        }
        _player.TeleportTo(pos);
        Sleep(ESleepLength.UntilSunrise, default, out _);
    }

    // The death wake: the controlled member stands back up at `pos` (their spot
    // beside home) and the party
    // sleeps to the next sunrise, as a pray-home does. Respawn comes first — the
    // time-skip stops early on a dead controlled member.
    public void RespawnAtSunrise(Vector3 pos)
    {
        if (_player == null)
        {
            return;
        }
        _player.Respawn(pos);
        ReturnHomeToSunrise(pos);
    }

    // Thin command wrappers so the client records discoveries without reaching
    // through WorldState.SimState. Each guards / announces inside SimState.
    public void DiscoverSpecies(SpeciesData species) => _worldState?.SimState?.DiscoverSpecies(species);
    public void DiscoverRegion(RegionData region) => _worldState?.SimState?.DiscoverRegion(region);
}
