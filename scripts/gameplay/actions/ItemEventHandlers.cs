using Godot;

// Per-event-type handlers split out of the runner so the runner stays free of
// combat-specific concerns and so future event types (ApplyEffect, PlayAnim,
// etc.) compose cleanly. Combat handlers read damage data from the action's
// primary weapon and physics queries from the actor's world.
public static class ItemEventHandlers
{
	// One sweep of a melee event's damage volume. A `meleeDuration` window is
	// swept once per Active tick (see ActionRunner.TickSustainedMelee); a plain
	// event sweeps once with both edge flags set, which is the identical path.
	//
	// `alreadyHit` is this swing's accumulated set of hurtbox instance ids —
	// a target it already contains is skipped, so a window can stay overlapping
	// without re-damaging. `windowStart` gates the once-per-swing opening cues
	// (the smear); `windowEnd` gates the whiff cue, which can only be judged
	// once the whole window has failed to connect.
	public static void DoMelee(IActionActor actor, ItemEvent ev, ref PlayerAction action,
		System.Collections.Generic.HashSet<ulong> alreadyHit, bool windowStart, bool windowEnd)
	{
		// Effective attack shape — single source of truth shared by the damage
		// query and the smear visual, so a reach mod or a grown body lengthens
		// both together.
		float body = actor.BodyScale;
		float shapeRange = ev.range * body * WeaponRangeScale(action.context.primaryItem as WeaponState, action.selectedTier);
		float shapeNearWidth = ev.nearWidth * body;
		float shapeFarWidth = ev.farWidth * body;

		// Swing smear, sized to that live shape. Fired on every swing — a
		// blocked or zero-damage swing still swooshes — so it spawns before the
		// damage early-out below. Once per swing, not once per window tick.
		if (windowStart)
		{
			SpawnSmear(actor, ev, shapeRange, shapeNearWidth, shapeFarWidth);
		}

		// Swing geometry. Resolved before the damage early-out so the debug
		// draw below covers a zero-damage swing too — the volume is the same
		// one either way, and a mob's reach is most often wrong on a whiff.
		float halfHeight = ev.meleeHeight * body * 0.5f;
		Vector3 basePos = actor.ActorWorldPosition + Vector3.Up * halfHeight;
		Vector3 forward = actor.ActorForward;
		float nearRadius = shapeNearWidth * 0.5f;
		float farRadius = shapeFarWidth * 0.5f;
		Vector3 nearCenter = basePos + forward * nearRadius;
		Vector3 farCenter = basePos + forward * (shapeRange - farRadius);
		if (CVars.debugMelee.Value)
		{
			DebugDrawSweep(nearCenter, nearRadius, farCenter, farRadius, halfHeight, MeleeDebugColor);
		}
		// The swing parts the grass once, on its first tick, whether or not it
		// lands — a whiff through a meadow should still show.
		if (windowStart)
		{
			Vector3 sweepMid = actor.ActorWorldPosition + forward * (shapeRange * 0.5f);
			Sim.Current?.TrampleField?.KickMelee(sweepMid, shapeRange * 0.5f + farRadius, forward);
		}

		HitInfo hit = ResolveHit(ev, action, actor);
		if (hit.healthDamage <= 0f && hit.buildups == null)
		{
			return;
		}

		World3D world3D = actor.AttackerNode?.GetWorld3D();
		if (world3D == null)
		{
			return;
		}

		// Damage volume is the convex hull of the two disks (the swept fan)
		// extruded vertically into a flat-topped/-bottomed prism over
		// `meleeHeight`. The physics query uses the convex hull of horizontal
		// ring points sampled on each disk at the top and bottom planes — the
		// hull spans both clusters so the tangent connection between them is
		// filled in automatically, while the shared top/bottom rings give flat
		// caps rather than a rounded capsule. The far disk center is the
		// canonical impact point for whiff / environment fallbacks.
		ConvexPolygonShape3D shape = BuildSweepShape(nearCenter, nearRadius, farCenter, farRadius, halfHeight);
		Vector3 damagePos = farCenter;
		var query = new PhysicsShapeQueryParameters3D
		{
			Shape = shape,
			// Debris rides along here (and in the AoE burst) but nowhere else:
			// this query collects EVERY overlap, so knocking a dropped item
			// about can't cost a mob its hit. See ECollisionLayer.Debris.
			CollisionMask = actor.AttackHurtboxMask | (uint)ECollisionLayer.Debris,
			CollideWithAreas = true,
			CollideWithBodies = false,
		};

		var results = world3D.DirectSpaceState.IntersectShape(query);
		Rid? selfHurtBox = actor.SelfHurtBox?.GetRid();
		// Whether the swing had already landed on something before this tick.
		// Distinguishes the swing's ONE impact moment (the first connect, or the
		// closing tick of a swing that never connects) from later ticks of the
		// same window, which only need their own per-victim impact fx.
		bool connectedBefore = alreadyHit.Count > 0;
		// Durability is spent on the swing's first MOB, not on breakables, so a
		// swing that opened on a crate still wears once it reaches a creature.
		bool mobStruckBefore = AnyMobAmong(alreadyHit);
		bool mobStruck = false;
		EHitResult bestResult = EHitResult.None;
		EDamageTriggerFlags bestTriggers = EDamageTriggerFlags.None;
		Vector3 impactPos = damagePos;
		// Total health damage this swing lands on flesh — drives lifesteal. Armor
		// pings and prop hits don't leech.
		float healthDamageDealt = 0f;
		foreach (var result in results)
		{
			var collider = result["collider"].Obj;
			if (collider is HurtBox hurtBox)
			{
				if (selfHurtBox.HasValue && hurtBox.GetRid() == selfHurtBox.Value)
				{
					continue;
				}
				if (!hurtBox.CanBeHit(hit))
				{
					continue;
				}
				// The volume is a 3m prism and knows nothing of terrain, so it
				// overlaps hurtboxes through a ceiling, floor or thin wall. Checked
				// before the claim so a later tick can still land once the path
				// clears.
				if (!hurtBox.IsReachableFrom(world3D.DirectSpaceState, basePos))
				{
					continue;
				}
				// One hit per target per swing. Add() is the claim: a target
				// already struck by this swing (an earlier tick of the same
				// window) is skipped outright.
				if (!alreadyHit.Add(hurtBox.GetInstanceId()))
				{
					continue;
				}
				// Query first so the impact effect reflects the pre-hit state
				// (e.g. Lethal needs to see the target's current health, not
				// the post-damage zero). Trigger flags ride alongside so a
				// crit/backstab swing layers its tier overlay on the best
				// hurtbox of a multi-target swing.
				// The swing volume has no contact point of its own; the struck
				// body's center is where it meets this target.
				hit.hitPoint = hurtBox.Center;
				HitPrediction prediction = hurtBox.QueryHit(hit);
				EHitResult r = prediction.Result;
				hurtBox.Hit(hit);
				mobStruck |= FindOwningMob(hurtBox) != null;
				if (r == EHitResult.Health || r == EHitResult.Lethal)
				{
					healthDamageDealt += hit.healthDamage;
				}
				if (r == EHitResult.Lethal)
				{
					FireWeaponModOnKill(actor, action, hurtBox);
				}
				if (HitPriority(r) > HitPriority(bestResult))
				{
					bestResult = r;
					bestTriggers = prediction.Triggers;
					impactPos = hurtBox.Center;
				}
			}
		}
		ApplyLifesteal(actor, action, healthDamageDealt);
		if (mobStruck && !mobStruckBefore)
		{
			WearOnStrike(actor.AttackerNode, action.context.primaryItem as WeaponState, ev.durabilityCostOnHit);
			if (actor is Player player)
			{
				(ev.impactFeedback ?? player.data?.meleeHitFeedback)?.Play();
			}
		}

		// Whiff / environment thunk. A window can only be called a whiff once it
		// has closed having never connected — an empty tick mid-window is just a
		// tick the volume happened to be over nothing.
		bool whiffed = bestResult == EHitResult.None && windowEnd && !connectedBefore;
		bool struckEnvironment = false;
		if (whiffed)
		{
			// No hurtbox hit — fall back to environment so a swing into a wall
			// still gets a thunk rather than reading as a whiff.
			var envQuery = new PhysicsShapeQueryParameters3D
			{
				Shape = shape,
				CollisionMask = (uint)ECollisionLayer.Impact,
				CollideWithAreas = false,
				CollideWithBodies = true,
			};
			if (world3D.DirectSpaceState.IntersectShape(envQuery, maxResults: 1).Count > 0)
			{
				struckEnvironment = true;
				SpawnImpact(actor, ev.impactEnvironmentEffect, damagePos);
			}
			else
			{
				SpawnImpact(actor, ev.impactMissEffect, damagePos);
			}
		}
		else if (bestResult != EHitResult.None)
		{
			SpawnImpact(actor, PickImpactScene(ev, bestResult), impactPos);
			SpawnTriggerOverlays(actor, action.selectedTier, bestTriggers, impactPos);
		}

		// The rest is ONCE PER SWING, not once per window tick: the swing's
		// impact moment is the tick it first connects, or the closing tick of a
		// swing that never does.
		if (!whiffed && (connectedBefore || bestResult == EHitResult.None))
		{
			return;
		}
		if (bestResult != EHitResult.None || struckEnvironment)
		{
			EmitImpactNoise(actor, ev, impactPos);
		}

		// Status-effect on-impact bursts (elite lightning aura, shock enchant,
		// etc.) fire at the swing's resolved impact point — the best hurtbox
		// when one was hit, else the swing center. See StatusEffectController.
		actor.TriggerAttackImpact(impactPos);
		// Item-side weapon-mod discharges (a Shocking weapon's chain lightning)
		// fire from the same impact point.
		TriggerWeaponModChains(actor, action, impactPos);
		// On-attack weapon-mod projectiles (a Seeking sword's homing missiles):
		// OnSwing-scoped mods fire on every swing; OnHit-scoped only when a
		// creature was struck.
		FireWeaponModAttackProjectiles(actor, ref action, bestResult != EHitResult.None);
	}

	// Spawn the Melee event's authored smear scene, sized to the live attack
	// shape via WeaponSmear.Initialize so status-effect range / width changes
	// carry through to the visual. Parented to the actor so it inherits facing
	// (the mesh is built in actor-local space pointing along +Z). Returns the
	// spawned smear so future status-driven trail effects (fire, lightning) can
	// be attached as children of it.
	private static WeaponSmear SpawnSmear(IActionActor actor, ItemEvent ev, float range, float nearWidth, float farWidth)
	{
		if (ev.smearEffect == null)
		{
			return null;
		}
		Node3D parent = actor.AttackerNode;
		if (parent == null)
		{
			return null;
		}
		WeaponSmear smear = ev.smearEffect.Instantiate<WeaponSmear>();
		// Configure before AddChild so the geometry is set when _Ready builds
		// the mesh.
		smear.Initialize(range, nearWidth, farWidth, ev.smearClockwise);
		parent.AddChild(smear);
		return smear;
	}

	// Horizontal sample directions for the disk rings (y = 0). More points give
	// a smoother polygonal approximation of each disk; the convex hull of the
	// near + far rings (taken at both the top and bottom planes) is the
	// flat-capped, tangent-joined prism the swing damages.
	private const int SweepRingPoints = 12;
	private static readonly Vector3[] RingDirs = BuildRingDirs();

	private static Vector3[] BuildRingDirs()
	{
		var dirs = new Vector3[SweepRingPoints];
		for (int i = 0; i < SweepRingPoints; i++)
		{
			float a = Mathf.Tau * i / SweepRingPoints;
			dirs[i] = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
		}
		return dirs;
	}

