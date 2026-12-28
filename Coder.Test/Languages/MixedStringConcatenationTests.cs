// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Test.Languages;

using System.Text;
using ktsu.Coder.Ast;
using ktsu.Coder.Languages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Tests that <see cref="BinaryOperator.Add"/> on a string and a value that is not one converts the
/// value, in the three targets whose <c>+</c> does not (issue #350).
/// </summary>
/// <remarks>
/// <c>"count: " + n</c> raised <c>TypeError</c> in Python, did not build in Go, and in C++ added
/// <c>n</c> to the literal's address, so <c>label(3)</c> returned <c>"nt: "</c>.
/// </remarks>
[TestClass]
public class MixedStringConcatenationTests
{
	private static readonly (string Call, string Expected)[] Cases =
	[
		("label(3)", "count: 3"),
		("suffix(12)", "12 items"),
		("pair(1, -2)", "a=1, b=-2"),
		("twice(21)", "twice: 42"),
		("initial('J')", "initial: J"),
	];

	/// <summary>
	/// Tests that Python converts the operand that is not a string with <c>str</c>, on either side.
	/// </summary>
	[TestMethod]
	public void Python_ConvertsTheOperandThatIsNotAString()
	{
		string code = new PythonGenerator().Generate(Labels());

		StringAssert.Contains(code, "return (\"count: \" + str(n))");
		StringAssert.Contains(code, "return (str(n) + \" items\")");
		StringAssert.Contains(code, "return (((\"a=\" + str(a)) + \", b=\") + str(b))");
	}

	/// <summary>
	/// Tests that Go converts a number with <c>fmt.Sprint</c> and a rune with <c>string</c>, and
	/// imports <c>fmt</c> for it.
	/// </summary>
	[TestMethod]
	public void Go_ConvertsTheOperandThatIsNotAStringAndImportsFmt()
	{
		string code = new GoGenerator().Generate(Labels());

		StringAssert.Contains(code, "import \"fmt\"");
		StringAssert.Contains(code, "return (\"count: \" + fmt.Sprint(n))");
		StringAssert.Contains(code, "return (fmt.Sprint(n) + \" items\")");
		StringAssert.Contains(code, "return (\"initial: \" + string(c))");
	}

	/// <summary>
	/// Tests that Go imports <c>fmt</c> only when a join prints a value with it, since an unused
	/// import does not build.
	/// </summary>
	[TestMethod]
	public void Go_ImportsFmtOnlyForAJoinThatPrints()
	{
		FunctionDeclaration initial = new("initial") { ReturnType = "string" };
		initial.Parameters.Add(new Parameter("c", "char"));
		initial.Body.Add(new ReturnStatement(new BinaryExpression(Literal.Text("initial: "), BinaryOperator.Add, new VariableReference("c"))));

		FunctionDeclaration greet = new("greet") { ReturnType = "string" };
		greet.Parameters.Add(new Parameter("name", "string"));
		greet.Body.Add(new ReturnStatement(new BinaryExpression(Literal.Text("Hello, "), BinaryOperator.Add, new VariableReference("name"))));

		SourceFile file = new("main");
		file.Members.Add(initial);
		file.Members.Add(greet);

		string code = new GoGenerator().Generate(file);

		Assert.IsFalse(code.Contains("fmt", StringComparison.Ordinal), code);
		StringAssert.Contains(code, "return (\"Hello, \" + name)");
	}

	/// <summary>
	/// Tests that C++ converts a number with <c>std::to_string</c> and a <c>char</c> into a
	/// one-character <c>std::string</c>, and includes <c>&lt;string&gt;</c> for them.
	/// </summary>
	[TestMethod]
	public void Cpp_ConvertsTheOperandThatIsNotAString()
	{
		string code = new CppGenerator().Generate(Labels());

		StringAssert.Contains(code, "#include <string>");
		StringAssert.Contains(code, "return (\"count: \" + std::to_string(n));");
		StringAssert.Contains(code, "return (std::to_string(n) + \" items\");");
		StringAssert.Contains(code, "return (\"initial: \" + std::string(1, c));");
	}

	/// <summary>
	/// Tests that C++ writes <c>"true"</c> or <c>"false"</c> for a <c>bool</c> in a join.
	/// </summary>
	[TestMethod]
	public void Cpp_ConvertsABoolToItsWord()
	{
		FunctionDeclaration flag = new("flag") { ReturnType = "string" };
		flag.Parameters.Add(new Parameter("b", "bool"));
		flag.Body.Add(new ReturnStatement(new BinaryExpression(Literal.Text("flag: "), BinaryOperator.Add, new VariableReference("b"))));

		string code = new CppGenerator().Generate(flag);

		StringAssert.Contains(code, "return (\"flag: \" + std::string(b ? \"true\" : \"false\"));");
	}

	/// <summary>
	/// Tests that an operand whose type the AST does not establish is written as it was, since it may
	/// already be a string.
	/// </summary>
	[TestMethod]
	public void AnOperandOfUnknownTypeIsNotConverted()
	{
		FunctionDeclaration describe = new("describe") { ReturnType = "string" };
		describe.Body.Add(new ReturnStatement(new BinaryExpression(Literal.Text("value: "), BinaryOperator.Add, new VariableReference("mystery"))));

		Assert.IsFalse(new PythonGenerator().Generate(describe).Contains("str(", StringComparison.Ordinal));
		Assert.IsFalse(new GoGenerator().Generate(describe).Contains("fmt.Sprint", StringComparison.Ordinal));
		Assert.IsFalse(new CppGenerator().Generate(describe).Contains("std::to_string", StringComparison.Ordinal));
	}

