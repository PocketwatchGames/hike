using Godot;

// Floats over a camp station while it has work to show: a disc that fills with its
// campsite's job in progress, over the kind of station doing it, and an exclamation
// mark while finished items wait to be claimed, over every station that works.
// Sits above the interact prompt, which shares the station's hudPosition.
[GlobalClass]
public partial class StationHud : Node2D
{
	[Export] private TextureProgressBar _jobTimer;
	[Export] private CanvasItem _completedMark;

	private Camera3D _camera;
	private CampStation _station;

	public static void Create(PackedScene scene, Camera3D camera, CampStation station, Node parent)
	{
		var hud = scene.Instantiate<StationHud>();
		hud._camera = camera;
		hud._station = station;
		station.TreeExiting += hud.QueueFree;
		parent?.AddChild(hud);
		hud.Refresh();
	}

	public override void _Process(double delta)
	{
		using var _prof = Profiler.Sample("StationHud.Process");
		Refresh();
	}

	private void Refresh()
	{
		CampStationSimState station = _station.SimState;
		CraftQueue queue = station?.Campsite?.Queue;
		bool working = queue is { IsEmpty: false } && queue.Jobs[0].Service == station.Service;
		bool waiting = queue is { HasCompleted: true } && station.Service.WorksQueue();
		if (!working && !waiting)
		{
			Visible = false;
			return;
		}
		Vector3 worldPosition = _station.hudPosition;
		GameClient gameClient = GameClient.Current;
		// Tested at the base, not the HUD anchor, which can sit above a low ceiling's cut.
		if (gameClient == null || _camera.IsPositionBehind(worldPosition) || gameClient.IsCutAway(_station.GlobalPosition))
		{
			Visible = false;
			return;
		}
		Visible = true;
		Position = gameClient.ProjectToScreen(worldPosition);
		_jobTimer.Visible = working;
		_jobTimer.Value = queue.HeadProgress(_station.Sim.WorldClockDays);
		_completedMark.Visible = waiting;
	}
}
