using Godot;
using Godot.Collections;

// What making an item at a crafting station or a cookpot takes
// (ItemData.recipe). Knowing it is keyed by the item it makes
// (SimState.IsRecipeDiscovered); until then it is found by experimenting, matched
// by Recipes.TryMatch against SimData.recipes.
// [Tool]: in the item closure (ItemEvent → ItemData) — see
// the [Tool]-parent rule in the root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class RecipeData : Resource
{
	// An experiment matches any amount in [count, count + range]; crafting from the
	// recipe list pays `count`. Identity is matched up the ItemData.parent chain.
	[Export] public Array<RecipeInput> inputs = new();

	// Made on a station's Cooking tab; otherwise on its Crafting tab.
	[Export] public bool cooked;

	// Higher wins when several recipes match the same inputs; ties go to the
	// smallest total range (the most specific).
	[Export] public int priority;

	// How many of the item one craft makes — a stack when the item stacks, that
	// many separate items when it doesn't.
	[Export(PropertyHint.Range, "1,99,1,or_greater")] public int count = 1;

	// In-world hours one craft takes in the station's queue. 0 = made on the spot
	// and handed to the maker, without joining the queue.
	[Export(PropertyHint.Range, "0,100,0.01,or_greater")] public float hours = 1f;

	public bool IsInstant => hours <= 0f;

	public bool HasInputs => inputs != null && inputs.Count > 0;
}
