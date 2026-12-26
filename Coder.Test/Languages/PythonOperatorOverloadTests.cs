// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Test.Languages;

using System.Text;
using ktsu.Coder.Ast;
using ktsu.Coder.Languages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Tests that Python writes an operator overload or a conversion as the special method Python calls for it (#303).
/// </summary>
/// <remarks>
/// Every <see cref="FunctionKind.Operator"/> and <see cref="FunctionKind.ConversionOperator"/> member
/// used to become the note "operator + has no Python spelling", while each call site still wrote
/// <c>v + w</c>, which then raised <c>TypeError</c>. The generated module is run, since that is the
/// failure no text assertion sees.
/// </remarks>
[TestClass]
public class PythonOperatorOverloadTests
{
	private static VariableReference Ref(string name) => new(name);

	private static ConstructionExpression NewVec(Expression x) => new(new TypeReference("Vec")) { Arguments = { x } };

	private static FunctionDeclaration Operator(string symbol, string returnType, Expression result, params string[] parameters)
	{
		FunctionDeclaration function = new(symbol) { Kind = FunctionKind.Operator, ReturnType = new TypeReference(returnType) };
		foreach (string parameter in parameters)
		{
			function.Parameters.Add(new Parameter(parameter, "Vec"));
		}

		function.Body.Add(new ReturnStatement(result));
		return function;
	}

	private static SourceFile File()
	{
		ClassDeclaration vec = new("Vec");

		FunctionDeclaration constructor = new("Vec") { Kind = FunctionKind.Constructor };
		constructor.Parameters.Add(new Parameter("x", "int"));
		constructor.Body.Add(new AssignmentStatement(Ref("self.x"), Ref("x")));
		vec.Members.Add(constructor);

		vec.Members.Add(Operator("+", "Vec", NewVec(new BinaryExpression(Ref("self.x"), BinaryOperator.Add, Ref("rhs.x"))), "rhs"));
		vec.Members.Add(Operator("-", "Vec", NewVec(new BinaryExpression(Ref("self.x"), BinaryOperator.Subtract, Ref("rhs.x"))), "rhs"));
		vec.Members.Add(Operator("-", "Vec", NewVec(new UnaryExpression(UnaryOperator.Negate, Ref("self.x")))));
		vec.Members.Add(Operator("==", "bool", new BinaryExpression(Ref("self.x"), BinaryOperator.Equal, Ref("rhs.x")), "rhs"));
		vec.Members.Add(Operator("<", "bool", new BinaryExpression(Ref("self.x"), BinaryOperator.LessThan, Ref("rhs.x")), "rhs"));

		// A friend operator declares its left operand, which becomes the special method's receiver.
		FunctionDeclaration times = Operator("*", "Vec", NewVec(new BinaryExpression(Ref("a.x"), BinaryOperator.Multiply, Ref("b.x"))), "a", "b");
		times.IsFriend = true;
		vec.Members.Add(times);

		FunctionDeclaration toInt = new() { Kind = FunctionKind.ConversionOperator, ReturnType = new TypeReference("int") };
		toInt.Body.Add(new ReturnStatement(Ref("self.x")));
		vec.Members.Add(toInt);

		vec.Members.Add(new FunctionDeclaration("=") { Kind = FunctionKind.Operator });

		SourceFile file = new("vec");
		file.Members.Add(vec);
		return file;
	}

	/// <summary>
	/// Tests that each overloadable operator is written as its special method.
	/// </summary>
	[TestMethod]
	public void Operators_AreWrittenAsSpecialMethods()
	{
		string source = new PythonGenerator().Generate(File());

		Assert.Contains("def __add__(self, rhs: Vec) -> Vec:", source, StringComparison.Ordinal, source);
		Assert.Contains("def __sub__(self, rhs: Vec) -> Vec:", source, StringComparison.Ordinal, source);
		Assert.Contains("def __neg__(self) -> Vec:", source, StringComparison.Ordinal, source);
		Assert.Contains("def __eq__(self, rhs: Vec) -> bool:", source, StringComparison.Ordinal, source);
		Assert.Contains("def __lt__(self, rhs: Vec) -> bool:", source, StringComparison.Ordinal, source);
		Assert.Contains("def __mul__(a: Vec, b: Vec) -> Vec:", source, StringComparison.Ordinal, source);
		Assert.Contains("def __int__(self) -> int:", source, StringComparison.Ordinal, source);
		Assert.Contains("# operator = has no Python spelling.", source, StringComparison.Ordinal, source);
		Assert.DoesNotContain("operator + has no Python spelling", source, StringComparison.Ordinal, source);
	}

	/// <summary>
	/// Tests that every overloadable binary operator is written as its special method.
	/// </summary>
	/// <param name="symbol">The operator's symbol.</param>
	/// <param name="expected">The special method's name.</param>
	[TestMethod]
	[DataRow("+", "__add__")]
	[DataRow("-", "__sub__")]
	[DataRow("*", "__mul__")]
	[DataRow("/", "__truediv__")]
	[DataRow("%", "__mod__")]
	[DataRow("==", "__eq__")]
	[DataRow("!=", "__ne__")]
	[DataRow("<", "__lt__")]
	[DataRow("<=", "__le__")]
	[DataRow(">", "__gt__")]
	[DataRow(">=", "__ge__")]
	[DataRow("&", "__and__")]
	[DataRow("|", "__or__")]
	[DataRow("^", "__xor__")]
	[DataRow("<<", "__lshift__")]
	[DataRow(">>", "__rshift__")]
	public void BinaryOperator_IsWrittenAsItsSpecialMethod(string symbol, string expected)
	{
		string source = Generate(Operator(symbol, "Vec", Ref("rhs"), "rhs"));
		Assert.Contains($"def {expected}(self, rhs: Vec) -> Vec:", source, StringComparison.Ordinal, source);
	}

	/// <summary>
	/// Tests that every overloadable unary operator is written as its special method.
	/// </summary>
	/// <param name="symbol">The operator's symbol.</param>
	/// <param name="expected">The special method's name.</param>
	[TestMethod]
	[DataRow("-", "__neg__")]
	[DataRow("+", "__pos__")]
	[DataRow("~", "__invert__")]
	public void UnaryOperator_IsWrittenAsItsSpecialMethod(string symbol, string expected)
	{
		string source = Generate(Operator(symbol, "Vec", Ref("self")));
		Assert.Contains($"def {expected}(self) -> Vec:", source, StringComparison.Ordinal, source);
	}

	/// <summary>
	/// Tests that a conversion is written as the special method for the kind of value it gives.
	/// </summary>
	/// <param name="type">The type converted to.</param>
	/// <param name="expected">The special method's name.</param>
	[TestMethod]
	[DataRow("long", "__int__")]
	[DataRow("double", "__float__")]
	[DataRow("bool", "__bool__")]
	[DataRow("string", "__str__")]
	public void Conversion_IsWrittenAsItsSpecialMethod(string type, string expected)
	{
		FunctionDeclaration conversion = new() { Kind = FunctionKind.ConversionOperator, ReturnType = new TypeReference(type) };
		conversion.Body.Add(new ReturnStatement(Ref("self.x")));
		string source = Generate(conversion);
		Assert.Contains($"def {expected}(self) ->", source, StringComparison.Ordinal, source);
	}

	/// <summary>
	/// Tests that an operator or a conversion Python has no special method for stays a note.
	/// </summary>
	[TestMethod]
	public void InexpressibleOperators_StayNotes()
	{
		FunctionDeclaration toVec = new() { Kind = FunctionKind.ConversionOperator, ReturnType = new TypeReference("Point") };
		toVec.Body.Add(new ReturnStatement(Ref("self")));
		string source = Generate(
			toVec,
			Operator("&&", "bool", Ref("rhs"), "rhs"),
			Operator("+", "Vec", Ref("a"), "a", "b"));
		Assert.Contains("# conversion to Point has no Python spelling.", source, StringComparison.Ordinal, source);
		Assert.Contains("# operator && has no Python spelling.", source, StringComparison.Ordinal, source);
		Assert.Contains("# operator + has no Python spelling.", source, StringComparison.Ordinal, source);
	}

	private static string Generate(params FunctionDeclaration[] members)
	{
		ClassDeclaration vec = new("Vec");
		foreach (FunctionDeclaration member in members)
		{
			vec.Members.Add(member);
		}

		SourceFile file = new("vec");
		file.Members.Add(vec);
		return new PythonGenerator().Generate(file);
	}

	/// <summary>
	/// Tests that the generated class adds, subtracts, negates, multiplies, compares and converts when run.
	/// </summary>
	[TestMethod]
	public void Operators_WorkWhenRun()
	{
		string? python = ToolchainHarness.FindOnPath("--version", "python3", "python");
		if (python is null)
		{
			Assert.Inconclusive("No Python interpreter on the path, so nothing was run.");
			return;
		}

		string source = new PythonGenerator().Generate(File());
		StringBuilder module = new(source);
		module.AppendLine();
		module.AppendLine("a = Vec(2)");
		module.AppendLine("b = Vec(5)");
		module.AppendLine("print((a + b).x, (b - a).x, (-a).x, (a * b).x)");
		module.AppendLine("print(a == Vec(2), a == b, a < b, b < a)");
		module.AppendLine("print(int(b))");

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			System.IO.File.WriteAllText(Path.Combine(directory, "check.py"), module.ToString());
			(int exitCode, string output) = ToolchainHarness.Run(python, "check.py", directory);
			Assert.AreEqual(0, exitCode, $"{output}{Environment.NewLine}{source}");
			Assert.AreEqual("7 3 -2 10\nTrue False True False\n5", output.Trim().ReplaceLineEndings("\n"), source);
		});
	}
}
