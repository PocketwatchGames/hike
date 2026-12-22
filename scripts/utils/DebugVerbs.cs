using Godot;
using System.Collections.Generic;

// Implementations behind the `tp` / `spawn_mob` / `spawn_loot` / `setup` console verbs.
//
// These exist to collapse time-to-condition: the rest of the console observes
// the running game (the `debug_*` draws, the `*_probe` dumps) or sets global
// state (`time_of_day`, the `weather_*_force` overrides), but nothing put the player at a specific
// place with specific company, so reaching a test condition meant walking there
// in real time. That cost is paid on every manual check and every automated one.
//
// A dev harness, not gameplay — plain consts for tuning, and printing straight
// to the console rather than returning localized text.
public static class DebugVerbs
{
    // Mobs spawn on a ring at this radius so a group doesn't stack inside itself
    // and the player can see what arrived.
    private const float SpawnRingRadius = 4f;
    private const int MaxSpawnCount = 32;

    // Argument that asks a verb to list what it accepts. A BARE verb cannot do
    // this: ProcessCommand answers a value-less cvar with its current value and
    // never runs the callback, so there has to be an argument.
    private const string ListToken = "?";

    // --- spawn_roll_check -------------------------------------------------

    // `spawn_roll_check [epochs]` — rolls every chunk's wildlife for the next N
    // rest epochs WITHOUT spawning anything (each roll's entities are filed and
    // removed again), and prints the average per epoch of everything rolled, so
    // a scatter retune can be read as numbers instead of walked.
    public static void SpawnRollCheck(string arg)
    {
        const string verb = "spawn_roll_check";
        Sim sim = Sim.Current;
        WorldState ws = sim?.WorldState;
        if (ws?.SimState == null)
        {
            GD.PrintErr($"{verb}: no running game.");
            return;
        }
        string[] tokens = Tokenize(arg);
        int epochs = 4;
        if (tokens.Length > 0 && (!int.TryParse(tokens[0], out epochs) || epochs < 1))
        {
            GD.PrintErr($"{verb}: expected a number of epochs, got '{tokens[0]}'.");
            return;
        }

        var coords = new List<Vector3I>();
        foreach (KeyValuePair<Vector3I, ChunkState> pair in ws._chunks)
        {
            if (pair.Value.SpawnSpots != null)
            {
                coords.Add(pair.Key);
            }
        }
        // What the current epoch actually placed, in the chunks loaded now.
        int resident = 0;
        int residentAlive = 0;
        foreach (Vector3I coord in sim.ActiveEntities.Keys)
        {
            foreach (EntitySimState state in ws.GetEntities(coord) ?? new List<EntitySimState>())
            {
                if (state.Rolled)
                {
                    resident++;
                    if (state is MobSimState { Alive: true })
                    {
                        residentAlive++;
                    }
                }
            }
        }
        GD.Print($"[{verb}] epoch {ws.SimState.RestEpoch}: {resident} rolled entities in the "
            + $"{sim.ActiveEntities.Count} loaded chunks ({residentAlive} alive)");

        float keepOut = ws.SimData?.spawnMinDistanceFromPlayer ?? 0f;
        var counts = new SortedDictionary<string, int>(System.StringComparer.Ordinal);
        var sink = new List<EntitySimState>();
        WildlifeRoll.Stats total = default;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int firstEpoch = ws.SimState.RestEpoch + 1;
        for (int e = firstEpoch; e < firstEpoch + epochs; e++)
        {
            foreach (Vector3I coord in coords)
            {
                sink.Clear();
                WildlifeRoll.Stats stats = WildlifeRoll.Roll(ws, coord, e, ws.SimState.Home, keepOut, sink);
                total.Spots += stats.Spots;
                total.Hits += stats.Hits;
                total.Refused += stats.Refused;
                total.KeptOut += stats.KeptOut;
                foreach (EntitySimState state in sink)
                {
                    string name = state is MobSimState mob && mob.Species != null
                        ? mob.Species.ResourcePath.GetFile().GetBaseName()
                        : state.GetType().Name;
                    counts[name] = counts.TryGetValue(name, out int n) ? n + 1 : 1;
                    ws.GetEntities(coord)?.Remove(state);
                }
            }
        }
        long ms = sw.ElapsedMilliseconds;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"[{verb}] {coords.Count} chunks with spots, epochs {firstEpoch}..{firstEpoch + epochs - 1}, "
            + $"{ms / (float)System.Math.Max(1, epochs * coords.Count):0.00} ms per chunk roll");
        sb.AppendLine($"[{verb}] per epoch: {total.Spots / epochs} spots, {total.Hits / (float)epochs:0.0} hits, "
            + $"{total.Refused / (float)epochs:0.0} refused by the entry's own gates, "
            + $"{total.KeptOut / epochs} spots kept clear of home");
        foreach (KeyValuePair<string, int> pair in counts)
        {
            sb.AppendLine($"[{verb}]   {pair.Key,-32} {pair.Value / (float)epochs,7:0.0} per epoch");
        }