	/// <summary>
	/// Tests that the generated Python returns the joined text.
	/// </summary>
	[TestMethod]
	public void Python_JoinsRun()
	{
		string? python = ToolchainHarness.FindOnPath("--version", "python3", "python");
		if (python is null)
		{
			Assert.Inconclusive("No Python interpreter on the path, so nothing was run.");
			return;
		}

		StringBuilder module = new(new PythonGenerator().Generate(Labels()));
		module.AppendLine();
		foreach ((string call, string expected) in Cases)
		{
			string pythonCall = call.Replace("'J'", "\"J\"", StringComparison.Ordinal);
			module.AppendLine($"r = {pythonCall}");
			module.AppendLine($"assert r == \"{expected}\", f\"{call} = {{r!r}}, expected {expected}\"");
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "check.py"), module.ToString());
			(int exitCode, string output) = ToolchainHarness.Run(python, "check.py", directory);
			Assert.AreEqual(0, exitCode, $"{output}{Environment.NewLine}{module}");
		});
	}

	/// <summary>
	/// Tests that the generated Go builds and returns the joined text.
	/// </summary>
	[TestMethod]
	public void Go_JoinsRun()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		string source = new GoGenerator().Generate(Labels());

		StringBuilder driver = new();
		driver.AppendLine("package main");
		driver.AppendLine();
		driver.AppendLine("import \"fmt\"");
		driver.AppendLine();
		driver.AppendLine("func main() {");
		foreach ((string call, _) in Cases)
		{
			driver.AppendLine($"\tfmt.Println({call})");
		}

		driver.AppendLine("}");

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), "module labels\n\ngo 1.21\n");
			File.WriteAllText(Path.Combine(directory, "driver.go"), driver.ToString());
			File.WriteAllText(Path.Combine(directory, "labels.go"), source);

			(int exitCode, string output) = ToolchainHarness.Run("go", "run .", directory);
			Assert.AreEqual(0, exitCode, $"go rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");
			Assert.AreEqual(Expected(), output.Trim().ReplaceLineEndings("\n"), source);
		});
	}

	/// <summary>
	/// Tests that the generated C++ compiles and returns the joined text.
	/// </summary>
	[TestMethod]
	public void Cpp_JoinsRun()
	{
		string? compiler = ToolchainHarness.FindOnPath("--version", "c++", "g++", "clang++");
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		SourceFile header = Labels();
		header.IsHeader = true;
		string source = new CppGenerator().Generate(header);

		StringBuilder driver = new();
		driver.AppendLine("#include \"labels.hpp\"");
		driver.AppendLine("#include <iostream>");
		driver.AppendLine();
		driver.AppendLine("int main()");
		driver.AppendLine("{");
		foreach ((string call, _) in Cases)
		{
			driver.AppendLine($"\tstd::cout << {call} << '\\n';");
		}

		driver.AppendLine("\treturn 0;");
		driver.AppendLine("}");

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "labels.hpp"), source);
			File.WriteAllText(Path.Combine(directory, "driver.cpp"), driver.ToString());

			(int exitCode, string output) = ToolchainHarness.Run(compiler, "-std=c++20 -Wall -Wextra -pedantic driver.cpp -o driver", directory);
			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");

			(int runExit, string runOutput) = ToolchainHarness.Run(Path.Combine(directory, "driver"), string.Empty, directory);
			Assert.AreEqual(0, runExit, runOutput);
			Assert.AreEqual(Expected(), runOutput.Trim().ReplaceLineEndings("\n"), source);
		});
	}

	private static string Expected() => string.Join("\n", Cases.Select(c => c.Expected));

	private static SourceFile Labels()
	{
		FunctionDeclaration label = new("label") { ReturnType = "string" };
		label.Parameters.Add(new Parameter("n", "int"));
		label.Body.Add(new ReturnStatement(new BinaryExpression(Literal.Text("count: "), BinaryOperator.Add, new VariableReference("n"))));

		FunctionDeclaration suffix = new("suffix") { ReturnType = "string" };
		suffix.Parameters.Add(new Parameter("n", "int"));
		suffix.Body.Add(new ReturnStatement(new BinaryExpression(new VariableReference("n"), BinaryOperator.Add, Literal.Text(" items"))));

		FunctionDeclaration pair = new("pair") { ReturnType = "string" };
		pair.Parameters.Add(new Parameter("a", "int"));
		pair.Parameters.Add(new Parameter("b", "int"));
		pair.Body.Add(new ReturnStatement(new BinaryExpression(
			new BinaryExpression(
				new BinaryExpression(Literal.Text("a="), BinaryOperator.Add, new VariableReference("a")),
				BinaryOperator.Add,
				Literal.Text(", b=")),
			BinaryOperator.Add,
			new VariableReference("b"))));

		// The number is a local, so knowing to import fmt needs the local's type before the body is
		// written.
		FunctionDeclaration twice = new("twice") { ReturnType = "string" };
		twice.Parameters.Add(new Parameter("n", "int"));
		twice.Body.Add(new VariableDeclaration("doubled", "int", new BinaryExpression(new VariableReference("n"), BinaryOperator.Multiply, Literal.Number(2))));
		twice.Body.Add(new ReturnStatement(new BinaryExpression(Literal.Text("twice: "), BinaryOperator.Add, new VariableReference("doubled"))));

		FunctionDeclaration initial = new("initial") { ReturnType = "string" };
		initial.Parameters.Add(new Parameter("c", "char"));
		initial.Body.Add(new ReturnStatement(new BinaryExpression(Literal.Text("initial: "), BinaryOperator.Add, new VariableReference("c"))));

		SourceFile file = new("main");
		file.Members.Add(label);
		file.Members.Add(suffix);
		file.Members.Add(pair);
		file.Members.Add(twice);
		file.Members.Add(initial);
		return file;
	}
}