	private static ConvexPolygonShape3D BuildSweepShape(Vector3 nearCenter, float nearRadius, Vector3 farCenter, float farRadius, float halfHeight)
	{
		int n = RingDirs.Length;
		var points = new Vector3[n * 4];
		Vector3 vh = Vector3.Up * halfHeight;
		int p = 0;
		for (int i = 0; i < n; i++)
		{
			Vector3 nearRing = nearCenter + RingDirs[i] * nearRadius;
			Vector3 farRing = farCenter + RingDirs[i] * farRadius;
			points[p++] = nearRing + vh;
			points[p++] = nearRing - vh;
			points[p++] = farRing + vh;
			points[p++] = farRing - vh;
		}
		return new ConvexPolygonShape3D { Points = points };
	}

	// A horizontal ring polyline for debug visualization of one flat cap.
	private static void DebugDrawDisk(Vector3 center, float radius, Color color)
	{
		var ring = new Vector3[SweepRingPoints + 1];
		for (int i = 0; i < SweepRingPoints; i++)
		{
			ring[i] = center + RingDirs[i] * radius;
		}
		ring[SweepRingPoints] = ring[0];
		DebugDraw.Lines(ring, color, MeleeDebugLifetime);
	}

	// `debug_melee` wireframe. Held on screen a little longer than a frame so a
	// swing is readable at speed, but under the shortest authored swing so two
	// swings never overlap into one blob.
	private const float MeleeDebugLifetime = 0.35f;
	private static readonly Color MeleeDebugColor = new Color(1f, 0.55f, 0.15f, 0.55f);

	// The swing's damage volume, drawn as the prism the physics query actually
	// uses: the near and far caps at both planes, the outer tangents that close
	// the hull between them, and vertical edges at the tangent points. Matches
	// BuildSweepShape — change one and change the other.
	private static void DebugDrawSweep(Vector3 nearCenter, float nearRadius, Vector3 farCenter, float farRadius, float halfHeight, Color color)
	{
		Vector3 vh = Vector3.Up * halfHeight;
		DebugDrawDisk(nearCenter + vh, nearRadius, color);
		DebugDrawDisk(nearCenter - vh, nearRadius, color);
		DebugDrawDisk(farCenter + vh, farRadius, color);
		DebugDrawDisk(farCenter - vh, farRadius, color);

		Vector3 axis = farCenter - nearCenter;
		axis.Y = 0f;
		float len = axis.Length();
		// Degenerate fan (the far disk sits on the near one, or swallows it):
		// the caps alone already bound it, so there is no tangent to draw.
		if (len < 0.001f || Mathf.Abs(nearRadius - farRadius) >= len)
		{
			return;
		}
		Vector3 u = axis / len;
		Vector3 side = new Vector3(u.Z, 0f, -u.X);
		// External tangent of the two circles: the touch direction is the axis
		// rotated by the angle whose cosine is the radius difference over the
		// centre distance, taken to either side.
		float cosA = (nearRadius - farRadius) / len;
		float sinA = Mathf.Sqrt(1f - cosA * cosA);
		for (int s = -1; s <= 1; s += 2)
		{
			Vector3 touch = u * cosA + side * (sinA * s);
			Vector3 nearTop = nearCenter + touch * nearRadius + vh;
			Vector3 farTop = farCenter + touch * farRadius + vh;
			DebugDraw.Line(nearTop, farTop, color, MeleeDebugLifetime);
			DebugDraw.Line(nearTop - vh * 2f, farTop - vh * 2f, color, MeleeDebugLifetime);
			DebugDraw.Line(nearTop, nearTop - vh * 2f, color, MeleeDebugLifetime);
			DebugDraw.Line(farTop, farTop - vh * 2f, color, MeleeDebugLifetime);
		}
	}

	public static void DoHitscan(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		// Spent before ResolveHit so the round's mods reach the hit.
		if (!SpendShotRounds(ev, ref action, out ItemData round, out ItemState piece, out int rounds))
		{
			return;
		}
		HitInfo hit = ResolveHit(ev, action, actor);
		if (hit.healthDamage <= 0f && hit.buildups == null)
		{
			return;
		}

		World3D world3D = actor.AttackerNode?.GetWorld3D();
		if (world3D == null)
		{
			return;
		}

		// Per-tier scalars — sampled at activation, stashed on chargeT.
		// Range scales the event's authored hitScanRange (chargedRangeScale
		// multiplier, lerp from 1 at chargeT=0 to chargedRangeScale at
		// chargeT=1). Spread perturbs the aim direction uniformly within a
		// cone whose half-angle = spreadDegrees / lerp(1, chargedAccuracyScale,
		// chargeT) so holding tightens.
		ItemAction tier = action.selectedTier;
		float chargeT = action.chargeT;
		float rangeScale = ResolveRangeScale(action.context.primaryItem as WeaponState, tier, chargeT);
		float spreadHalfAngle = ItemAction.SampleAccuracySpread(tier, chargeT);

		Vector3 origin = actor.ActorWorldPosition + Vector3.Up;
		Vector3 direction = ApplySpread(AimForward(actor, action.context, origin), spreadHalfAngle);
		Vector3 rayEnd = origin + direction * ev.hitScanRange * rangeScale;

		var spaceState = world3D.DirectSpaceState;

		Godot.Collections.Array<Rid> bodyExclude = new();
		if (actor.AttackerNode is CollisionObject3D body)
		{
			bodyExclude.Add(body.GetRid());
		}

		// Clip against environment.
		using var envQuery = PhysicsRayQueryParameters3D.Create(origin, rayEnd);
		envQuery.CollisionMask = (uint)ECollisionLayer.Impact;
		envQuery.CollideWithAreas = false;
		envQuery.CollideWithBodies = true;
		envQuery.Exclude = bodyExclude;
		var envResult = spaceState.IntersectRay(envQuery);

		Vector3 hitPos = rayEnd;
		if (envResult.Count > 0)
		{
			hitPos = (Vector3)envResult["position"];
		}

		// Cast against hurtboxes up to the clipped end point.
		using var hurtQuery = PhysicsRayQueryParameters3D.Create(origin, hitPos);
		hurtQuery.CollisionMask = actor.AttackHurtboxMask;
		hurtQuery.CollideWithAreas = true;
		hurtQuery.CollideWithBodies = false;
		Rid? selfHurtBox = actor.SelfHurtBox?.GetRid();
		if (selfHurtBox.HasValue)
		{
			hurtQuery.Exclude = new Godot.Collections.Array<Rid> { selfHurtBox.Value };
		}

		var hurtResult = spaceState.IntersectRay(hurtQuery);
		EHitResult hitResult = EHitResult.None;
		EDamageTriggerFlags hitTriggers = EDamageTriggerFlags.None;
		HurtBox hitHurtBox = null;
		if (hurtResult.Count > 0)
		{
			var collider = hurtResult["collider"].Obj;
			if (collider is HurtBox hurtBox)
			{
				bool isSelf = selfHurtBox.HasValue && hurtBox.GetRid() == selfHurtBox.Value;
				if (!isSelf && hurtBox.CanBeHit(hit))
				{
					hitPos = (Vector3)hurtResult["position"];
					hit.hitPoint = hitPos;
					// Query before Hit so Lethal sees pre-damage state. See DoMelee.
					HitPrediction prediction = hurtBox.QueryHit(hit);
					hitResult = prediction.Result;
					hitTriggers = prediction.Triggers;
					hurtBox.Hit(hit);
					hitHurtBox = hurtBox;
					if (FindOwningMob(hurtBox) != null)
					{
						WearOnStrike(actor.AttackerNode, action.context.primaryItem as WeaponState, ev.durabilityCostOnHit);
					}
					if (hitResult == EHitResult.Health || hitResult == EHitResult.Lethal)
					{
						ApplyLifesteal(actor, action, hit.healthDamage);
					}
					if (hitResult == EHitResult.Lethal)
					{
						FireWeaponModOnKill(actor, action, hurtBox);
					}
				}
			}
		}

		// Resolve impact: hurtbox first, then environment clip, then air.
		if (hitResult != EHitResult.None)
		{
			SpawnImpact(actor, PickImpactScene(ev, hitResult), hitPos);
			SpawnTriggerOverlays(actor, tier, hitTriggers, hitPos);
		}
		else if (envResult.Count > 0)
		{
			SpawnImpact(actor, ev.impactEnvironmentEffect, hitPos);
		}
		else
		{
			SpawnImpact(actor, ev.impactMissEffect, hitPos);
		}

		// The round lands where the ray ended: in the struck mob, or loose.
		if (rounds > 0 && Sim.Current != null)
		{
			Mob targetMob = hitResult != EHitResult.None ? FindOwningMob(hitHurtBox) : null;
			Sim.Current.LandRecoverableRound(round, piece, targetMob, hitPos, direction);
		}

		if (hitResult != EHitResult.None || envResult.Count > 0)
		{
			EmitImpactNoise(actor, ev, hitPos);
		}

		// Status-effect on-impact bursts fire at the resolved hit point —
		// hurtbox, environment clip, or the ray's air end. See DoMelee.
		actor.TriggerAttackImpact(hitPos);
		TriggerWeaponModChains(actor, action, hitPos);
		// On-attack weapon-mod projectiles (see DoMelee). OnHit fires when the
		// shot connected with a creature.
		FireWeaponModAttackProjectiles(actor, ref action, hitResult != EHitResult.None);

		DebugDraw.Line(origin, hitPos, new Color(1f, 0f, 0f, 0.3f), 0.15f);
	}