        // Forage slots are not per epoch: what stands now, against the slots taken.
        var forage = new SortedDictionary<string, int>(System.StringComparer.Ordinal);
        var placed = new Dictionary<EntitySimState, ForageSlot>();
        foreach (Vector3I coord in coords)
        {
            placed.Clear();
            WildlifeRoll.PlaceForage(ws, coord, ws.SimState.ForageReadyAt, ws.WorldClockDays, placed);
            foreach (EntitySimState state in placed.Keys)
            {
                string name = state switch
                {
                    ForageSpawnerSimState spawner when spawner.Item?.data != null
                        => spawner.Item.data.ResourcePath.GetFile().GetBaseName(),
                    BuriedSpotSimState => "buried spot",
                    _ => state.GetType().Name,
                };
                forage[name] = forage.TryGetValue(name, out int n) ? n + 1 : 1;
                ws.GetEntities(coord)?.Remove(state);
            }
        }
        sb.AppendLine($"[{verb}] forage standing now, {ws.SimState.ForageReadyAt.Count} slots ever taken:");
        foreach (KeyValuePair<string, int> pair in forage)
        {
            sb.AppendLine($"[{verb}]   {pair.Key,-32} {pair.Value,7}");
        }
        GD.Print(sb.ToString().TrimEnd());
    }

    // --- tp -------------------------------------------------------------

    public static void Teleport(string arg)
    {
        Sim sim = Sim.Current;
        GameClient client = GameClient.Current;
        if (sim == null || client == null || sim.player == null)
        {
            GD.PrintErr("tp: no running game.");
            return;
        }

        WorldState ws = sim.WorldState;
        string[] tokens = Tokenize(arg);
        // CVarRegistry.ProcessCommand returns a bare cvar's VALUE without ever
        // invoking its callback, so a bare `tp` cannot reach this method at all.
        // `?` is the listing token for every verb here.
        if (tokens.Length == 0 || tokens[0] == ListToken)
        {
            ListPois(ws);
            return;
        }

        Vector3 target;
        if (tokens.Length >= 3
            && float.TryParse(tokens[0], out float x)
            && float.TryParse(tokens[1], out float y)
            && float.TryParse(tokens[2], out float z))
        {
            target = new Vector3(x, y, z);
        }
        else
        {
            string name = string.Join(" ", tokens);
            if (!TryFindPoi(ws, name, out target, out string error))
            {
                GD.PrintErr($"tp: {error}");
                ListPois(ws);
                return;
            }
        }

        Vector3 landing = ResolveStandable(ws, target);
        // Move the whole living party, not just the controlled member — leaving
        // the others behind strands the companions and any follow behavior.
        client.GatherPartyAt(landing);
        GD.Print($"tp: {landing.X:0.#} {landing.Y:0.#} {landing.Z:0.#}");
    }

    // `tp_waterfall` — the living party to the plunge pool of the nearest drawn
    // waterfall. Falls are found, not placed, so no POI names them.
    public static void TeleportToWaterfall()
    {
        Sim sim = Sim.Current;
        GameClient client = GameClient.Current;
        WaterfallData style = sim?.SimData?.waterfalls;
        if (sim == null || client == null || sim.player == null || style == null)
        {
            GD.PrintErr("tp_waterfall: no running game, or no SimData.waterfalls.");
            return;
        }

        Vector3 from = sim.player.GlobalPosition;
        Vector3 best = Vector3.Zero;
        float bestDist = float.MaxValue;
        foreach (EntitySimState state in sim.WorldState.AllChunkEntities())
        {
            if (state is not WaterfallSimState fall || !fall.ShouldSpawn(sim))
            {
                continue;
            }
            List<Vector3> landing = Waterfall.EdgePositions(fall, style, top: false);
            if (landing.Count == 0)
            {
                continue;
            }
            Vector3 centre = landing[landing.Count / 2];
            float dist = from.DistanceSquaredTo(centre);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = centre;
            }
        }
        if (bestDist == float.MaxValue)
        {
            GD.PrintErr("tp_waterfall: this world has no drawn waterfall.");
            return;
        }

        Vector3 landingSpot = ResolveStandable(sim.WorldState, best);
        client.GatherPartyAt(landingSpot);
        GD.Print($"tp_waterfall: {landingSpot.X:0.#} {landingSpot.Y:0.#} {landingSpot.Z:0.#}");
    }

    private static void ListPois(WorldState ws)
    {
        if (ws == null || ws.PointsOfInterest.Count == 0)
        {
            GD.Print("tp: no points of interest in this world. Usage: tp <name> | tp <x> <y> <z>");
            return;
        }
        var names = new List<string>(ws.PointsOfInterest.Keys);
        names.Sort();
        GD.Print($"tp: {names.Count} points of interest — {string.Join(", ", names)}");
    }

    private static bool TryFindPoi(WorldState ws, string name, out Vector3 position, out string error)
    {
        position = Vector3.Zero;
        error = null;
        if (ws == null)
        {
            error = "no world";
            return false;
        }
        foreach (KeyValuePair<string, Vector3> kv in ws.PointsOfInterest)
        {
            if (string.Equals(kv.Key, name, System.StringComparison.OrdinalIgnoreCase))
            {
                position = kv.Value;
                return true;
            }
        }

        var hits = new List<string>();
        foreach (string key in ws.PointsOfInterest.Keys)
        {
            if (key.Contains(name, System.StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(key);
            }
        }
        if (hits.Count == 1)
        {
            position = ws.PointsOfInterest[hits[0]];
            return true;
        }
        if (hits.Count > 1)
        {
            hits.Sort();
            error = $"'{name}' is ambiguous: {string.Join(", ", hits)}";
            return false;
        }
        error = $"unknown point of interest '{name}'";
        return false;
    }

    // First position at or above `p` with two voxels of headroom. A coordinate
    // typed into the console is usually inside terrain, so the march is bounded
    // only by the top of the world rather than by a small nudge: landing the
    // party inside rock is never the useful reading of the request, and above
    // the world they simply fall to the surface of the column they asked for.
    private static Vector3 ResolveStandable(WorldState ws, Vector3 p)
    {
        if (ws == null)
        {
            return p;
        }
        int vx = Mathf.FloorToInt(p.X);
        int vz = Mathf.FloorToInt(p.Z);
        int vy = Mathf.FloorToInt(p.Y);
        // Max is an inclusive CHUNK extent; out-of-bounds reads answer air, so
        // the ceiling is a loop bound rather than a rejection.
        int topY = (ws.Max.Y + 1) * ChunkState.SIZE;
        for (int y = vy; y <= topY; y++)
        {
            if (!Blocks.IsSolid(ws.GetBlockWorld(vx, y, vz))
                && !Blocks.IsSolid(ws.GetBlockWorld(vx, y + 1, vz)))
            {
                return new Vector3(p.X, y, p.Z);
            }
        }
        return p;
    }

    // --- spawn ----------------------------------------------------------

    public static void Spawn(string arg)
    {
        Sim sim = Sim.Current;
        Player player = sim?.player;
        if (sim == null || player == null)
        {
            GD.PrintErr("spawn_mob: no running game.");
            return;
        }

        string[] tokens = Tokenize(arg);
        if (tokens.Length == 0 || tokens[0] == ListToken)
        {
            GD.Print("spawn_mob: usage `spawn_mob <species> [count] [level]`. Known: "
                + string.Join(", ", DebugContentIndex.Names(DebugContentIndex.Species)));
            return;
        }

        SpeciesData species = DebugContentIndex.Resolve<SpeciesData>(DebugContentIndex.Species, tokens[0], out string error);
        if (species == null)
        {
            GD.PrintErr($"spawn_mob: {error}. `spawn_mob ?` lists the known species.");
            return;
        }

        int count = tokens.Length > 1 && int.TryParse(tokens[1], out int c) ? Mathf.Clamp(c, 1, MaxSpawnCount) : 1;
        int level = tokens.Length > 2 && int.TryParse(tokens[2], out int l) ? Mathf.Max(0, l) : 0;

        WorldState ws = sim.WorldState;
        Vector3 origin = player.GlobalPosition;

        int spawned = 0;
        for (int i = 0; i < count; i++)
        {
            float angle = Mathf.Tau * i / count;
            Vector3 at = origin + new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * SpawnRingRadius;
            // Transient: a debug spawn must not be recorded in WorldState, or it
            // persists into the worldgen cache and re-materializes on every later
            // run of that world.
            if (sim.SpawnMobTransient(species, ResolveStandable(ws, at), ESpawnConditions.None, level) != null)
            {
                spawned++;
            }
        }

        if (spawned < count)
        {
            GD.PrintErr($"spawn_mob: only {spawned}/{count} placed — the rest had no resident chunk (move away from a world edge).");
        }
        GD.Print($"spawn_mob: {spawned}x {species.ResourcePath.GetFile()} at level {level}");
    }

    // --- give -----------------------------------------------------------

    public static void SpawnLoot(string arg)
    {
        const string verb = "spawn_loot";
        if (!TryCreateItem(verb, arg, out Sim sim, out Player player, out ItemState state))
        {
            return;
        }
        // Ejected beside the player rather than pushed into the backpack:
        // several item kinds (potions, scrolls, fairy corpses) do their real work
        // in the world-pickup path, and the eject is the same arc a chest's loot
        // takes. `give` is the shortcut for gear.
        int count = state.stackCount;
        string file = state.data.ResourcePath.GetFile();
        sim.EjectLoot(new System.Collections.Generic.List<ItemState> { state }, player.GlobalPosition + Vector3.Up);
        GD.Print($"{verb}: {count}x {file} ejected beside you");
    }

    // `give <item> [count]` — straight into the controlled member's inventory,
    // EQUIPPED where it has a slot (replacing what held it, which stays in the
    // backpack); otherwise added as a pickup would, belting a usable. Skips the
    // world-pickup path, so a scroll is carried, not read — use spawn_loot.
    public static void Give(string arg)
    {
        const string verb = "give";
        if (!TryCreateItem(verb, arg, out _, out Player player, out ItemState state))
        {
            return;
        }
        Inventory inventory = player.Inventory;
        if (inventory == null)
        {
            GD.PrintErr($"{verb}: the player has no inventory.");
            return;
        }

        ItemData data = state.data;
        int count = state.stackCount;
        bool equip = inventory.EquipFits(data);
        int taken = equip
            ? count - (inventory.EquipIncoming(state)?.stackCount ?? 0)
            : inventory.TryAdd(state);
        if (taken < count)
        {
            GD.PrintErr($"{verb}: only {taken}/{count} {data.ResourcePath.GetFile()} fit in the backpack.");
        }
        if (taken > 0)
        {
            GD.Print($"{verb}: {taken}x {data.ResourcePath.GetFile()} {(equip ? "equipped" : "added")}");
        }
    }

    // Shared by spawn_loot and give: resolve `<item> [count]` against this
    // world's items and build the state, or print usage / the error.
    private static bool TryCreateItem(string verb, string arg, out Sim sim, out Player player, out ItemState state)
    {
        sim = Sim.Current;
        player = sim?.player;
        state = null;
        if (sim == null || player == null)
        {
            GD.PrintErr($"{verb}: no running game.");
            return false;
        }

        // Named the way this world's authors name them: its own items and the
        // unscoped ones, never another world's (WorldScope).
        Dictionary<string, string> items =
            DebugContentIndex.ItemsIn(WorldScope.Of(sim.WorldState?.StartContentPath));
        string[] tokens = Tokenize(arg);
        if (tokens.Length == 0 || tokens[0] == ListToken)
        {
            GD.Print($"{verb}: usage `{verb} <item> [count]`. Known: "
                + string.Join(", ", DebugContentIndex.Names(items)));
            return false;
        }

        ItemData data = DebugContentIndex.Resolve<ItemData>(items, tokens[0], out string error);
        if (data == null)
        {
            GD.PrintErr($"{verb}: {error}. `{verb} ?` lists the known items.");
            return false;
        }

        int count = tokens.Length > 1 && int.TryParse(tokens[1], out int c) ? Mathf.Max(1, c) : 1;
        state = data.CreateState();
        if (state == null)
        {
            GD.PrintErr($"{verb}: '{tokens[0]}' produced no item state.");
            return false;
        }
        if (count > 1)
        {
            state.SetCount(count);
        }
        return true;
    }

    // --- learn_language -------------------------------------------------

    // The cheat's lesson key. One fixed key, so a second `learn_language` raises
    // the cheat's share rather than stacking a new lesson; it never lowers it.
    private const string CheatLessonKey = "debug:learn_language";

    // `learn_language <id> [percent]` — the cheat as one lesson of `percent`
    // (default the whole tongue), provisional until camp like any lesson.
    public static void LearnLanguage(string arg)
    {
        Sim sim = Sim.Current;
        Player player = sim?.player;
        SimData simData = sim?.SimData;
        if (player == null || simData == null)
        {
            GD.PrintErr("learn_language: no running game.");
            return;
        }

        string[] tokens = Tokenize(arg);
        if (tokens.Length == 0 || tokens[0] == ListToken)
        {
            var ids = new List<string>();
            foreach (LanguageData lang in simData.languages)
            {
                if (lang != null && lang != simData.commonTongue && lang.id is not null && !lang.id.IsEmpty)
                {
                    ids.Add($"{lang.id} ({player.ComputeLanguageLearned(lang) * LanguageData.FULL_PERCENT:0}%)");
                }
            }
            GD.Print("learn_language: usage `learn_language <id> [percent]`. Known: " + string.Join(", ", ids));
            return;
        }

        LanguageData language = simData.LanguageById(tokens[0]);
        if (language == null)
        {
            GD.PrintErr($"learn_language: unknown language '{tokens[0]}'. `learn_language ?` lists them.");
            return;
        }

        float percent = LanguageData.FULL_PERCENT;
        if (tokens.Length > 1 && !float.TryParse(tokens[1].TrimEnd('%'), out percent))
        {
            GD.PrintErr($"learn_language: '{tokens[1]}' is not a percent.");
            return;
        }
        percent = Mathf.Clamp(percent, 0f, LanguageData.FULL_PERCENT);

        if (!player.LearnLanguageLesson(language, CheatLessonKey, percent))
        {
            GD.Print($"learn_language: nothing new — the cheat lesson for '{language.id}' already holds {percent:0}% or more.");
            return;
        }
        GD.Print($"learn_language: {language.id} now {player.ComputeLanguageLearned(language) * LanguageData.FULL_PERCENT:0}% learned");
    }

    // --- spawn_bomb_wall ------------------------------------------------

    // How far ahead the face is searched for, in metres.
    private const int BombWallReach = 8;
    private const int MaxBombWallSpan = 16;

    // `spawn_bomb_wall <entry> [width] [height] [depth]` — mark the rock face the
    // player is looking at as a bomb wall: width x height cells on the face, from
    // the player's feet up, `depth` cells into the rock. Transient, like
    // spawn_mob: the state is never filed in the WorldState, so nothing about it
    // reaches a save. Its voxels do change while the run lasts, and breaking it
    // clears them for that run.
    public static void SpawnBombWall(string arg)
    {
        Sim sim = Sim.Current;
        Player player = sim?.player;
        if (sim == null || player == null)
        {
            GD.PrintErr("spawn_bomb_wall: no running game.");
            return;
        }
        string[] tokens = Tokenize(arg);
        if (tokens.Length == 0 || tokens[0] == ListToken)
        {
            var names = new List<string>();
            foreach (KeyValuePair<string, string> kv in DebugContentIndex.SpawnEntries)
            {
                if (GD.Load<Resource>(kv.Value) is BombWallSpawnEntry)
                {
                    names.Add(kv.Key);
                }
            }
            names.Sort();
            GD.Print("spawn_bomb_wall: usage `spawn_bomb_wall <entry> [width] [height] [depth]`. Known: "
                + string.Join(", ", names));
            return;
        }
        BombWallSpawnEntry entry = DebugContentIndex.Resolve<BombWallSpawnEntry>(DebugContentIndex.SpawnEntries,
            tokens[0], out string error);
        if (entry == null)
        {
            GD.PrintErr($"spawn_bomb_wall: {error}. `spawn_bomb_wall ?` lists them.");
            return;
        }
        int width = ParseSpan(tokens, 1, 3);
        int height = ParseSpan(tokens, 2, 3);
        int depth = ParseSpan(tokens, 3, 1);

        WorldState ws = sim.WorldState;
        Vector3 feet = player.GlobalPosition;
        var start = new Vector3I(Mathf.FloorToInt(feet.X), Mathf.FloorToInt(feet.Y + 0.5f), Mathf.FloorToInt(feet.Z));
        if (!TryFindRockFace(ws, start, ((IActionActor)player).ActorForward, out Vector3I dir, out Vector3I face))
        {
            GD.PrintErr($"spawn_bomb_wall: no rock face within {BombWallReach}m of the player.");
            return;
        }

        var lateral = new Vector3I(dir.Z, 0, -dir.X);
        var cells = new List<Vector3I>();
        for (int u = 0; u < width; u++)
        {
            for (int v = 0; v < height; v++)
            {
                for (int k = 0; k < depth; k++)
                {
                    cells.Add(face + lateral * (u - width / 2) + Vector3I.Up * v + dir * k);
                }
            }
        }
        var state = new BombWallSimState(face, 0f, entry.scene, entry.crackSurface, cells.ToArray());
        var changed = new List<Vector3I>();
        EntityVoxelStamper.Apply(ws, state.ResolveStamp(ws), changed);
        if (changed.Count > 0)
        {
            sim.OnVoxelsChanged(changed);
            sim.RemeshVoxels(changed);
        }
        state.RuntimeNode = BombWall.Create(sim, state);
        GD.Print($"spawn_bomb_wall: {cells.Count} cells at {face} facing {-dir} ({changed.Count} dressed).");
    }

    // `spawn_music <track>` — a music source at the player's feet playing that
    // track, through the palette's music_source entry. Transient, like
    // spawn_mob: never filed in the WorldState, so it reaches no save and is
    // gone when its node is.
    private const string MusicSourceEntryName = "music_source";

    public static void SpawnMusic(string arg)
    {
        Sim sim = Sim.Current;
        Player player = sim?.player;
        if (sim == null || player == null)
        {
            GD.PrintErr("spawn_music: no running game.");
            return;
        }
        string[] tokens = Tokenize(arg);
        if (tokens.Length == 0 || tokens[0] == ListToken)
        {
            GD.Print("spawn_music: usage `spawn_music <track>`. Known: "
                + string.Join(", ", DebugContentIndex.Names(DebugContentIndex.MusicTracks)));
            return;
        }
        MusicTrackData track = DebugContentIndex.Resolve<MusicTrackData>(DebugContentIndex.MusicTracks,
            tokens[0], out string error);
        if (track == null)
        {
            GD.PrintErr($"spawn_music: {error}. `spawn_music ?` lists them.");
            return;
        }
        MusicSourceSpawnEntry entry = DebugContentIndex.Resolve<MusicSourceSpawnEntry>(DebugContentIndex.SpawnEntries,
            MusicSourceEntryName, out error);
        if (entry?.scene == null)
        {
            GD.PrintErr($"spawn_music: no '{MusicSourceEntryName}' spawn entry with a scene ({error}).");
            return;
        }
        var state = new MusicSourceSimState(player.GlobalPosition, entry.scene, track);
        state.RuntimeNode = MusicSource.Create(sim, state);
        GD.Print($"spawn_music: {track.displayName} at {player.GlobalPosition}.");
    }

    // --- spawn_heat ----------------------------------------------------

    private const float DefaultSpawnDistance = 2f;

    // `spawn_heat <entry> [metres]` — a LIT heat source (campfire, cookpot,
    // torch, fire trap) `metres` ahead of the player, for reading its warmth
    // with debug_temp. Transient, like spawn_mob: never filed in the
    // WorldState, so it reaches no save and is gone when its node is.
    public static void SpawnHeat(string arg)
    {
        Sim sim = Sim.Current;
        Player player = sim?.player;
        if (sim == null || player == null)
        {
            GD.PrintErr("spawn_heat: no running game.");
            return;
        }
        string[] tokens = Tokenize(arg);
        if (tokens.Length == 0 || tokens[0] == ListToken)
        {
            var names = new List<string>();
            foreach (KeyValuePair<string, string> kv in DebugContentIndex.SpawnEntries)
            {
                Resource r = GD.Load<Resource>(kv.Value);
                if (r is CampStationSpawnEntry
                    || r is TorchSpawnEntry || r is FireTrapSpawnEntry)
                {
                    names.Add(kv.Key);
                }
            }
            names.Sort();
            GD.Print("spawn_heat: usage `spawn_heat <entry> [metres]`. Known: " + string.Join(", ", names));
            return;
        }
        SpawnEntryData entry = DebugContentIndex.Resolve<SpawnEntryData>(DebugContentIndex.SpawnEntries,
            tokens[0], out string error);
        PackedScene scene = entry?.PaletteScene;
        if (scene == null)
        {
            GD.PrintErr($"spawn_heat: {error ?? $"'{tokens[0]}' has no scene"}. `spawn_heat ?` lists them.");
            return;
        }
        float metres = ParseFloat(tokens, 1, DefaultSpawnDistance);
        Vector3 at = PointAhead(player, metres);

        EntitySimState state;
        switch (entry)
        {
            case CampStationSpawnEntry station:
                var stationState = new CampStationSimState(at, scene)
                {
                    Service = station.service,
                    HasFire = station.hasFire,
                    Lit = station.hasFire,
                    HazardRadius = station.hazardRadius,
                };
                // Transient like the station: its queue doesn't run while unopened.
                new CampsiteSimState(at, null, sim.SimData?.campStashCapacity ?? 0).Join(stationState);
                state = stationState;
                break;
            case TorchSpawnEntry:
                state = new TorchSimState(at, scene) { Active = true };
                break;
            case FireTrapSpawnEntry:
                state = new FireTrapSimState(at, scene);
                break;
            default:
                GD.PrintErr($"spawn_heat: '{tokens[0]}' is not a heat source. `spawn_heat ?` lists them.");
                return;
        }
        state.RuntimeNode = state.CreateEntity(sim);
        GD.Print($"spawn_heat: lit {tokens[0]} {metres:F1}m ahead at {at}.");
    }

    private static float ParseFloat(string[] tokens, int index, float fallback)
    {
        return tokens.Length > index && float.TryParse(tokens[index], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float value) ? value : fallback;
    }

    // Level with the player's feet, `metres` along their facing.
    private static Vector3 PointAhead(Player player, float metres)
    {
        Vector3 forward = ((IActionActor)player).ActorForward;
        forward.Y = 0f;
        return player.GlobalPosition + forward.Normalized() * metres;
    }

    // --- spawn_mend_stone, wear_gear -------------------------------------

    private const string MendStoneEntry = "mend_stone";

    // Transient, like spawn_heat.
    public static void SpawnMendStone(string arg)
    {
        Sim sim = Sim.Current;
        Player player = sim?.player;
        if (sim == null || player == null)
        {
            GD.PrintErr("spawn_mend_stone: no running game.");
            return;
        }
        MendStoneSpawnEntry entry = DebugContentIndex.Resolve<MendStoneSpawnEntry>(DebugContentIndex.SpawnEntries,
            MendStoneEntry, out string error);
        if (entry?.scene == null)
        {
            GD.PrintErr($"spawn_mend_stone: {error ?? "the entry has no scene"}.");
            return;
        }
        Vector3 at = PointAhead(player, ParseFloat(Tokenize(arg), 0, DefaultSpawnDistance));
        var state = new MendStoneSimState(at, entry.scene, entry.cooldownDays);
        state.RuntimeNode = state.CreateEntity(sim);
        GD.Print($"spawn_mend_stone: at {at}.");
    }

    public static void WearGear(string arg)
    {
        Inventory inventory = Sim.Current?.player?.Inventory;
        if (inventory == null)
        {
            GD.PrintErr("wear_gear: no running game.");
            return;
        }
        float fraction = Mathf.Clamp(ParseFloat(Tokenize(arg), 0, 0f), 0f, 1f);
        int worn = 0;
        foreach (Inventory.CarriedGrid grid in inventory.Carried)
        {
            foreach (ItemState item in grid.Slots)
            {
                if (item is GearState { Wears: true } gear)
                {
                    gear.durability = gear.data.maxDurability * fraction;
                    worn++;
                }
            }
        }
        inventory.NotifyChanged();
        GD.Print($"wear_gear: {worn} pieces at {fraction:P0} durability.");
    }

    // The first solid cell along the axis the player faces, else the nearest one
    // along any horizontal axis — so the verb still finds a wall when the player
    // is turned slightly away from it.
    private static bool TryFindRockFace(WorldState ws, Vector3I start, Vector3 forward, out Vector3I dir, out Vector3I face)
    {
        Vector3I ahead = Mathf.Abs(forward.X) >= Mathf.Abs(forward.Z)
            ? new Vector3I(forward.X >= 0f ? 1 : -1, 0, 0)
            : new Vector3I(0, 0, forward.Z >= 0f ? 1 : -1);
        Vector3I[] dirs = { ahead, Vector3I.Right, Vector3I.Left, Vector3I.Back, Vector3I.Forward };
        int best = int.MaxValue;
        dir = ahead;
        face = start;
        for (int d = 0; d < dirs.Length; d++)
        {
            for (int i = 1; i <= BombWallReach && i < best; i++)
            {
                Vector3I cell = start + dirs[d] * i;
                if (Blocks.HasGeometry(ws.GetBlockWorld(cell.X, cell.Y, cell.Z)))
                {
                    if (d == 0)
                    {
                        dir = dirs[d];
                        face = cell;
                        return true;
                    }
                    best = i;
                    dir = dirs[d];
                    face = cell;
                    break;
                }
            }
        }
        return best != int.MaxValue;
    }

    private static int ParseSpan(string[] tokens, int index, int fallback)
    {
        return tokens.Length > index && int.TryParse(tokens[index], out int n)
            ? Mathf.Clamp(n, 1, MaxBombWallSpan)
            : fallback;
    }

    // --- setvar ---------------------------------------------------------

    public static void SetDisabled(string arg, bool disabled)
    {
        string verb = disabled ? "disable" : "enable";
        Sim sim = Sim.Current;
        if (sim?.WorldState == null)
        {
            GD.PrintErr($"{verb}: no running game.");
            return;
        }
        string[] tokens = Tokenize(arg);
        if (tokens.Length == 0 || tokens[0] == ListToken)
        {
            var names = new SortedSet<string>(System.StringComparer.Ordinal);
            foreach (EntitySimState entity in sim.WorldState.AllNamed())
            {
                names.Add(entity.Disabled ? $"{entity.Name} (off)" : entity.Name);
            }
            GD.Print($"{verb}: usage `{verb} <name>`. Named: " + string.Join(", ", names));
            return;
        }
        int count = sim.SetEntityDisabled(tokens[0], disabled);
        if (count == 0)
        {
            GD.PrintErr($"{verb}: nothing is named '{tokens[0]}'. `{verb} ?` lists the names.");
            return;
        }
        GD.Print($"{verb}: {tokens[0]} ({count} entit{(count == 1 ? "y" : "ies")}) {(disabled ? "off" : "on")}.");
    }

    public static void Vanish(string arg)
    {
        const string verb = "vanish";
        Sim sim = Sim.Current;
        if (sim?.WorldState == null)
        {
            GD.PrintErr($"{verb}: no running game.");
            return;
        }
        string[] tokens = Tokenize(arg);
        if (tokens.Length == 0 || tokens[0] == ListToken)
        {
            var names = new SortedSet<string>(System.StringComparer.Ordinal);
            foreach (EntitySimState entity in sim.WorldState.AllNamed())
            {
                if (entity is MobSimState && entity.RuntimeNode != null)
                {
                    names.Add(entity.Name);
                }
            }
            GD.Print($"{verb}: usage `{verb} <name>`. Streamed-in named mobs: " + string.Join(", ", names));
            return;
        }
        if (new WorldScriptApi(sim).Vanish(tokens[0]))
        {
            GD.Print($"{verb}: {tokens[0]}");
        }
    }

    public static void SetVar(string arg)
    {
        ScriptVariableBank vars = Sim.Current?.WorldState?.SimState?.ScriptVars;
        if (vars == null)
        {
            GD.PrintErr("setvar: no running game.");
            return;
        }

        string[] tokens = Tokenize(arg);
        if (tokens.Length == 0 || tokens[0] == ListToken)
        {
            var names = new List<string>();
            foreach (StringName name in vars.DeclaredNames)
            {
                names.Add($"{name}={vars.GetInt(name)}");
            }
            names.Sort(System.StringComparer.Ordinal);
            GD.Print("setvar: usage `setvar <name> <true|false|int>`. Declared: " + string.Join(", ", names));
            return;
        }
        if (tokens.Length < 2)
        {
            GD.PrintErr("setvar: missing value. Usage `setvar <name> <true|false|int>`.");
            return;
        }

        var id = new StringName(tokens[0]);
        if (!vars.IsDeclared(id))
        {
            GD.PrintErr($"setvar: '{tokens[0]}' is not a declared variable. `setvar ?` lists them.");
            return;
        }
        long value;
        if (bool.TryParse(tokens[1], out bool b))
        {
            value = b ? 1 : 0;
        }
        else if (!long.TryParse(tokens[1], out value))
        {
            GD.PrintErr($"setvar: '{tokens[1]}' is neither true/false nor an integer.");
            return;
        }
        vars.SetInt(id, value);
        GD.Print($"setvar: {id} = {value}");
    }

    // --- setup ----------------------------------------------------------

    public static void Setup(string arg)
    {
        TestScenarioData[] scenarios = Sim.Current?.SimData?.testScenarios;
        if (scenarios == null || scenarios.Length == 0)
        {
            GD.PrintErr("setup: no scenarios authored on SimData.testScenarios.");
            return;
        }

        string name = arg?.Trim() ?? "";
        if (name.Length == 0 || name == ListToken)
        {
            GD.Print("setup: authored scenarios —");
            foreach (TestScenarioData s in scenarios)
            {
                GD.Print($"  {s?.scenarioName,-20} {s?.description}");
            }
            return;
        }

        TestScenarioData match = FindScenario(scenarios, name, out string error);
        if (match == null)
        {
            GD.PrintErr($"setup: {error}. `setup ?` lists the authored scenarios.");
            return;
        }
        RunScenario(match);
    }

    // Needs a running game with the party placed.
    public static void RunScenario(TestScenarioData scenario)
    {
        GD.Print($"setup: {scenario.scenarioName} — {scenario.description}");
        foreach (string raw in (scenario.commands ?? "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("//"))
            {
                continue;
            }
            GD.Print($"  > {line}");
            string result = CVarRegistry.ProcessCommand(line);
            if (!string.IsNullOrEmpty(result))
            {
                GD.Print($"    {result}");
            }
        }
    }

    private static TestScenarioData FindScenario(TestScenarioData[] scenarios, string name, out string error)
    {
        error = null;
        var hits = new List<TestScenarioData>();
        foreach (TestScenarioData s in scenarios)
        {
            if (string.IsNullOrEmpty(s?.scenarioName))
            {
                continue;
            }
            if (string.Equals(s.scenarioName, name, System.StringComparison.OrdinalIgnoreCase))
            {
                return s;
            }
            if (s.scenarioName.Contains(name, System.StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(s);
            }
        }
        if (hits.Count == 1)
        {
            return hits[0];
        }
        if (hits.Count > 1)
        {
            var names = new List<string>();
            foreach (TestScenarioData s in hits)
            {
                names.Add(s.scenarioName);
            }
            names.Sort();
            error = $"'{name}' is ambiguous: {string.Join(", ", names)}";
            return null;
        }
        error = $"unknown scenario '{name}'";
        return null;
    }

    private static string[] Tokenize(string arg)
    {
        return string.IsNullOrWhiteSpace(arg)
            ? System.Array.Empty<string>()
            : arg.Trim().Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
    }


}
