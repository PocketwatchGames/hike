using Godot;
using System;
using System.Collections.Generic;

public partial class Player : CharacterBody3D
{
	// Board a rideable. Called from the vehicle's IInteractive.Complete (the
	// Board action's OpenInteractive event) — i.e. from inside the runner tick
	// during _PhysicsProcess, so the actual reparent (a physics-tree mutation)
	// is deferred to the idle frame boundary via AttachToMount.
	public void Mount(IRideable vehicle)
	{
		if (vehicle == null || _mount != null)
		{
			return;
		}
		_mount = vehicle;
		_preMountParent = GetParent();
		// Drop transient locomotion so dismount resumes from a clean slate.
		Velocity = Vector3.Zero;
		_dashTimeRemaining = 0f;
		_skating = false;
		_sprintArmed = false;
		_sprinting = false;
		_skidding = false;
		_sneaking = false;
		SetCurInteractive(null);
		_highlightInteractive = null;
		onHighlightChanged?.Invoke(null);
		vehicle.OnMounted(this);
		Callable.From(AttachToMount).CallDeferred();
	}

	private void AttachToMount()
	{
		if (_mount?.SeatAnchor == null)
		{
			return;
		}
		// keepGlobalTransform:false leaves the local transform as-is; we then
		// zero it so the rider sits exactly on the seat anchor and faces the
		// vehicle's forward.
		Reparent(_mount.SeatAnchor, keepGlobalTransform: false);
		Position = Vector3.Zero;
		Rotation = Vector3.Zero;
	}

	// Leave the current vehicle and drop onto the nearest shore. Called from
	// ProcessInput (which runs in _Process, not the physics flush), so the
	// reparent is safe to do inline here.
	public void Dismount()
	{
		if (_mount == null)
		{
			return;
		}
		IRideable vehicle = _mount;
		Vector3 dropPos = vehicle.GetDismountPosition();
		_mount = null;
		vehicle.OnDismounted(this);

		Node parent = (_preMountParent != null && IsInstanceValid(_preMountParent))
			? _preMountParent
			: GetParent();
		_preMountParent = null;
		if (parent != null && parent != GetParent())
		{
			Reparent(parent, keepGlobalTransform: false);
		}
		GlobalPosition = dropPos;
		Rotation = Vector3.Zero;
		Velocity = Vector3.Zero;
		_grounded = false;
	}

	// Emergency dismount used when the vehicle itself is being freed (its
	// origin chunk evicted out from under a long voyage) — hand the rider back
	// to the world so freeing the parented vehicle doesn't free the player too.
	// Mirrors Dismount minus the vehicle-side calls (the vehicle is mid-
	// teardown). Pure tree move + state reset — no spawning, safe from the
	// vehicle's _ExitTree.
	public void ForceDismount(Node fallbackParent, Vector3 pos)
	{
		if (_mount == null)
		{
			return;
		}
		_mount = null;
		Node parent = (_preMountParent != null && IsInstanceValid(_preMountParent) && _preMountParent.IsInsideTree())
			? _preMountParent
			: fallbackParent;
		_preMountParent = null;
		if (parent != null && IsInstanceValid(parent) && parent.IsInsideTree())
		{
			Reparent(parent, keepGlobalTransform: false);
			GlobalPosition = pos;
		}
		Rotation = Vector3.Zero;
		Velocity = Vector3.Zero;
		_grounded = false;
	}

	// All locomotion, gravity, water, and collision are owned by the vehicle
	// (the rider rides its transform).
	private void TickMounted(float dt)
	{
		TickPositionOwnedUpkeep(dt);
	}

	// The upkeep that must keep ticking while something other than input owns
	// position (a mount, a mantle, a climb), each of which returns before the
	// normal tick. Hitstun matters most: input is gated on it, so a hit taken
	// while it was frozen locked out every press — including the climb let-go.
	private void TickPositionOwnedUpkeep(float dt)
	{
		TickHitstun(dt);
		TickStatusEffects(dt);
		UpdateNightVisionShaderGlobal();
		UpdateAnimation();
	}