	// Chain lightning: from `origin`, repeatedly find a random enemy hurtbox
	// within `chainRange` of the current link and feed it Electrical BUILDUP,
	// hopping up to `maxChains` times. Each link is chosen uniformly at random
	// among all in-range targets not yet struck by THIS chain, so the arc forks
	// unpredictably through a crowd. A link only DISCHARGES (dischargeDamage — a
	// jolt of damage + Dizzy) and passes the arc onward when its shock meter
	// crosses the threshold; the buildup shrinks each hop (chainBuildupFalloff),
	// so the chain dies once a link can't cross. Wet targets are 2x vulnerable to
	// Electrical buildup, so arcs propagate freely through soaked crowds and
	// fizzle on dry ones. Shared by the Shocking weapon mod (player) and the
	// elite lightning aura (goblins); team scoping rides on the attacker's
	// AttackHurtboxMask + the receiver's CanBeHit, like every area hit.
	// Does not re-enter the attack pipeline.
	public static void ApplyChainLightning(IActionActor attacker, ChainLightningData data, Vector3 origin)
	{
		if (attacker == null || data?.shockEffect == null || data.maxChains <= 0 || data.chainRange <= 0f)
		{
			return;
		}
		World3D world3D = attacker.AttackerNode?.GetWorld3D();
		if (world3D == null)
		{
			return;
		}
		Node fxHost = (Node)Sim.Current ?? attacker.AttackerNode?.GetParent();
		Rid? selfHurtBox = attacker.SelfHurtBox?.GetRid();
		var struck = new System.Collections.Generic.HashSet<ulong>();
		var sphere = new SphereShape3D { Radius = data.chainRange };
		Vector3 current = origin;
		float buildup = data.buildupPerHit;

		// Bolt from the attacker (weapon) to the impact point — the "zap the thing
		// you hit" arc. Drawn even if no chain link is found.
		SpawnChainArc(fxHost, data.boltFx, attacker.ActorWorldPosition, origin);
		for (int hop = 0; hop < data.maxChains; hop++)
		{
			var query = new PhysicsShapeQueryParameters3D
			{
				Shape = sphere,
				Transform = new Transform3D(Basis.Identity, current),
				CollisionMask = attacker.AttackHurtboxMask,
				CollideWithAreas = true,
				CollideWithBodies = false,
			};
			var results = world3D.DirectSpaceState.IntersectShape(query, maxResults: 32);
			// Reservoir-sample one eligible target (k=1) so every in-range,
			// not-yet-struck, hittable enemy is equally likely without allocating
			// a candidate list.
			HurtBox pick = null;
			int seen = 0;
			foreach (var result in results)
			{
				if (result["collider"].Obj is not HurtBox hurtBox)
				{
					continue;
				}
				Rid rid = hurtBox.GetRid();
				if ((selfHurtBox.HasValue && rid == selfHurtBox.Value) || struck.Contains(rid.Id))
				{
					continue;
				}
				if (!CanChainTo(hurtBox, data, attacker))
				{
					continue;
				}
				// The sphere reaches through rock; the arc must not.
				if (!hurtBox.IsReachableFrom(world3D.DirectSpaceState, current))
				{
					continue;
				}
				seen++;
				if (GD.Randi() % (uint)seen == 0)
				{
					pick = hurtBox;
				}
			}
			if (pick == null)
			{
				break;
			}
			struck.Add(pick.GetRid().Id);
			Vector3 from = current;
			// The body, not the feet: the next hop's reach rays start here, and a
			// ray from the feet starts on the ground the target stands on.
			Vector3 targetPos = pick.Center;
			// Bolt from the previous link (or the impact point on the first hop) to
			// this one — drawn whether or not the link crosses, so a fizzled arc
			// still visibly reaches the target before dying.
			SpawnChainArc(fxHost, data.boltFx, from, targetPos);
			current = targetPos;

			// Feed the link's shock meter (folding its Electrical resistance /
			// wetness) and discharge + continue only when it crosses.
			bool crossed = ApplyShockBuildup(pick, data.shockEffect, buildup);
			if (CVars.debugAoe.Value)
			{
				DebugDraw.Line(from, targetPos, new Color(0.6f, 0.85f, 1f, crossed ? 0.9f : 0.35f), 0.2f);
			}
			if (!crossed)
			{
				break;
			}
			if (data.dischargeDamage != null)
			{
				pick.Hit(new HitInfo(data.dischargeDamage, attacker.AttackerNode, Vector3.Zero, attacker.ActorTeam));
			}
			if (data.fx != null && fxHost != null)
			{
				Fx.Create(data.fx, fxHost, targetPos);
			}
			buildup *= data.chainBuildupFalloff;
		}
	}

	// A hurtbox is a valid chain link if the discharge (or, when none is
	// authored, a neutral electrical probe) would be accepted by its team filter.
	private static bool CanChainTo(HurtBox hurtBox, ChainLightningData data, IActionActor attacker)
	{
		if (data.dischargeDamage == null)
		{
			return true;
		}
		HitInfo probe = new HitInfo(data.dischargeDamage, attacker.AttackerNode, Vector3.Zero, attacker.ActorTeam);
		return hurtBox.CanBeHit(probe);
	}

	// Route a shock buildup contribution to whichever actor owns `hurtBox` and
	// report whether it crossed the threshold. Mob and Player both fold their own
	// Electrical resistance / wetness in AddCombatBuildup; ownerless hurtboxes
	// (props) can't be shocked, so the chain stops on them.
	private static bool ApplyShockBuildup(HurtBox hurtBox, StatusEffectData shockEffect, float amount)
	{
		Mob mob = FindOwningMob(hurtBox);
		if (mob != null)
		{
			return mob.ApplyCombatBuildup(shockEffect, amount);
		}
		Player player = FindOwningPlayer(hurtBox);
		return player != null && player.ApplyCombatBuildup(shockEffect, amount);
	}

	// Shortest arc we bother drawing — below this the two points are effectively
	// coincident (e.g. a chain link landing on the impact point) and a bolt would
	// just be a degenerate speck.
	private const float MinChainArcLength = 0.4f;

	// Spawn one chain-lightning bolt arc between two world points, skipping
	// degenerate near-zero arcs. No-op if the data has no boltFx wired.
	private static void SpawnChainArc(Node host, PackedScene boltFx, Vector3 from, Vector3 to)
	{
		if (boltFx == null || host == null || from.DistanceTo(to) <= MinChainArcLength)
		{
			return;
		}
		LightningBolt.CreateArc(host, boltFx, from, to);
	}

	// Fire the firing weapon's item-side chain-lightning mods at `position` (a
	// swing's impact point / a hitscan's hit point), scope-filtered to the firing
	// charge tier. Works for any attacker whose action carries a WeaponState as
	// primaryItem — the player's modded weapons and elite mobs (whose signature
	// Lightning mod is composed onto their natural weapon) alike.
	private static void TriggerWeaponModChains(IActionActor actor, in PlayerAction action, Vector3 position)
	{
		if (action.context.primaryItem is not WeaponState weapon)
		{
			return;
		}
		Godot.Collections.Array<ChainLightningData> chains = weapon.statusEffects.WeaponModChainLightning(WeaponModTier.Of(weapon, action.selectedTier));
		if (chains == null)
		{
			return;
		}
		for (int i = 0; i < chains.Count; i++)
		{
			ApplyChainLightning(actor, chains[i], position);
		}
	}


	// Walks up from a HurtBox's tree position looking for the owning Mob.
	// Mobs author the HurtBox as a child Area3D, so walking GetParent() will
	// always find the Mob within a handful of hops. Non-mob hurtboxes (the
	// player's own, environmental damageables) return null and fall through
	// to the loose-loot path.
	// Whether any hurtbox this swing already struck (DoMelee's alreadyHit) belongs
	// to a mob.
	private static bool AnyMobAmong(System.Collections.Generic.HashSet<ulong> hurtBoxIds)
	{
		foreach (ulong id in hurtBoxIds)
		{
			if (GodotObject.InstanceFromId(id) is Node node && FindOwningMob(node) != null)
			{
				return true;
			}
		}
		return false;
	}

	public static Mob FindOwningMob(Node node)
	{
		while (node != null)
		{
			if (node is Mob mob)
			{
				return mob;
			}
			node = node.GetParent();
		}
		return null;
	}

	// Player counterpart to FindOwningMob — walks up from a hurtbox to the owning
	// Player (the player authors its HurtBox as a child), or null for non-player
	// boxes. Used by the chain-lightning shock path to reach the receiver's
	// buildup meter regardless of whether the link is a mob or the player.
	public static Player FindOwningPlayer(Node node)
	{
		while (node != null)
		{
			if (node is Player player)
			{
				return player;
			}
			node = node.GetParent();
		}
		return null;
	}

