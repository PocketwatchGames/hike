// How a death happened, which titles the death screen. Authored on the killing
// hit (DamageData / ContinuousDamageData.deathCause) or derived from its tags;
// the player-facing wording is the loc string, not the member name.
// Written into .tres as ints: APPEND-ONLY.
public enum EDeathCause
{
	None = 0,
	Pierced = 1,
	Bitten = 2,
	Poisoned = 3,
	Burned = 4,
	Starved = 5,
}

public static class DeathCauses
{
	// An authored cause wins; otherwise the hit's type families say it, so every
	// fire or poison source (burn and poison ticks included) needs no authoring.
	public static EDeathCause Resolve(EDeathCause authored, EHitTag tags)
	{
		if (authored != EDeathCause.None)
		{
			return authored;
		}
		if ((tags & EHitTag.Fire) != 0)
		{
			return EDeathCause.Burned;
		}
		if ((tags & EHitTag.Poison) != 0)
		{
			return EDeathCause.Poisoned;
		}
		return EDeathCause.None;
	}

	public static Loc.Keys TitleKey(EDeathCause cause)
	{
		switch (cause)
		{
			case EDeathCause.Pierced:
				return Loc.Keys.death_title_pierced;
			case EDeathCause.Bitten:
				return Loc.Keys.death_title_bitten;
			case EDeathCause.Poisoned:
				return Loc.Keys.death_title_poisoned;
			case EDeathCause.Burned:
				return Loc.Keys.death_title_burned;
			case EDeathCause.Starved:
				return Loc.Keys.death_title_starved;
			default:
				return Loc.Keys.death_title;
		}
	}
}
