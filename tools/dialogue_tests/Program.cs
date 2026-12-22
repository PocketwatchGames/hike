using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

// Runs every public static void method of every class named *Tests.
//
//   dotnet run --project tools/dialogue_tests [-- <part of a test name>]
class Program
{
	static int Main(string[] args)
	{
		string filter = args.Length > 0 ? args[0] : "";
		int passed = 0;
		int failed = 0;
		foreach (Type type in Assembly.GetExecutingAssembly().GetTypes())
		{
			if (!type.Name.EndsWith("Tests", StringComparison.Ordinal))
			{
				continue;
			}
			foreach (MethodInfo test in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
			{
				string name = $"{type.Name}.{test.Name}";
				if (test.GetParameters().Length > 0 || name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
				{
					continue;
				}
				try
				{
					test.Invoke(null, null);
					passed++;
				}
				catch (TargetInvocationException e)
				{
					failed++;
					string what = e.InnerException is CheckFailed ? e.InnerException.Message : e.InnerException.ToString();
					Console.Error.WriteLine($"FAIL {name}\n     {what}");
				}
			}
		}
		Console.WriteLine($"DialogueTests: {passed} passed, {failed} failed.");
		return failed > 0 || passed == 0 ? 1 : 0;
	}
}

class CheckFailed : Exception
{
	public CheckFailed(string message) : base(message)
	{
	}
}

static class Check
{
	public static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

	public static void True(bool condition, string message)
	{
		if (!condition)
		{
			throw new CheckFailed(message);
		}
	}

	public static void Equal<T>(T expected, T actual, string what)
	{
		True(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: expected <{expected}>, got <{actual}>");
	}
}