	// Spawns a Projectile at the actor's position. Two flight modes:
	//
	// Flat (default, `projectileArcing = false`): flies along the actor's
	// forward with the tier's accuracy spread applied. Damage on impact
	// comes from ResolveHit — same template precedence as melee/hitscan.
	// Mirrors DoHitscan's spread/range scaling so a single weapon can swap
	// between hitscan and projectile without re-authoring its curves.
	//
	// Arcing (`projectileArcing = true`): a gravity-driven, COLLISION-RESPECTING
	// lob. For the player this fires the exact arc the Arced-aim reticle
	// previewed (it solved launch speed + pitch and published the velocity);
	// `projectileLifetimeSeconds` is the fuse cap, not an exact flight time. The
	// projectile detonates on the first surface / creature it meets or at the
	// fuse, whichever is first, so it can't pass through walls or bury itself.
	// Used for delivery-style attacks (thrown explosive); pairs with an authored
	// `impactEvent` that fires at the landing point.
	public static void DoProjectile(IActionActor actor, ItemEvent ev, ref PlayerAction action, DamageData damageOverride = null, bool weaponShot = false)
	{
		if (ev.projectileScene == null)
		{
			return;
		}
		// Spent before ResolveHit so the round's mods reach the shot. Only the
		// weapon's own timeline shot spends; a mod-spawned missile is free.
		ItemData round = null;
		ItemState piece = null;
		int rounds = 0;
		if (weaponShot && !SpendShotRounds(ev, ref action, out round, out piece, out rounds))
		{
			return;
		}
		HitInfo hit = ResolveHit(ev, action, actor, damageOverride);
		if (hit.healthDamage <= 0f && hit.buildups == null)
		{
			return;
		}

		Node3D attacker = actor.AttackerNode;
		Node parent = attacker?.GetParent();
		if (parent == null)
		{
			return;
		}

		ItemAction tier = action.selectedTier;
		// Projectiles launch from the actor's chest, ArcLaunchHeight above the feet
		// — also the drop an arced hump uses to bottom out at foot level.
		Vector3 origin = actor.ActorWorldPosition + Vector3.Up * ArcLaunchHeight;

		WeaponState firingWeapon = action.context.primaryItem as WeaponState;
		DamageData damageData = damageOverride ?? firingWeapon?.data?.GetDamage(ev.damageProfileKey);
		Rid? excludeBody = (attacker is CollisionObject3D body) ? body.GetRid() : null;
		ProjectileImpact impact = new ProjectileImpact
		{
			miss = ev.impactMissEffect,
			environment = ev.impactEnvironmentEffect,
			health = ev.impactHealthEffect,
			armor = ev.impactArmorEffect,
			lethal = ev.impactLethalEffect,
			crit = tier?.impactCritEffect,
			backstab = tier?.impactBackstabEffect,
			sourceWeapon = firingWeapon,
			durabilityCostOnHit = weaponShot ? ev.durabilityCostOnHit : 0f,
			impactDecibels = ev.impactDecibels,
		};

		// Flat shots recompute their spread per shot inside the launch loop below;
		// arced lobs solve one launch velocity here and reuse it. flatSpreadHalfAngle
		// is captured here so the loop can re-sample ApplySpread for a volley.
		Vector3 velocity = Vector3.Zero;
		float flatSpreadHalfAngle = 0f;
		float lifetime;
		float gravity = 0f;
		bool noCollide = false;
		bool bounce = false;
		float bounciness = 0f;
		float friction = 0f;
		if (ev.projectileArcing)
		{
			// lifetime is the FUSE; the hump's shape/feel is the (shorter) arc
			// duration, so the lob keeps falling/bouncing past its landing. The
			// launch velocity lands the lob on the reticle cursor (player) or the
			// aim target (mob) — see TrySolveArcLaunch.
			lifetime = ev.projectileLifetimeSeconds;
			// Charge ramp scales the throw's max horizontal reach (and with it the
			// max launch speed, reach / fuse).
			float arcRangeScale = ResolveRangeScale(firingWeapon, tier, action.chargeT);
			if (!TrySolveArcLaunch(actor, ev, action.context, origin, arcRangeScale, out velocity, out gravity, out Vector3 landing))
			{
				return;
			}
			// Bounces off solids it meets before the fuse, then detonates at
			// `lifetime` — so it can't pass through walls, and emergent hits (a
			// grenade rebounding off a wall around a corner) just work. Fragile
			// lobs drop out of bounce mode below.
			noCollide = false;
			bounce = true;
			bounciness = ev.projectileBounciness;
			friction = ev.projectileFriction;
			// Telegraph the landing point so the target can read and dodge the lob.
			if (ev.projectileTargetPreview != null)
			{
				SpawnArcTelegraph(ev.projectileTargetPreview, landing, parent, lifetime);
			}
		}
		else
		{
			// Flat flight: per-tier spread + range scalars (same convention as
			// DoHitscan). rangeScale shortens lifetime so reach drops
			// proportionally; speed stays constant so flight feel doesn't change.
			// The actual launch velocity is sampled per shot in the loop below.
			float chargeT = action.chargeT;
			flatSpreadHalfAngle = ItemAction.SampleAccuracySpread(tier, chargeT);
			float rangeScale = ResolveRangeScale(firingWeapon, tier, chargeT);
			lifetime = ev.projectileLifetimeSeconds * rangeScale;
		}

		// Compose this shot's weapon mods (loot / ItemDescriptor onto
		// WeaponState.statusEffects): the event's authored pierce base maxed
		// against every active mod that reaches this charge tier. A mod reaches
		// the shot when it's AllAttacks-scoped or its SpecificCharge index matches
		// the firing tier (resolved by position in the weapon's action profile).
		int pierceCount = Mathf.Max(0, ev.pierceCount);
		// Charge tier used to scope this shot's weapon mods; None (no weapon / not
		// found) matches only AllAttacks-scoped, non-chargedOnly mods.
		WeaponModTier firingTier = WeaponModTier.Of(firingWeapon, tier);
		// Vampiric (lifesteal) fraction this shot carries — applied in-flight when
		// it deals health damage, healing the firer back.
		float lifestealFraction = 0f;
		// Flat stamina refunded to the firer on each creature this shot strikes
		// (the ranged stamina-recharge mod).
		float staminaOnHit = 0f;
		// On-hit effect contributions (a Flaming bow's Burning applied immediately,
		// a Venomous shot's Poison buildup) the shot adds to each creature it
		// strikes. The projectile rebuilds its HitInfo from the raw DamageData, so
		// these are passed in rather than riding the ResolveHit hit.
		Godot.Collections.Array<StatusEffectBuildup> onHitBuildups = null;
		// Chain-lightning mods (Shocking bow) discharge from each creature the
		// shot strikes.
		Godot.Collections.Array<ChainLightningData> chainLightning = null;
		// On-kill mods (Explosive Corpse) fire at each creature the shot kills.
		Godot.Collections.Array<ItemEvent> onKillEvents = null;
		// Knockback mod — extra shove + stagger added to each hit.
		float knockbackBonus = 0f;
		float knockbackTimeBonus = 0f;
		// Blunt mod — extra armor chip added to each hit.
		float bluntBonus = 0f;
		// Loop fx the mods attach to the shot (a Flaming bow's flaming arrows),
		// layered on top of any intrinsic trail authored as a child Fx of the
		// projectile scene.
		Godot.Collections.Array<PackedScene> projectileFx = null;
		// Composed weapon level doubles the shot's damage per level (2^level);
		// threaded through Launch since the projectile rebuilds its HitInfo from
		// raw DamageData and never sees ResolveHit's scaling. The per-level offense
		// scale (a Ranged forge upgrade's level, or a mob's Level) folds into the
		// damage multiplier and rides `potency` so a leveled shot's status effects
		// TICK harder (bigger numbers) rather than piling extra stacks.
		float levelScale = actor.OutgoingLevelScale(action.context.sourceSlot ?? EInventorySlot.None);
		float damageMultiplier = (firingWeapon?.DamageMultiplier ?? 1f) * levelScale;
		float potency = levelScale;
		float chargeDamageScale = ItemAction.SampleDamageScale(tier, action.chargeT);
		float chargeArmorPenetrationBonus = ItemAction.SampleArmorPenetrationBonus(tier, action.chargeT);
		if (firingWeapon != null)
		{
			pierceCount = System.Math.Max(pierceCount, firingWeapon.statusEffects.ProjectilePierceCount(firingTier));
			lifestealFraction = firingWeapon.statusEffects.Vampiric(firingTier);
			staminaOnHit = firingWeapon.statusEffects.StaminaOnHit(firingTier);
			onHitBuildups = firingWeapon.statusEffects.WeaponModOnHitBuildups(firingTier);
			chainLightning = firingWeapon.statusEffects.WeaponModChainLightning(firingTier);
			onKillEvents = firingWeapon.statusEffects.WeaponModOnKillEvents(firingTier);
			knockbackBonus = firingWeapon.statusEffects.WeaponModKnockbackBonus(firingTier);
			knockbackTimeBonus = firingWeapon.statusEffects.WeaponModKnockbackTimeBonus(firingTier);
			bluntBonus = firingWeapon.statusEffects.WeaponModBluntBonus(firingTier);
			projectileFx = firingWeapon.statusEffects.WeaponModProjectileFx(firingTier);
		}

		// Fragile: a lob that would normally bounce and wait out its fuse instead
		// shatters on the first surface / creature it touches. Sourced from either
		// the event's intrinsic projectileFragile flag (mob attacks, born-fragile
		// weapons) or a Fragile weapon mod (ArcDetonatesOnContact unifies both).
		// Disabling bounce drops the projectile into its default
		// collision-detonation path (the first solid OR hurtbox ends it and fires
		// impactEvent there); the gravity arc is untouched.
		if (bounce && ArcDetonatesOnContact(ev, firingWeapon, firingTier))
		{
			bounce = false;
		}

		// Launch ("muzzle") cue, fired once at the origin regardless of shot count —
		// the per-event fx field (a fire hiss, a muzzle puff). Its -Z faces down the
		// unspread shot so directional particles blow forward. Distinct from the
		// per-result impact fx the projectile spawns where it lands.
		if (ev.fx != null)
		{
			Vector3 launchDir = ev.projectileArcing ? velocity : AimForward(actor, action.context, origin);
			Fx.Create(ev.fx, parent, new Transform3D(LaunchBasis(launchDir), origin), null);
		}

		// Fire one shot, or a fanned volley when projectileCount > 1. A flat volley
		// re-samples the accuracy spread per shot so the shots spread out; an arced
		// lob reuses the single solved launch velocity.
		int projectileCount = ev.ResolveProjectileCount(action.chargeT);
		for (int shot = 0; shot < projectileCount; shot++)
		{
			// One projectile per round spent carries it; the rest of a volley (a
			// blunderbuss's pellets) leave nothing.
			impact.round = shot < rounds ? round : null;
			impact.roundPiece = shot == 0 ? piece : null;
			Vector3 shotVelocity = velocity;
			if (!ev.projectileArcing)
			{
				Vector3 direction = ApplySpread(AimForward(actor, action.context, origin), flatSpreadHalfAngle);
				shotVelocity = direction * ev.projectileSpeed;
			}
			Projectile.Launch(
				parent,
				ev.projectileScene,
				lifetime,
				origin,
				shotVelocity,
				damageData,
				attacker,
				actor.AttackHurtboxMask,
				actor.SelfHurtBox?.GetRid(),
				excludeBody,
				impact,
				gravity,
				noCollide,
				ev.impactEvent,
				actor.ActorTeam,
				hit.friendlyFire,
				bounce,
				bounciness,
				friction,
				pierceCount,
				lifestealFraction,
				chainLightning,
				knockbackBonus,
				knockbackTimeBonus,
				projectileFx,
				onHitBuildups,
				ev.directHitEvent,
				ev.expirationEvent,
				damageMultiplier,
				potency,
				staminaOnHit,
				onKillEvents,
				bluntBonus,
				chargeDamageScale,
				chargeArmorPenetrationBonus);
		}

		// On-attack mods for a ranged-slot Fairy boon: a bow shot is a Projectile
		// attack, so DoProjectile is where its body-mod missiles get a chance to
		// fire. Gated by weaponShot, set only for the PRIMARY weapon attack
		// (ActionRunner's timeline dispatch) — the mod-spawned missiles re-enter
		// DoProjectile with the flag false, so they never spawn more missiles.
		// connected is unknown at launch, so only OnSwing-triggered mods fire here.
		if (weaponShot)
		{
			FireWeaponModAttackProjectiles(actor, ref action, false);
		}
	}

	// Range multiplier for a ranged event fired from `tier` at `chargeT`: the
	// tier's charge ramp times the weapon's reach mods. Shared by the handlers and
	// the aim previews (Player.GetWeaponRange, the reticle) so they agree.
	public static float ResolveRangeScale(WeaponState weapon, ItemAction tier, float chargeT)
	{
		return ItemAction.SampleRangeScale(tier, chargeT) * WeaponRangeScale(weapon, tier);
	}

	// The weapon's reach-mod multiplier at `tier` alone (melee reach has no charge
	// ramp). 1 for a null weapon (mob natural attacks with no WeaponState).
	public static float WeaponRangeScale(WeaponState weapon, ItemAction tier)
	{
		if (weapon?.statusEffects == null)
		{
			return 1f;
		}
		return weapon.statusEffects.WeaponModRangeScale(WeaponModTier.Of(weapon, tier));
	}

	// Knockback mod: a farther shove, and the hit becomes Knockback so knockback
	// resistance applies to it like any authored shove.
	public static void AddKnockbackBonus(ref HitInfo hit, float distance, float time)
	{
		if (distance <= 0f && time <= 0f)
		{
			return;
		}
		hit.knockbackDistance += distance;
		hit.knockbackTime += time;
		hit.tags |= EHitTag.Knockback;
	}

	// Blunt mod: more armor chip, and the hit becomes Blunt so blunt resistance
	// scales it like any authored blunt hit.
	public static void AddBluntBonus(ref HitInfo hit, float bonus)
	{
		if (bonus <= 0f)
		{
			return;
		}
		hit.blunt += bonus;
		hit.tags |= EHitTag.Blunt;
	}

	// Single source of truth for "does this arced lob shatter on first contact?":
	// true when it carries an impactEvent (the shatter payload) AND is fragile
	// from either source — the event's intrinsic projectileFragile flag (works
	// for mobs, which have no WeaponState) or a Fragile weapon mod on the firing
	// weapon at the given charge tier. Shared by the throw (DoProjectile), the
	// reticle's dotted preview (AimingReticle.SolveArcForward), and the mob arc
	// path so all three agree.
	public static bool ArcDetonatesOnContact(ItemEvent ev, WeaponState weapon, WeaponModTier tier)
	{
		if (ev == null || ev.impactEvent == null)
		{
			return false;
		}
		return ev.projectileFragile
			|| (weapon != null && weapon.statusEffects.ProjectilesDetonateOnContact(tier));
	}

	// Solve an arced lob's launch velocity (and report the predicted landing
	// point for telegraphs). The hump is fixed-shape: vertical = rise under
	// gravity; horizontal lands ON the aim point over the fuse — launch speed
	// = aimDistance / fuse, with aimDistance capped at the charge-scaled reach
	// (projectileMaxRange × rangeScale, the single authored range). A targeted
	// throw (mob attacks set ActionContext.target) aims at the target's body
	// center; the player's throw aims at the reticle cursor — the identical
	// formula the reticle previews (AimingReticle.SolveArcToCursor), so no
	// solved velocity needs to pass between the reticle and the throw. Returns
	// false when the arc can't be built (bad tuning, or no aim source).
	private static bool TrySolveArcLaunch(IActionActor actor, ItemEvent ev, in ActionContext context,
		Vector3 origin, float rangeScale, out Vector3 velocity, out float gravity, out Vector3 landing)
	{
		velocity = Vector3.Zero;
		gravity = 0f;
		landing = origin;
		float fuse = ev.projectileLifetimeSeconds;
		if (fuse <= 0f || ev.projectileArcRise <= 0f || ev.projectileGravity <= 0f || ev.projectileMaxRange <= 0f)
		{
			return false;
		}
		gravity = ev.projectileGravity;
		float launchVy = AimingReticle.ArcLaunchVerticalSpeed(ev.projectileArcRise, gravity);
		float reach = ev.projectileMaxRange * rangeScale;
		Vector3 aimPoint;
		float landingY = origin.Y;
		if (context.target is IAimTarget aim && GodotObject.IsInstanceValid(context.target))
		{
			// Lob toward the target's body center, landing on it when inside reach.
			aimPoint = aim.AimCenter;
			// Anchor the telegraph at the target's foot height under the throw's
			// XZ endpoint (the target stands on the ground the lob falls toward).
			landingY = context.target.GlobalPosition.Y;
		}
		else if (actor is Player player && player.AimingReticle != null
			&& player.AimingReticle.HasAimWorldPosition)
		{
			// The player's aimed throw lands on the reticle cursor.
			aimPoint = player.AimingReticle.AimWorldPosition;
		}
		else
		{
			return false;
		}
		float dx = aimPoint.X - origin.X;
		float dz = aimPoint.Z - origin.Z;
		float rawDist = Mathf.Sqrt(dx * dx + dz * dz);
		Vector3 bearing = rawDist > 1e-4f ? new Vector3(dx, 0f, dz) / rawDist : Vector3.Forward;
		// A lock / cursor persisting past reach still throws only to reach, in the
		// aim point's bearing — the arc falls short rather than stretching.
		float horizDist = Mathf.Min(rawDist, reach);
		velocity = bearing * (horizDist / fuse) + Vector3.Up * launchVy;
		landing = new Vector3(origin.X + bearing.X * horizDist, landingY, origin.Z + bearing.Z * horizDist);
		return true;
	}

