using System.Collections.Generic;

// Rolls a carrier's LootDraws against the habitat it is in, and the upgrades on
// each piece of gear that comes out. Every carrier goes through here — a dying
// mob, a breaking crate, a chest at spawn — so a table and its upgrades mean the
// same thing wherever they are drawn.
public static class LootRoll
{
    // `fallback` (SimData.defaultHabitat) answers any key, and the upgrade
    // pool, that `habitat` leaves out — so the common tables are authored once
    // and a habitat overrides only what is its own.
    public static void Resolve(LootDraw[] draws, HabitatData habitat, HabitatData fallback, System.Random rng, List<ItemState> into)
    {
        if (draws == null || draws.Length == 0 || into == null)
        {
            return;
        }
        ItemUpgradeRow[] upgrades = habitat?.itemUpgrades is { Length: > 0 } own ? own : fallback?.itemUpgrades;
        foreach (LootDraw draw in draws)
        {
            if (draw?.table == null || !draw.RollHappens(rng))
            {
                continue;
            }
            LootTable table = habitat?.FindTable(draw.table) ?? fallback?.FindTable(draw.table);
            if (table == null)
            {
                continue;
            }
            for (int p = 0; p < draw.picks; p++)
            {
                LootRow row = table.Pick(rng);
                if (row?.item?.item == null)
                {
                    continue;
                }
                int first = into.Count;
                ItemCountRange.AppendStates(row.item, row.RollCount(rng), into);
                for (int i = first; i < into.Count; i++)
                {
                    Upgrade(into[i], draw.RollUpgrades(rng), upgrades, rng);
                }
            }
        }
    }

    // Compose up to `count` distinct mods from `pool` onto one piece of gear.
    // Only mods that fit it are candidates (Fits), so a pool can mix weapon and
    // armor mods freely; one that runs out of candidates just gets fewer.
    public static void Upgrade(ItemState state, int count, ItemUpgradeRow[] pool, System.Random rng)
    {
        if (count <= 0 || pool == null || pool.Length == 0 || state?.data is not GearData gear || gear.IsStackable)
        {
            return;
        }
        var candidates = new List<ItemUpgradeRow>();
        foreach (ItemUpgradeRow row in pool)
        {
            if (row?.effect != null && row.weight > 0 && Fits(row.effect, gear) && !state.statusEffects.HasActive(row.effect))
            {
                candidates.Add(row);
            }
        }
        for (int n = 0; n < count && candidates.Count > 0; n++)
        {
            int total = 0;
            foreach (ItemUpgradeRow row in candidates)
            {
                total += row.weight;
            }
            int roll = rng.Next(total);
            int chosen = 0;
            while (roll >= candidates[chosen].weight)
            {
                roll -= candidates[chosen].weight;
                chosen++;
            }
            state.statusEffects.AddWeaponMod(candidates[chosen].effect, EWeaponModScope.AllAttacks, 0);
            candidates.RemoveAt(chosen);
        }
    }

    // A mod with an upgradeSlot fits gear of that kind; one without fits any
    // gear. A weapon mod's requiredDelivery must also be met.
    public static bool Fits(StatusEffectData effect, GearData gear)
    {
        if (effect.upgradeSlot != EUpgradeSlot.None && (effect.upgradeSlot & UpgradeSlotOf(gear)) == 0)
        {
            return false;
        }
        return ItemDescriptor.DeliveryAllows(effect, gear);
    }

    // The kind of gear an item is, in forge-slot terms. Shields are None — the
    // melee mods have nothing to act on there — so only slotless mods fit them.
    public static EUpgradeSlot UpgradeSlotOf(GearData gear)
    {
        return gear switch
        {
            WeaponData weapon => weapon.rightHandSlot ? EUpgradeSlot.Ranged : EUpgradeSlot.Melee,
            ArmorData => EUpgradeSlot.Armor,
            _ => EUpgradeSlot.None,
        };
    }
}