	// Drop any highlighted or current interactive without going through the
	// proximity-detect path. Modal screens (merchant, etc.) that take focus
	// while the player is still standing next to the NPC call this so the
	// interact HUD and highlight overlay don't persist underneath the modal.
	// ProcessInput is gated off by GameClient.InputSuppressed while the modal
	// is open, so UpdateHighlightInteractive doesn't re-detect underneath;
	// the next physics frame after close re-evaluates from scratch.
	public void ClearInteractive()
	{
		if (_curInteractive != null)
		{
			SetCurInteractive(null);
		}
		if (_highlightInteractive != null)
		{
			_highlightInteractive = null;
			onHighlightChanged?.Invoke(null);
		}
		// Drop any hold in progress with the target it was aimed at. Left running
		// it reaches the threshold with nothing on screen to answer the open
		// request, latching InteractMenuOpen with no menu to close it.
		_interactPressActive = false;
		InteractHoldProgress = 0f;
		HideSelfPrompt();
	}

	// Called by the HUD that actually put a menu up, never by the request: the flag
	// gates Interact and Dash, and only that menu closing clears it.
	public void MarkInteractMenuOpen()
	{
		InteractMenuOpen = true;
	}

	public void CloseInteractMenu()
	{
		InteractMenuOpen = false;
		InteractHoldProgress = 0f;
		_interactPressActive = false;
		// If this menu was the no-highlight self-action menu, drop the prompt and
		// refresh so GameClient frees the menu-only HUD (unless a self-action just
		// started, in which case _curInteractive keeps the HUD alive for its progress).
		HideSelfPrompt();
	}
	// HUD progress fill while the runner is driving an interactive action.
	// Reads directly off the in-flight PlayerAction so the bar reflects what
	// the runner is actually doing — no separate timer to keep in sync.
	public float ClientInteractProgress
	{
		get
		{
			if (_runner == null || !_runner.IsBusy)
			{
				return 0f;
			}
			ref readonly PlayerAction action = ref _runner.Current;
			if (action.interactiveAction == null || _world == null)
			{
				return 0f;
			}
			ulong total = action.endMs > action.activateMs ? action.endMs - action.activateMs : 0;
			if (total == 0)
			{
				return 0f;
			}
			ulong now = _world.GameTimeMs;
			ulong elapsed = now > action.activateMs ? now - action.activateMs : 0;
			return Mathf.Clamp((float)elapsed / total, 0f, 1f);
		}
	}

	// Screen darkness (0..1) the in-flight action asks for: a fadeToBlack
	// interactive tracks its interact progress, a fadeToBlack item tier its charge.
	// 0 when nothing fading is running, so the curtain unwinds on cancel.
	public float ComputeActionFadeDarkness()
	{
		if (_runner == null || !_runner.IsBusy)
		{
			return 0f;
		}
		ref readonly PlayerAction action = ref _runner.Current;
		if (action.interactiveAction != null)
		{
			return action.interactiveAction.fadeToBlack ? ClientInteractProgress : 0f;
		}
		if (action.selectedTier == null || !action.selectedTier.fadeToBlack)
		{
			return 0f;
		}
		return _runner.Phase == EActionPhase.Charging ? _runner.CurrentChargeT : 1f;
	}

	void SetCurInteractive(IInteractive value, int actionIndex = 0)
	{
		if (_curInteractive != value || _curInteractiveActionIndex != actionIndex)
		{
			_curInteractive = value;
			_curInteractiveActionIndex = value != null ? actionIndex : 0;
			onInteractChanged?.Invoke(value);
		}
	}