	// Drop an arced shot's landing telegraph: instantiate the preview decal at
	// the landing point, parented to the Sim so it outlives the firing actor,
	// and arm its self-fade to roughly the lob's flight time. No-op if the scene
	// isn't a GroundDecalPreview.
	private static void SpawnArcTelegraph(PackedScene scene, Vector3 position, Node parent, float lifetimeSeconds)
	{
		Node host = (Node)Sim.Current ?? parent;
		if (scene == null || host == null)
		{
			return;
		}
		if (scene.Instantiate() is not GroundDecalPreview preview)
		{
			return;
		}
		preview.Initialize(lifetimeSeconds);
		host.AddChild(preview);
		preview.GlobalPosition = position;
	}

	// Lifesteal: heal the attacker by the firing weapon's vampiric fraction of
	// the health damage just dealt by a landed melee/hitscan hit, and refund the
	// weapon's flat stamina-on-hit amount. No-op for mob attacks (no WeaponState),
	// zero damage, or a weapon carrying neither mod at the firing charge tier. Read
	// off the weapon's composed mods the same way DoProjectile reads pierce / detonate.
	private static void ApplyLifesteal(IActionActor actor, in PlayerAction action, float healthDamageDealt)
	{
		if (healthDamageDealt <= 0f)
		{
			return;
		}
		if (action.context.primaryItem is not WeaponState weapon)
		{
			return;
		}
		WeaponModTier modTier = WeaponModTier.Of(weapon, action.selectedTier);
		float fraction = weapon.statusEffects.Vampiric(modTier);
		if (fraction > 0f)
		{
			actor.Heal(healthDamageDealt * fraction);
		}
		float stamina = weapon.statusEffects.StaminaOnHit(modTier);
		if (stamina > 0f)
		{
			actor.RestoreStamina(stamina);
		}
	}

	// Launch any attack-triggered on-attack-projectile mods for this attack: a
	// "Seeking" sword's missiles (composed onto the wielding weapon) and a Fairy
	// boon's missiles (carried on the actor's body, fired regardless of weapon).
	// `connected` is true when the attack landed on a creature — it adds the OnHit
	// trigger to the query; OnSwing-scoped mods fire either way. Each event is
	// dispatched through DoProjectile, reusing the full projectile path (spread,
	// aim, damage resolution, and the wielding weapon's other composed mods); the
	// body mods pass their own intrinsic damage since they may fire with no
	// weapon profile to resolve against. Called at the tail of DoMelee / DoHitscan
	// and (for the primary attack only) DoProjectile; the missiles it spawns
	// re-enter DoProjectile with weaponShot=false, so there's no recursion.
	private static void FireWeaponModAttackProjectiles(IActionActor actor, ref PlayerAction action, bool connected)
	{
		EWeaponModAttackTrigger trigger = EWeaponModAttackTrigger.OnSwing;
		if (connected)
		{
			trigger |= EWeaponModAttackTrigger.OnHit;
		}
		// Weapon-composed mods (a Seeking sword): the missiles resolve their damage
		// off the wielding weapon's own damageProfiles via the event's damageProfileKey.
		if (action.context.primaryItem is WeaponState weapon)
		{
			Godot.Collections.Array<ItemEvent> events = weapon.statusEffects.WeaponModOnAttackEvents(WeaponModTier.Of(weapon, action.selectedTier), trigger);
			if (events != null)
			{
				for (int i = 0; i < events.Count; i++)
				{
					ItemEvent ev = events[i];
					if (ev != null)
					{
						DoProjectile(actor, ev, ref action);
					}
				}
			}
		}
		// Body-carried mods (a Fairy boon's homing missiles): fire regardless of
		// which weapon is wielded, but scoped to the slot this attack came from
		// (a melee-slot boon vs a ranged-slot boon), each carrying its own
		// intrinsic damage. sourceSlot is null for non-slot attacks (mobs) — those
		// only match a None-slot (any) body mod.
		EInventorySlot slot = action.context.sourceSlot ?? EInventorySlot.None;
		Godot.Collections.Array<WeaponModData> bodyMods = actor.BodyOnAttackMods(trigger, slot);
		if (bodyMods != null)
		{
			for (int i = 0; i < bodyMods.Count; i++)
			{
				WeaponModData mod = bodyMods[i];
				if (mod?.onAttackEvent != null)
				{
					DoProjectile(actor, mod.onAttackEvent, ref action, mod.projectileDamage);
				}
			}
		}
	}

	// Position-aware sub-dispatcher for projectile impactEvents (and any
	// future "fire at a point" sources). Subset of DispatchEvent because
	// most handlers need an action context (selectedTier, primaryItem,
	// chargeT, etc.) we don't have here. Supports AreaBurst, Projectile (an
	// arcing lob popped up from the point — see LaunchAtPosition), SpawnAreaEffect,
	// CameraShake, ScreenFlash and Noise — the "arcing shot lands → burst at the
	// landing point" path. Other handlers no-op silently; their authored fields
	// on the nested event just get ignored. `source` is the shooter, or null
	// once it is gone. `damageMultiplier` / `potency` are the level scale of
	// whatever fired this, carried onto the burst and any projectile it launches.
	public static void DispatchAtPosition(ItemEvent ev, Vector3 position, Node parent, Node source, WeaponData sourceWeaponData, ETeam attackerTeam,
		float damageMultiplier = 1f, float potency = 1f)
	{
		if (ev == null) { return; }
		if ((ev.type & EItemEventType.AreaBurst) != 0)
		{
			AreaBurst.Fire(ev.areaBurst, (Sim.Current as Node3D) ?? (parent as Node3D), position, source, attackerTeam,
				damageMultiplier: damageMultiplier, potency: potency);
		}
		if ((ev.type & EItemEventType.Projectile) != 0)
		{
			LaunchAtPosition(ev, position, (Node)Sim.Current ?? parent, source, attackerTeam, damageMultiplier, potency);
		}
		if ((ev.type & EItemEventType.SpawnAreaEffect) != 0 && ev.areaEffectScene != null)
		{
			Node host = (Node)Sim.Current ?? parent;
			if (host != null)
			{
				Node3D instance = ev.areaEffectScene.Instantiate<Node3D>();
				// Apply weapon-side overrides BEFORE AddChild — DamageZone's
				// _Ready builds its interval HitInfos from the (possibly
				// overridden) damageIntervals, so the override has to land
				// first.
				if (instance is GasCloud cloud)
				{
					ResolveAreaPayload(ev, sourceWeaponData,
						out ContinuousDamageData continuous,
						out Godot.Collections.Array<IntervalDamageEntry> intervals);
					cloud.Initialize(ev, continuous, intervals, attackerTeam);
				}
				host.AddChild(instance);
				instance.GlobalPosition = position;
			}
		}
		if ((ev.type & EItemEventType.CameraShake) != 0)
		{
			GameCamera cam = GameCamera.Current;
			if (cam != null)
			{
				Vector3 playerPos = GameClient.Current?.Player?.GlobalPosition ?? position;
				cam.Shake.AddImpulse(ev.cameraShakeMagnitude, ev.cameraShakeDuration, position, ev.cameraShakeRange, playerPos);
			}
		}
		if ((ev.type & EItemEventType.ScreenFlash) != 0)
		{
			ScreenEffectsController.Current?.Flash(ev.screenFlash);
		}
		if ((ev.type & EItemEventType.Noise) != 0)
		{
			Sim.Current?.CreateNoiseEvent(position, ev.noiseDecibels, source as Node3D, ENoiseAudience.All);
		}
	}

	// A Projectile event fired at a point has no aim, so it must be an arcing
	// lob: it pops straight up to projectileArcRise, bounces off solids and
	// fires its impactEvent at the fuse (projectileLifetimeSeconds) — a bomb
	// dropped where the point is. Bounce mode ignores hurtboxes, so the shot's own
	// DamageData is never read; the payload is the impactEvent.
	private static void LaunchAtPosition(ItemEvent ev, Vector3 position, Node parent, Node source, ETeam attackerTeam,
		float damageMultiplier, float potency)
	{
		if (ev.projectileScene == null || parent == null)
		{
			return;
		}
		if (!ev.projectileArcing)
		{
			GD.PushError($"ItemEvent {ev.ResourcePath}: a Projectile fired at a point must be projectileArcing — a flat shot has no direction there.");
			return;
		}
		IActionActor sourceActor = source as IActionActor;
		Rid? excludeBody = source is CollisionObject3D body ? body.GetRid() : null;
		Vector3 velocity = Vector3.Up * AimingReticle.ArcLaunchVerticalSpeed(ev.projectileArcRise, ev.projectileGravity);
		ProjectileImpact impact = new ProjectileImpact
		{
			miss = ev.impactMissEffect,
			environment = ev.impactEnvironmentEffect,
			impactDecibels = ev.impactDecibels,
		};
		Projectile.Launch(
			parent,
			ev.projectileScene,
			ev.projectileLifetimeSeconds,
			position,
			velocity,
			null,
			source,
			sourceActor?.AttackHurtboxMask ?? (uint)ECollisionLayer.HurtBox,
			sourceActor?.SelfHurtBox?.GetRid(),
			excludeBody,
			impact,
			ev.projectileGravity,
			impactEvent: ev.impactEvent,
			attackerTeam: attackerTeam,
			bounce: true,
			bounciness: ev.projectileBounciness,
			friction: ev.projectileFriction,
			directHitEvent: ev.directHitEvent,
			expirationEvent: ev.expirationEvent,
			damageMultiplier: damageMultiplier,
			potency: potency);
	}

	// Fire `events` (a weapon's on-kill mods) at the corpse of a creature its hit
	// just killed. `hurtBox` is the victim's; the events fire from its body
	// center so a dropped bomb falls to the ground the corpse lies on.
	public static void FireOnKillEvents(Godot.Collections.Array<ItemEvent> events, HurtBox hurtBox, Node parent, Node source,
		WeaponData sourceWeaponData, ETeam attackerTeam, float damageMultiplier, float potency)
	{
		if (events == null || hurtBox == null)
		{
			return;
		}
		Vector3 corpse = hurtBox.Center;
		int count = events.Count;
		for (int i = 0; i < count; i++)
		{
			DispatchAtPosition(events[i], corpse, parent, source, sourceWeaponData, attackerTeam, damageMultiplier, potency);
		}
	}

