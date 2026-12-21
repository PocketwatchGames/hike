using System;
using System.Globalization;

// A language-understanding gate, as written in a condition cell:
//
//   understands>=60%            the speaker's own tongue, at least 60% understood
//   understands<100%            ...not yet fully understood
//   understands:scritch>=50%    a named language (its LanguageData.id)
//
// Inline for the same reason npcvar: is: the whole content is (language, op,
// percent), and a .tres per threshold is authoring cost with nothing reusable in
// it. Only >= and < exist - the gate and its negation, which is every way the
// two sides of one threshold are used. The % is optional.
public sealed class UnderstandsTest
{
	// Null = the speaker's language (the condition's default).
	public string Language;
	// 0..1.
	public float Threshold;
	public bool Below;

	public static bool IsToken(string token)
	{
		string prefix = ActionCommand.UnderstandsPrefix;
		if (!token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || token.Length == prefix.Length)
		{
			return false;
		}
		char next = token[prefix.Length];
		return next == ':' || next == '>' || next == '<' || next == '=' || next == '!';
	}

	// The gate, or null with `error` saying why.
	public static UnderstandsTest Parse(string token, out string error)
	{
		error = null;
		string body = token.Substring(ActionCommand.UnderstandsPrefix.Length).Trim();
		int opAt = body.IndexOfAny(new[] { '>', '<', '=', '!' });
		if (opAt < 0)
		{
			error = $"'{token}' has no threshold - say e.g. 'understands>=60%'";
			return null;
		}

		var test = new UnderstandsTest();
		string languagePart = body.Substring(0, opAt).Trim();
		if (languagePart.Length > 0)
		{
			if (languagePart[0] != ':' || languagePart.Length == 1)
			{
				error = $"'{token}' - name a language as 'understands:<id>>=60%'";
				return null;
			}
			test.Language = languagePart.Substring(1).Trim();
		}

		string rest = body.Substring(opAt);
		string op;
		if (rest.StartsWith(">=", StringComparison.Ordinal))
		{
			op = ">=";
		}
		else if (rest.StartsWith("<", StringComparison.Ordinal) && !rest.StartsWith("<=", StringComparison.Ordinal))
		{
			op = "<";
			test.Below = true;
		}
		else
		{
			error = $"'{token}' - an understanding gate is '>=' or '<' (the gate and its negation)";
			return null;
		}

		string value = rest.Substring(op.Length).Trim().TrimEnd('%').Trim();
		if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int percent) || percent < 0 || percent > 100)
		{
			error = $"'{token}' compares against '{value}', which is not a whole percent from 0 to 100";
			return null;
		}
		test.Threshold = percent / 100f;
		return test;
	}
}