	private void UpdateHighlightInteractive(float dt)
	{
		// Bird's-eye and camp both suppress interactive highlighting entirely — no
		// outline, no interact prompt. Clear any target held when the state began
		// so GameClient drops the outline + interact HUD; this also runs every
		// physics tick, so it keeps the campfire (which the player is standing in)
		// from re-highlighting itself underneath the camp screen.
		if (_birdsEye || _camping)
		{
			if (_highlightInteractive != null)
			{
				_highlightInteractive = null;
				onHighlightChanged?.Invoke(null);
			}
			return;
		}

		if (_curInteractive != null)
		{
			return;
		}

		IInteractive prevHighlight = _highlightInteractive;

		// A mob targeted by its hurtbox can free with it before the exit signal can
		// map the hurtbox back to the mob, so drop the dead entry.
		_interactiveCollisions.RemoveAll(i => i is GodotObject o && !GodotObject.IsInstanceValid(o));

		if (_interactiveCollisions.Count == 0)
		{
			_highlightInteractive = null;
		}
		else
		{
			IInteractive closest = null;
			float closestDist = float.MaxValue;
			foreach (IInteractive interactive in _interactiveCollisions)
			{
				if (interactive is Node3D node && IInteractive.CanUse(interactive, this))
				{
					float dist = GlobalPosition.DistanceSquaredTo(node.GlobalPosition);
					if (dist < closestDist)
					{
						closestDist = dist;
						closest = interactive;
					}
				}
			}
			_highlightInteractive = closest;
		}

		// Nothing real in range — offer the traversal in front, if there is one.
		// Every traversal the player can start is an INTERACT, so they take the
		// interact slot, but strictly below world interactives: standing at a
		// chest on a ledge still opens the chest.
		if (_highlightInteractive == null)
		{
			bool canTraverse = TryFindTraversal(out bool descending, out float targetY);
			// The prompt is placed purely from the player: a fixed offset along
			// body facing. Nothing in the horizontal position comes from the
			// traversal, because its landing is a voxel CENTRE — any dependence
			// on it makes the prompt step a metre sideways whenever the target
			// cell changes, which no amount of smoothing hides. Height is the
			// exception: it has to sit at the ledge, so it is the one term that
			// steps, and the only one that is eased.
			Vector3 anchor = Vector3.Zero;
			if (canTraverse)
			{
				anchor = GlobalPosition + BodyForward() * data.traversalPromptForwardOffset;
				anchor.Y = targetY + data.traversalPromptLift;
			}
			TraversalInteract.SetTarget(canTraverse, descending, anchor, dt);
			if (canTraverse)
			{
				_highlightInteractive = TraversalInteract;
			}
		}
		else
		{
			TraversalInteract.SetTarget(false, false, Vector3.Zero, dt);
		}

		if (_highlightInteractive != prevHighlight)
		{
			onHighlightChanged?.Invoke(_highlightInteractive as Node3D);
		}
	}

	// Diagnostic only: whether the interact area's SIGNAL handlers have this
	// interactive on the tracked list. Split from the raw physics overlap on
	// purpose — the two disagreeing means the entity entered before the signals
	// were connected, which no amount of standing next to it will fix.
	public bool HasInteractiveForDebug(IInteractive interactive)
	{
		return _interactiveCollisions.Contains(interactive);
	}

	// The interact area masks Interactive and DeadHurtBox: a body is targeted by
	// its hurtbox, so no mob scene has to author an InteractiveBox to be searched.
	// A mob that has both is listed once.
	private void OnInteractAreaEntered(Area3D area)
	{
		IInteractive interactive = InteractiveOf(area);
		if (interactive != null && !_interactiveCollisions.Contains(interactive))
		{
			_interactiveCollisions.Add(interactive);
		}
	}

	private void OnInteractAreaExited(Area3D area)
	{
		IInteractive interactive = InteractiveOf(area);
		if (interactive != null)
		{
			_interactiveCollisions.Remove(interactive);
		}
	}

	private static IInteractive InteractiveOf(Area3D area)
	{
		return area switch
		{
			InteractiveBox box => box.Interactive,
			HurtBox hurtBox => hurtBox.Owner as Mob,
			_ => null,
		};
	}

	// The pickup-attract sphere overlaps Loot rigid bodies (ECollisionLayer.Passive).
	// Hand each one this player as its magnet attractor on enter and drop it on
	// exit; the Loot itself gates on material/eligibility + line of sight and
	// drives the flight.
	private void OnPickupAttractBodyEntered(Node body)
	{
		if (body is Loot loot)
		{
			loot.OnEnterAttractRange(this);
		}
	}

	private void OnPickupAttractBodyExited(Node body)
	{
		if (body is Loot loot)
		{
			loot.OnExitAttractRange(this);
		}
	}
}