	// FireOnKillEvents for a swing/shot resolved inside an action (melee,
	// hitscan): the weapon's on-kill mods at the firing tier, scaled like the
	// weapon's own direct hits (composed weapon level × per-level offense scale).
	private static void FireWeaponModOnKill(IActionActor actor, in PlayerAction action, HurtBox victim)
	{
		if (action.context.primaryItem is not WeaponState weapon)
		{
			return;
		}
		Godot.Collections.Array<ItemEvent> events = weapon.statusEffects.WeaponModOnKillEvents(WeaponModTier.Of(weapon, action.selectedTier));
		if (events == null)
		{
			return;
		}
		float levelScale = actor.OutgoingLevelScale(action.context.sourceSlot ?? EInventorySlot.None);
		FireOnKillEvents(events, victim, actor.AttackerNode?.GetParent(), actor.AttackerNode, weapon.data, actor.ActorTeam,
			weapon.DamageMultiplier * levelScale, levelScale);
	}

	// Spawns ev.areaEffectScene at the player's aim cursor (when valid) or
	// the actor's feet otherwise. The scene is parented to the Sim so it
	// outlives the actor and stays put as the actor keeps moving. Used for
	// positional-aim AoEs (rain of arrows, fire patch, etc.) whose lifetime
	// and damage ticking live on the spawned scene itself.
	public static void DoSpawnAreaEffect(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if (ev.areaEffectScene == null)
		{
			return;
		}
		Vector3 position = ResolveAimPoint(actor, action.context);
		Node parent = (Node)Sim.Current ?? actor.AttackerNode?.GetParent();
		if (parent == null)
		{
			return;
		}
		Node3D instance = ev.areaEffectScene.Instantiate<Node3D>();
		if (instance is GasCloud cloud)
		{
			WeaponData weaponData = (action.context.primaryItem as WeaponState)?.data;
			ResolveAreaPayload(ev, weaponData,
				out ContinuousDamageData continuous,
				out Godot.Collections.Array<IntervalDamageEntry> intervals);
			cloud.Initialize(ev, continuous, intervals, actor.ActorTeam);
		}
		parent.AddChild(instance);
		instance.GlobalPosition = position;
	}

	// Fires ev.areaBurst at the actor's aim point (see ResolveAimPoint), sparing the actor's own hurtbox.
	public static void DoAreaBurst(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		AreaBurst.Fire(ev.areaBurst, (Sim.Current as Node3D) ?? (actor.AttackerNode?.GetParent() as Node3D),
			ResolveAimPoint(actor, action.context), actor.AttackerNode, actor.ActorTeam, actor.SelfHurtBox?.GetRid());
	}

	// Summons ev.minionSpecies at the actor's aim point (positional cursor when
	// active, else the actor position) and hands it to the summoning weapon,
	// which owns the minion's lifetime — recycling the oldest past its cap and
	// destroying all of them when the weapon is unequipped/removed. The minion
	// spawns on the player team (authored on its MobData) and self-drains via
	// its MobData.spawnStatusEffect, so this handler only spawns + registers.
	// Player-only — mob actors don't summon, and the weapon ownership requires a
	// WeaponState in hand.
	public static void DoSummonMinion(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if (ev.minionSpecies == null || actor is not Player)
		{
			return;
		}
		if (action.context.primaryItem is not WeaponState weapon)
		{
			return;
		}
		Sim sim = Sim.Current;
		if (sim == null)
		{
			return;
		}
		Mob minion = sim.SpawnMob(ev.minionSpecies, ResolveAimPoint(actor, action.context));
		if (minion != null)
		{
			weapon.AddMinion(minion);
		}
	}

	// The actor's current aim point: the player's aim cursor when one is active,
	// otherwise the actor's own world position. Shared by the positional-aim
	// handlers (area effect, area burst, summon) and ActionRunner's
	// channeled-charge zone so they all read the same ground target.
	// The cursor belongs to the ranged weapon — the reticle is driven by that
	// slot alone — so only a ranged-slot action reads it. Melee swings and spells
	// act where the caster stands, even when a stale ranged cursor is still valid.
	public static Vector3 ResolveAimPoint(IActionActor actor, in ActionContext context)
	{
		if (context.sourceSlot == EInventorySlot.WeaponRight
			&& actor is Player player && player.AimingReticle != null && player.AimingReticle.HasAimWorldPosition)
		{
			return player.AimingReticle.AimWorldPosition;
		}
		return actor.ActorWorldPosition;
	}

	// Spawns a channeled-charge zone (GasCloud) at the actor's aim point and
	// returns it so ActionRunner can reposition + free it over the channel's
	// lifetime. The scene's damage is authored in the .tscn; we only stamp the
	// caster's team so the channel spares the caster + allies. Mirrors
	// DoSpawnAreaEffect's parenting (World so it outlives the actor) and the
	// before-AddChild Initialize ordering DamageZone requires.
	public static GasCloud SpawnChannelZone(IActionActor actor, PackedScene scene, float radius, in ActionContext context)
	{
		if (scene == null)
		{
			return null;
		}
		Node parent = (Node)Sim.Current ?? actor.AttackerNode?.GetParent();
		if (parent == null)
		{
			return null;
		}
		Node3D instance = scene.Instantiate<Node3D>();
		if (instance is not GasCloud cloud)
		{
			instance.QueueFree();
			return null;
		}
		cloud.InitializeChannel(actor.ActorTeam, radius);
		parent.AddChild(cloud);
		cloud.GlobalPosition = ResolveAimPoint(actor, context);
		return cloud;
	}

	// Resolves an ItemEvent's SpawnAreaEffect payload against the firing
	// weapon's continuousProfiles / damageProfiles dictionaries (the mob's
	// attack weapon, for mob-spawned zones). weaponData may be null — keys
	// that miss yield no profile and are silently skipped. The returned
	// `intervals` array contains one IntervalDamageEntry per AreaIntervalSpec
	// whose key resolved to a non-null DamageData.
	private static void ResolveAreaPayload(
		ItemEvent ev,
		WeaponData weaponData,
		out ContinuousDamageData continuous,
		out Godot.Collections.Array<IntervalDamageEntry> intervals)
	{
		continuous = null;
		if (!string.IsNullOrEmpty(ev.areaContinuousKey.ToString()))
		{
			continuous = weaponData?.GetContinuousDamage(ev.areaContinuousKey);
		}
		intervals = null;
		if (ev.areaIntervals != null && ev.areaIntervals.Count > 0)
		{
			intervals = new Godot.Collections.Array<IntervalDamageEntry>();
			for (int i = 0; i < ev.areaIntervals.Count; i++)
			{
				AreaIntervalSpec spec = ev.areaIntervals[i];
				if (spec == null)
				{
					continue;
				}
				DamageData damage = weaponData?.GetDamage(spec.damageProfileKey);
				if (damage == null)
				{
					continue;
				}
				intervals.Add(new IntervalDamageEntry
				{
					damage = damage,
					tickInterval = spec.tickInterval,
					tickOnEnter = spec.tickOnEnter,
				});
			}
		}
	}

	// Fires a one-shot camera-shake impulse anchored at the actor's position.
	// Range > 0 lets the driver apply a distance falloff against the player
	// (useful for mob-sourced hits — a far-away ogre stomp shakes less than
	// one in your face). Range == 0 fires at full magnitude regardless of
	// the actor's location, which is the right default for player-sourced
	// melee/hitscan because the actor IS the camera target.
	public static void DoCameraShake(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		GameCamera cam = GameCamera.Current;
		if (cam == null) { return; }
		Vector3 playerPos = GameClient.Current?.Player?.GlobalPosition ?? actor.ActorWorldPosition;
		cam.Shake.AddImpulse(ev.cameraShakeMagnitude, ev.cameraShakeDuration, actor.ActorWorldPosition, ev.cameraShakeRange, playerPos);
	}

	// Plays ev.screenFlash for the PLAYER's own actions only — mobs wield the
	// same WeaponData, and a goblin's pistol must not flash the screen. The
	// projectile-impact ScreenFlash in DispatchAtPosition is the in-world
	// counterpart and is not gated.
	public static void DoScreenFlash(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if (actor is Player)
		{
			ScreenEffectsController.Current?.Flash(ev.screenFlash);
		}
	}

	// Fires a one-shot controller-rumble impulse anchored at the actor's
	// position. Same distance-falloff semantics as DoCameraShake (range == 0 =
	// full magnitude, the right default for player-sourced actions since the
	// player holds the pad). No-op when no GameClient (e.g. headless).
	public static void DoControllerRumble(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		GameClient client = GameClient.Current;
		if (client == null) { return; }
		Vector3 playerPos = client.Player?.GlobalPosition ?? actor.ActorWorldPosition;
		client.Rumble.AddImpulse(ev.controllerRumbleWeak, ev.controllerRumbleStrong, ev.controllerRumbleDuration, actor.ActorWorldPosition, ev.controllerRumbleRange, playerPos);
	}

	// A wet gun's shot failing to go off (WeaponData.wetMisfireChance). Rolled
	// when the shot event fires, so a delayed shot (the musket) misfires after
	// its windup. The load is still spent. True = the caller must skip the whole
	// event, recoil and shot anim included.
	public static bool TryMisfire(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if ((ev.type & EItemEventType.Projectile) == 0 || (ev.type & EItemEventType.UseAmmo) == 0)
		{
			return false;
		}
		if (action.context.primaryItem is not WeaponState weapon || weapon.data == null || weapon.data.wetMisfireChance <= 0f)
		{
			return false;
		}
		if (actor is not Player player || !player.IsItemWet(weapon) || GD.Randf() >= weapon.data.wetMisfireChance)
		{
			return false;
		}

		SpendShotRounds(ev, ref action, out _, out _, out _);
		ulong lockoutMs = (ulong)(weapon.data.misfireCooldownSeconds * 1000f);
		ulong readyMs = actor.GameTimeMs + lockoutMs;
		if (readyMs > weapon.cooldownExpireMs)
		{
			weapon.cooldownExpireMs = readyMs;
			weapon.cooldownDurationMs = lockoutMs;
		}

		Vector3 origin = actor.ActorWorldPosition + Vector3.Up * ArcLaunchHeight;
		Node parent = actor.AttackerNode?.GetParent();
		if (weapon.data.misfireEffect != null && parent != null)
		{
			Fx.Create(weapon.data.misfireEffect, parent, origin);
		}
		GameClient.Current?.onHudText?.Invoke(origin, Loc.Get(Loc.Keys.combat_misfire), EHudTextType.Info);
		return true;
	}

	public static void DoUseAmmo(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		// A shot spends its own rounds, so they can land.
		if ((ev.type & (EItemEventType.Projectile | EItemEventType.Hitscan)) != 0)
		{
			return;
		}
		SpendShotRounds(ev, ref action, out _, out _, out _);
	}

	// Spend the rounds an ammo event fires (ItemEvent.ammoCost): units of the
	// wielder's loaded ammo, or of a thrown weapon's own stack, and point the
	// weapon's mod reads at that round. False when the weapon needs rounds and has
	// none. `round` is the item a landed shot leaves; null for an event that spends
	// nothing (no UseAmmo flag, a weapon that needs no ammo, a mob's shot — a mob
	// carries no inventory). `piece` is that very item when it is one of a kind
	// (Inventory.SpendRounds).
	static bool SpendShotRounds(ItemEvent ev, ref PlayerAction action, out ItemData round, out ItemState piece, out int rounds)
	{
		round = null;
		piece = null;
		rounds = 0;
		if ((ev.type & EItemEventType.UseAmmo) == 0
			|| action.context.primaryItem is not WeaponState weapon
			|| action.context.source is not Inventory inventory
			|| !(weapon.data.NeedsAmmo || weapon.data.thrown))
		{
			return true;
		}
		rounds = inventory.SpendRounds(weapon, Mathf.Max(1, ev.ammoCost), out round, out piece);
		weapon.statusEffects.SetLoadedRoundSource((round as AmmoData)?.ModSource());
		return rounds > 0;
	}

