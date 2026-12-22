using static TestTree;

// The shop-lines form: one text per ShopMoment, written to the character's own
// `shop:` rows through the workspace.
static class ShopLineTests
{
	static DialogueWorkspace Open(out TestTree tree, out DialogueFile guard, params string[] rows)
	{
		tree = new TestTree();
		tree.Guard(rows);
		DialogueWorkspace workspace = DialogueWorkspace.Open(tree.Root, DialogueLimits.Default, 100);
		guard = workspace.Files[0];
		workspace.Select(guard);
		return workspace;
	}

	static string Keys(DialogueFile file)
	{
		return string.Join(",", new System.Collections.Generic.List<DialogueRow>(file.Document.Rows).ConvertAll(r => r.Key));
	}

	public static void TypingMakesEditsAndRemovesTheRow()
	{
		DialogueWorkspace workspace = Open(out TestTree tree, out DialogueFile guard,
			Row("greeting", "Hi.", id: "guard_1"),
			Row("shop:greet_gift", "A gift?", id: "guard_2"),
			Row("shop:gift_thanks", "Thanks.", id: "guard_3"));
		using TestTree _ = tree;
		string was = DialogueWriter.Write(guard.Document);

		// Between the two it already has, in the order of ShopMoment.All.
		workspace.TypeShopLine(guard, ShopMoment.OfferGift, "O");
		workspace.TypeShopLine(guard, ShopMoment.OfferGift, "Oh.");
		workspace.Commit();
		Check.Equal("greeting,shop:greet_gift,shop:offer_gift,shop:gift_thanks", Keys(guard), "a new row among the shop rows");
		DialogueRow made = DialogueShopLines.Find(guard.Document, ShopMoment.OfferGift);
		Check.True(made.Text == "Oh." && made.Id.Length > 0, "the new row has the text, and an id once committed");
		workspace.Undo();
		Check.Equal(was, DialogueWriter.Write(guard.Document), "the run of typing is one undo step");

		// Before every shop row, when its moment comes first.
		workspace.TypeShopLine(guard, ShopMoment.GreetTrade, "Trade?");
		Check.Equal("greeting,shop:greet_trade,shop:greet_gift,shop:gift_thanks", Keys(guard), "ahead of a later moment");
		workspace.Undo();

		workspace.TypeShopLine(guard, ShopMoment.GreetGift, "A gift!");
		Check.Equal("A gift!", guard.Document.Rows[1].Text, "an edit keeps its row");
		workspace.TypeShopLine(guard, ShopMoment.GreetGift, "");
		workspace.Commit();
		Check.Equal("greeting,shop:gift_thanks", Keys(guard), "emptied, the row goes");
		workspace.Undo();
		Check.Equal(was, DialogueWriter.Write(guard.Document), "undo brings it back with its id");

		workspace.TypeShopLine(guard, ShopMoment.TradeDone, "");
		Check.True(workspace.History.NextUndo == null, "emptying a moment with no row is no edit");
	}

	public static void TheLastRowStaysAndTheCharacterIsHandedOn()
	{
		DialogueWorkspace workspace = Open(out TestTree tree, out DialogueFile guard,
			Row("shop:greet_gift", "A gift?", id: "guard_2", name: "Bob"),
			Row("shop:gift_thanks", "Thanks.", id: "guard_3"));
		using TestTree _ = tree;
		workspace.TypeShopLine(guard, ShopMoment.GreetGift, "");
		Check.True(guard.Document.Rows.Count == 1 && guard.Document.Rows[0].Name == "Bob", "the name moved to the row that stays");
		workspace.TypeShopLine(guard, ShopMoment.GiftThanks, "");
		Check.True(guard.Document.Rows.Count == 1 && guard.Document.Rows[0].Text.Length == 0, "the only row is emptied, not removed");
	}

	public static void TheFallbackIsFoundByItsCompiledPath()
	{
		DialogueWorkspace workspace = Open(out TestTree tree, out DialogueFile guard, Row("shop:greet_gift", "A gift?", id: "guard_2"));
		using TestTree _ = tree;
		string path = System.IO.Path.GetRelativePath(tree.Root, DialoguePaths.CompiledConversation(tree.Root, World, "guard"));
		Check.True(workspace.CompiledTo(path) == guard, "found");
		Check.True(workspace.CompiledTo("resources/nothing.tres") == null, "nothing there");
	}
}