	// Digs at the player's aim cursor, or ev.digReach in front of them. A find
	// wears the driving tool by its Digging ToolUse; an empty hole costs nothing
	// and plays ev.digNothingEffect.
	public static void DoDig(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		Sim sim = Sim.Current;
		if (actor is not Player player || sim == null)
		{
			return;
		}
		Vector3 center;
		if (player.AimingReticle != null && player.AimingReticle.HasAimWorldPosition)
		{
			center = player.AimingReticle.AimWorldPosition;
		}
		else
		{
			Vector3 forward = player.ActorForward;
			forward.Y = 0f;
			center = player.ActorWorldPosition + forward.Normalized() * ev.digReach;
		}
		if (sim.TryDig(center, ev.digRadius, player))
		{
			player.WearTool(action.context.primaryItem, EToolKind.Digging);
		}
		else if (ev.digNothingEffect != null)
		{
			Fx.Create(ev.digNothingEffect, sim, center);
		}
	}

	public static void DoUseDurability(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if (actor is Player player && action.context.primaryItem is WeaponState weapon)
		{
			player.WearGear(weapon, ev.durabilityCost);
		}
	}

	// ItemEvent.durabilityCostOnHit, spent when an attack first strikes a target.
	// Only the player wears gear.
	public static void WearOnStrike(Node source, WeaponState weapon, float cost)
	{
		if (cost <= 0f || weapon == null || !GodotObject.IsInstanceValid(source) || source is not Player player)
		{
			return;
		}
		player.WearGear(weapon, cost);
	}


	public static void DoApplyEffect(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if (ev.effects == null)
		{
			return;
		}
		for (int i = 0; i < ev.effects.Count; i++)
		{
			ItemEffect effect = ev.effects[i];
			if (effect != null)
			{
				effect.Apply(actor, action.context);
			}
		}
	}

	// A targeted rally: pulse-applies each entry in ev.effects to the crier
	// itself (always, for free) plus up to ev.areaMaxTargets allied Mobs picked
	// from an ev.areaRadius sphere around the actor. Eligibility is allied
	// (same ActorTeam side, per Teams.AreAllied) AND either the crier's own
	// species (same base MobData) or an already-triggered mob of another species
	// — so an idle lurker standing near a goblin warband is never rallied, but a
	// lurker already in the fight can be. Recipients are chosen closest-first,
	// own-species before other-species. ev.fx fires once at the actor as the
	// source-side audiovisual cue. The handler no-ops when the actor isn't a Mob
	// rather than guess at "Player friendlies" semantics — flip it on by adding a
	// Player branch when a player-sourced cry is wanted.
	private static readonly System.Collections.Generic.List<Mob> _areaBuffScratch = new();
	private static readonly System.Collections.Generic.List<Mob> _areaBuffEligible = new();
	public static void DoApplyAreaStatusEffect(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if (ev.effects == null || ev.effects.Count == 0)
		{
			return;
		}
		if (ev.fx != null)
		{
			SpawnOnActor(actor, ev.fx);
		}
		if (actor is not Mob sourceMob || sourceMob.mobData == null)
		{
			return;
		}
		// The crier always buffs itself, and it does NOT count against the ally
		// cap — ev.areaMaxTargets bounds how many OTHERS it rallies.
		ApplyAreaBuff(sourceMob, ev, ref action);
		float radius = ev.areaRadius * sourceMob.BodyScale;
		if (radius <= 0f)
		{
			return;
		}
		MobSpatialHash hash = sourceMob.Sim?.MobSpatialHash;
		if (hash == null)
		{
			return;
		}
		ETeam sourceTeam = sourceMob.ActorTeam;
		MobData sourceSpecies = sourceMob.mobData;
		Vector3 origin = actor.ActorWorldPosition;
		_areaBuffScratch.Clear();
		hash.QueryRadius(origin, radius, _areaBuffScratch);
		_areaBuffEligible.Clear();
		for (int i = 0; i < _areaBuffScratch.Count; i++)
		{
			Mob target = _areaBuffScratch[i];
			if (target == null || target == sourceMob || !target.alive || target.mobData == null)
			{
				continue;
			}
			if (!Teams.AreAllied(sourceTeam, target.ActorTeam))
			{
				continue;
			}
			// Own species always qualifies; another species only while it's
			// already engaged (triggered).
			bool sameSpecies = target.mobData == sourceSpecies;
			if (!sameSpecies && !target.IsTriggered)
			{
				continue;
			}
			_areaBuffEligible.Add(target);
		}
		// Closest-first, own species before other species.
		_areaBuffEligible.Sort((a, b) =>
		{
			bool aSame = a.mobData == sourceSpecies;
			bool bSame = b.mobData == sourceSpecies;
			if (aSame != bSame)
			{
				return aSame ? -1 : 1;
			}
			float da = (a.GlobalPosition - origin).LengthSquared();
			float db = (b.GlobalPosition - origin).LengthSquared();
			return da.CompareTo(db);
		});
		int cap = ev.areaMaxTargets > 0 ? ev.areaMaxTargets : _areaBuffEligible.Count;
		int applied = 0;
		for (int i = 0; i < _areaBuffEligible.Count && applied < cap; i++, applied++)
		{
			ApplyAreaBuff(_areaBuffEligible[i], ev, ref action);
		}
		_areaBuffScratch.Clear();
		_areaBuffEligible.Clear();
	}

	private static void ApplyAreaBuff(Mob target, ItemEvent ev, ref PlayerAction action)
	{
		for (int j = 0; j < ev.effects.Count; j++)
		{
			ItemEffect effect = ev.effects[j];
			if (effect != null)
			{
				effect.Apply(target, action.context);
			}
		}
	}

	// Instant restore on the acting character. Deliberately flat: the authored
	// amount is what lands, with no outgoing/level scaling — those scale what an
	// actor DEALS, and a heal is not a hit.
	public static void DoHeal(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if (ev.healAmount <= 0f)
		{
			return;
		}
		actor.Heal(ev.healAmount);
		SpawnOnActor(actor, ev.fx);
	}

	public static void DoUseConsumable(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if (actor is Player player && action.context.primaryItem?.data is ConsumableData consumable)
		{
			consumable.ApplyTo(player);
		}
	}

	public static void DoDecrementStack(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		ConsumeOneFromStack(actor, action.context.primaryItem, action.context.source);
	}

	// Consume one unit of `item` from `source`, the container the use took it
	// from: identify-on-first-use, then the source spends it, clearing an emptied
	// slot. A null source (an item no container holds, a mob's) just decrements.
	// The canonical "actually consumed" hook. Split out of DoDecrementStack so the boon path — which must
	// hold off consuming until the player commits to a pick — can call it from its
	// own selection callback rather than via the synchronous DecrementStack event.
	public static void ConsumeOneFromStack(IActionActor actor, ItemState item, IItemSource source)
	{
		if (item == null)
		{
			return;
		}
		// Identification is shared across all stacks of the same ItemData and read
		// through SimState.GetItemDisplayName, so the source's change pulse below
		// repaints the revealed name along with the count.
		if (actor is Player player)
		{
			player.Sim?.WorldState?.SimState?.IdentifyItem(item.data);
		}
		if (source != null)
		{
			source.Spend(item, 1);
		}
		else
		{
			item.Consume(1);
		}
	}

	public static void DoExtinguish(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if (actor is not Player player)
		{
			return;
		}
		Inventory inventory = player.Inventory;
		if (inventory != null && inventory.IsLit(action.context.primaryItem))
		{
			player.SnuffLight();
		}
	}

	public static void DoOpenInteractive(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		IInteractive interactive = action.context.primaryInteractive;
		if (interactive == null)
		{
			return;
		}
		if (IInteractive.IsDisabled(interactive) || !interactive.CanInteract())
		{
			return;
		}
		// Capture position/parent BEFORE Complete() — Loot.Complete QueueFrees
		// the node, which would leave us no parent to spawn into.
		Node3D node = interactive as Node3D;
		Node parent = node?.GetParent();
		Vector3 pos = node?.Position ?? Vector3.Zero;
		// Read before Complete for the same reason: the node may free itself.
		string entityName = node != null ? Sim.Current?.EntityName(node) : null;
		interactive.Complete(action.interactiveAction);
		if (actor is Player)
		{
			Sim.Current?.DispatchInteracted(entityName);
		}
		if (ev.fx != null && parent != null)
		{
			Fx.Create(ev.fx, parent, pos);
		}
	}

	public static void DoApplyMotion(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		// Speed, not duration, so a grown body covers proportionally more ground
		// on the same authored timeline.
		actor.ApplyMotion(ev.motionForwardSpeed * actor.BodyScale, ev.motionDuration, action.context.MotionDurationMultiplier, ev.motionFreezeGravity, ev.motionDirection);
	}

	// Generalized teach event — dispatches a TeachableConcept against the
	// player's world-state collections (language pieces, recipe discovery
	// set, region discovery set, ...).
	//
	// The concept is the event-authored ref (`ev.concept`). Scrolls don't
	// route through here — a scroll teaches its concept directly when read from
	// the hotbar (ScrollData.UseOn) — so this handler serves only
	// sources that author a LearnConcept event with an explicit concept (NPC
	// dialogue, future teaching interactives).
	public static void DoLearnConcept(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if (actor is not Player player)
		{
			return;
		}
		TeachableConcept concept = ev.concept;
		if (concept == null)
		{
			return;
		}
		concept.Teach(player);
	}

	public static void DoConsumeFromInventory(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		if (ev.reagent == null || action.context.supportingItems == null)
		{
			return;
		}
		int remaining = ev.consumeAmount;
		Player player = actor as Player;
		var spent = new System.Collections.Generic.List<SpentItem>();
		// Walk supporting items, decrement matching stacks until consumeAmount
		// is fulfilled. Stack→0 removes from inventory via Player.Inventory.
		for (int i = 0; i < action.context.supportingItems.Count && remaining > 0; i++)
		{
			ItemState item = action.context.supportingItems[i];
			if (item == null || item.data != ev.reagent)
			{
				continue;
			}
			int take = item.Consume(remaining);
			remaining -= take;
			SpentItem.Add(spent, item.data, take);
			if (item.stackCount <= 0 && player?.Inventory != null)
			{
				player.Inventory.Remove(item);
			}
		}
		ShowItemsUsed(action.context.primaryInteractive, spent);
	}

	// The "used" feedback for items an interaction spent, anchored on the
	// interactive. Item-driven spends (a potion drunk) have no interactive and
	// show nothing here.
	public static void ShowItemsUsed(IInteractive interactive, System.Collections.Generic.List<SpentItem> spent)
	{
		if (interactive == null || spent.Count == 0)
		{
			return;
		}
		GameClient.Current?.ShowItemsUsed(interactive.hudPosition, spent);
	}

	// Floating "Used <key>" over the lock a key just opened.
	public static void ShowKeyUsed(IInteractive interactive, KeyData key)
	{
		GameClient client = GameClient.Current;
		if (interactive == null || key == null || client == null)
		{
			return;
		}
		SimState sim = Sim.Current?.WorldState?.SimState;
		string name = sim != null ? sim.GetItemDisplayName(key) : key.displayName.ToString();
		client.onHudText?.Invoke(interactive.hudPosition, Loc.Format(Loc.Keys.key_used, name), EHudTextType.Info);
	}

	// Build the HitInfo a Melee/Hitscan event should apply: looks up the
	// event's damageProfileKey on the driving weapon's damageProfiles dict.
	// Both player and mob attacks carry a WeaponState as primaryItem (the mob's
	// is its authored attack weapon), so damage always comes from the weapon.
	// Source is the actor so receivers see the attacker. Returns a default
	// HitInfo (no damage) if the lookup fails or there's no source — caller
	// should early-out. Conditional crit / dizzy behavior rides on
	// `template.modifiers`, no separate parameter needed here.
	private static HitInfo ResolveHit(ItemEvent ev, in PlayerAction action, IActionActor actor, DamageData damageOverride = null)
	{
		// damageOverride wins when set (a body boon's on-attack projectile carries
		// its own damage, since there's no wielding-weapon profile to resolve
		// against); otherwise resolve the event's key off the driving weapon.
		DamageData template = damageOverride;
		if (template == null && action.context.primaryItem is WeaponState weapon)
		{
			template = weapon.data?.GetDamage(ev.damageProfileKey);
		}
		if (template == null)
		{
			return default;
		}
		// Hit direction = attacker's forward. Knockback uses this to push
		// the target along the swing axis; senders that need a different
		// direction (e.g. radial pop-up from a trap) build HitInfo directly.
		HitInfo hit = new HitInfo(template, actor.AttackerNode, actor.ActorForward, actor.ActorTeam);
		// Source-side buffs / debuffs scale the swing's healthDamage at fire
		// time. Only healthDamage is scaled — buildups / hitstun / knockback keep
		// their authored CC pattern so a damage-only buff doesn't accidentally
		// turn into a stagger-cannon.
		float mul = actor.OutgoingDamageMultiplier;
		if (mul != 1f)
		{
			hit.healthDamage *= mul;
		}
		// Melee-only strength scale (the player's PlayerState.strength). Gated on
		// the event's Melee flag so ranged / thrown swings are unaffected; mobs
		// return 1.0. Layered on top of the status-effect OutgoingDamageMultiplier.
		if ((ev.type & EItemEventType.Melee) != 0)
		{
			float meleeMul = actor.MeleeDamageMultiplier;
			if (meleeMul != 1f)
			{
				hit.healthDamage *= meleeMul;
			}
		}
		// Per-level offense scale (player: the forge upgrade on this weapon's slot;
		// mob: its difficulty Level). Scales direct healthDamage, and rides `potency`
		// so any status effect this hit applies TICKS proportionally harder — as one
		// bigger stack, not more stacks (buildup meter fill stays level-independent).
		// For projectiles this same scale is threaded into DoProjectile — the rebuilt
		// HitInfo there ignores this one — so ranged upgrades aren't double-counted.
		float levelScale = actor.OutgoingLevelScale(action.context.sourceSlot ?? EInventorySlot.None);
		hit.potency = levelScale;
		if (levelScale != 1f)
		{
			hit.healthDamage *= levelScale;
		}
		ApplyChargeRamp(ref hit, action.selectedTier, action.chargeT);
		// Weapon-mod payloads scope-filtered to the firing tier: on-hit enchants
		// (a Flaming weapon's Burning) ride on top of the template's statusEffects,
		// and the Knockback mod adds shove + stagger to the hit.
		if (action.context.primaryItem is WeaponState weapon2)
		{
			// Composed weapon level doubles outgoing damage per level (2^level).
			hit.healthDamage *= weapon2.DamageMultiplier;
			hit.runes = weapon2.runes;
			// Per-swing repeat-combo multiplier (a final-swing haymaker, etc.).
			// Resolved at activation into action.repeatIndex; null / 1 for
			// non-repeat swings leaves the damage unchanged.
			ActionRepeatOverride swing = action.selectedTier?.GetRepeat(action.repeatIndex);
			if (swing != null && swing.damageMultiplier != 1f)
			{
				hit.healthDamage *= swing.damageMultiplier;
			}
			WeaponModTier modTier = WeaponModTier.Of(weapon2, action.selectedTier);
			hit.AddBuildups(weapon2.statusEffects.WeaponModOnHitBuildups(modTier));
			AddKnockbackBonus(ref hit, weapon2.statusEffects.WeaponModKnockbackBonus(modTier),
				weapon2.statusEffects.WeaponModKnockbackTimeBonus(modTier));
			AddBluntBonus(ref hit, weapon2.statusEffects.WeaponModBluntBonus(modTier));
		}
		return hit;
	}

	// The firing tier's charge ramp on the hit (ItemAction.chargedDamageScale /
	// chargedArmorPenetrationBonus). Shared with Projectile, which rebuilds its
	// HitInfo at impact and so gets the sampled values threaded through Launch.
	public static void ApplyChargeRamp(ref HitInfo hit, float damageScale, float armorPenetrationBonus)
	{
		hit.healthDamage *= damageScale;
		if (armorPenetrationBonus > 0f)
		{
			hit.armorPenetration = Mathf.Min(1f, hit.armorPenetration + armorPenetrationBonus);
			hit.tags |= EHitTag.ArmorPenetration;
		}
	}

	private static void ApplyChargeRamp(ref HitInfo hit, ItemAction tier, float chargeT)
	{
		ApplyChargeRamp(ref hit, ItemAction.SampleDamageScale(tier, chargeT), ItemAction.SampleArmorPenetrationBonus(tier, chargeT));
	}

	// Height above the actor's feet that projectiles launch from (the chest). For
	// arced lobs it's also the drop used so the hump bottoms out at foot level,
	// and a returning projectile is caught back at it.
	public const float ArcLaunchHeight = 1f;

	// Best-of priority for melee swings that overlap multiple hurtboxes:
	// a real damageable hit beats an absorbed hit beats a prop ping.
	private static int HitPriority(EHitResult r)
	{
		return r switch
		{
			EHitResult.Lethal => 4,
			EHitResult.Health => 3,
			EHitResult.Armor => 2,
			EHitResult.Object => 1,
			_ => 0,
		};
	}

	public static PackedScene PickImpactScene(ItemEvent ev, EHitResult result)
	{
		return result switch
		{
			// Lethal falls back to Health if no kill-specific scene is wired —
			// most weapons don't ship a unique kill sound.
			EHitResult.Lethal => ev.impactLethalEffect ?? ev.impactHealthEffect,
			EHitResult.Health => ev.impactHealthEffect,
			EHitResult.Armor => ev.impactArmorEffect,
			EHitResult.Object => ev.impactEnvironmentEffect,
			_ => null,
		};
	}

	private static void SpawnImpact(IActionActor actor, PackedScene scene, Vector3 position)
	{
		SpawnAtWorld(actor, scene, position);
	}

	public static void DoNoise(IActionActor actor, ItemEvent ev, ref PlayerAction action)
	{
		Sim.Current?.CreateNoiseEvent(actor.ActorWorldPosition, ev.noiseDecibels, actor.AttackerNode, ENoiseAudience.All);
	}

	// Audience All: a player's strike alerts mobs, a mob's draws the player's eye.
	private static void EmitImpactNoise(IActionActor actor, ItemEvent ev, Vector3 position)
	{
		Sim.Current?.CreateNoiseEvent(position, ev.impactDecibels, actor.AttackerNode, ENoiseAudience.All);
	}

	// Spawn the tier's crit / backstab overlays on top of the base impact fx.
	// Called by Melee, Hitscan, and (via ProjectileImpact) the projectile path
	// once a hurtbox hit lands; the receiver's HurtBox.QueryHit reports
	// which trigger conditions held. Null tier or null scenes silently skip.
	public static void SpawnTriggerOverlays(IActionActor actor, ItemAction tier, EDamageTriggerFlags triggers, Vector3 position)
	{
		if (tier == null || triggers == EDamageTriggerFlags.None) { return; }
		if ((triggers & EDamageTriggerFlags.Crit) != 0)
		{
			SpawnAtWorld(actor, tier.impactCritEffect, position);
		}
		if ((triggers & EDamageTriggerFlags.Backstab) != 0)
		{
			SpawnAtWorld(actor, tier.impactBackstabEffect, position);
		}
	}

	// World-parented one-shot at a fixed world position — matches the puff /
	// blood / footstep convention so the effect stays put as the actor keeps
	// moving. Returns the spawned Fx, or null if nothing spawned.
	public static Fx SpawnAtWorld(IActionActor actor, PackedScene scene, Vector3 position)
	{
		if (scene == null)
		{
			return null;
		}
		Node parent = actor.AttackerNode?.GetParent();
		if (parent == null)
		{
			return null;
		}
		return Fx.Create(scene, parent, ScaledAt(actor, position), null);
	}

	// Actor-parented effect — tracks the actor as it moves. Use for charge
	// loops and any sound that should follow the wielder.
	public static Fx SpawnOnActor(IActionActor actor, PackedScene scene)
	{
		if (scene == null || actor.AttackerNode == null)
		{
			return null;
		}
		return Fx.Create(scene, actor.AttackerNode, ScaledAt(actor, Vector3.Zero), null);
	}

	// An attack effect is drawn at its actor's body scale.
	private static Transform3D ScaledAt(IActionActor actor, Vector3 position)
	{
		return new Transform3D(Basis.Identity.Scaled(Vector3.One * actor.BodyScale), position);
	}

	// Un-spread firing direction for a directional shot. With an explicit aim
	// target (mob attacks set ActionContext.target) the shot heads at the
	// target's body center — a real 3D heading, so a spit from a low spider or a
	// perched archer leads in pitch rather than firing flat along the body's yaw.
	// The player leaves target null and keeps firing along ActorForward (auto-aim
	// pitch already folded in), so this never touches the player aim path.
	private static Vector3 AimForward(IActionActor actor, in ActionContext context, Vector3 origin)
	{
		if (context.target is IAimTarget aimTarget)
		{
			Vector3 toCenter = aimTarget.AimCenter - origin;
			if (toCenter.LengthSquared() > 1e-4f)
			{
				return toCenter.Normalized();
			}
		}
		return actor.ActorForward;
	}

	// Turns a scene's -Z along `dir`; LookingAt needs a non-zero direction and a
	// non-parallel up.
	private static Basis LaunchBasis(Vector3 dir)
	{
		if (dir.LengthSquared() < 1e-6f)
		{
			return Basis.Identity;
		}
		Vector3 forward = dir.Normalized();
		Vector3 up = Mathf.Abs(forward.Dot(Vector3.Up)) > 0.99f ? Vector3.Back : Vector3.Up;
		return Basis.LookingAt(forward, up);
	}

	private static Vector3 ApplySpread(Vector3 forward, float halfAngle)
	{
		if (halfAngle <= 0f)
		{
			return forward;
		}
		// Uniform jitter on a cone around the forward axis. Use the actor's
		// up as the rotation axis for the random heading; the elevation jitter
		// rotates around an in-plane perpendicular axis.
		Vector3 axisUp = Vector3.Up;
		Vector3 right = forward.Cross(axisUp);
		if (right.LengthSquared() < 1e-4f)
		{
			right = Vector3.Right;
		}
		else
		{
			right = right.Normalized();
		}
		float yaw = (float)GD.RandRange(-halfAngle, halfAngle);
		float pitch = (float)GD.RandRange(-halfAngle, halfAngle);
		Vector3 dir = forward.Rotated(axisUp, yaw).Rotated(right, pitch);
		return dir.Normalized();
	}
}
