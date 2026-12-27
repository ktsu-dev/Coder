// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Test.Languages;

using System.Globalization;
using System.Text;
using ktsu.Coder.Ast;
using ktsu.Coder.Languages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Tests that Python and JavaScript wrap unsigned and 8- and 16-bit arithmetic the way the C family does (#479).
/// </summary>
/// <remarks>
/// Both languages have integers that do not overflow, so <c>uint 0 - 1</c> gave -1 and <c>byte 255 + 1</c>
/// gave 256 where C, Go and C# give 4294967295 and 0. The generated code is run rather than read, since
/// the wrong answer is a number like the right one. Every expected value is the C# <c>unchecked</c>
/// result of the same operation at the declared type. Signed <c>int</c> and <c>long</c> overflow is
/// undefined behaviour in C and C++, so it is deliberately left unwrapped, and a case pins that.
/// </remarks>
[TestClass]
public class FixedWidthArithmeticWrapTests
{
	/// <summary>
	/// One generated function of two parameters, the arguments it is called with and the result C gives.
	/// </summary>
	/// <param name="Name">The function's name.</param>
	/// <param name="Type">The type of both parameters and of the result.</param>
	/// <param name="Arguments">The call's argument list, as source text both languages read.</param>
	/// <param name="Expected">The result the C family gives.</param>
	/// <param name="Body">Adds the function's statements.</param>
	private sealed record Case(string Name, string Type, string Arguments, string Expected, Func<FunctionDeclaration, FunctionDeclaration> Body);

	private static readonly Case[] Cases =
	[
		new("usub", "uint", "0, 1", Invariant(unchecked(0U - 1U)), f => Returning(f, BinaryOperator.Subtract)),
		new("uadd", "uint", "4294967295, 1", Invariant(unchecked(4294967295U + 1U)), f => Returning(f, BinaryOperator.Add)),
		new("umul", "uint", "65536, 65536", Invariant(unchecked(65536U * 65536U)), f => Returning(f, BinaryOperator.Multiply)),
		new("umul_big", "uint", "4294967295, 4294967295", Invariant(unchecked(4294967295U * 4294967295U)), f => Returning(f, BinaryOperator.Multiply)),
		new("ulsub", "ulong", "0, 1", Invariant(unchecked(0UL - 1UL)), f => Returning(f, BinaryOperator.Subtract)),
		new("uladd", "ulong", "9223372036854775808, 9223372036854775808", Invariant(unchecked(9223372036854775808UL + 9223372036854775808UL)), f => Returning(f, BinaryOperator.Add)),
		new("ulmul", "ulong", "4294967296, 4294967296", Invariant(unchecked(4294967296UL * 4294967296UL)), f => Returning(f, BinaryOperator.Multiply)),
		new("badd", "byte", "255, 1", Invariant(unchecked((byte)(255 + 1))), f => Returning(f, BinaryOperator.Add)),
		new("bsub", "byte", "0, 1", Invariant(unchecked((byte)(0 - 1))), f => Returning(f, BinaryOperator.Subtract)),
		new("bmul", "byte", "16, 16", Invariant(unchecked((byte)(16 * 16))), f => Returning(f, BinaryOperator.Multiply)),
		new("bshl", "byte", "255, 1", Invariant(unchecked((byte)(255 << 1))), f => Returning(f, BinaryOperator.LeftShift)),
		new("bnot", "byte", "0, 0", Invariant(unchecked((byte)~0)), f => ReturningUnary(f, UnaryOperator.BitwiseNot)),
		new("sbadd", "sbyte", "127, 1", Invariant(unchecked((sbyte)(127 + 1))), f => Returning(f, BinaryOperator.Add)),
		new("sbshl", "sbyte", "64, 1", Invariant(unchecked((sbyte)(64 << 1))), f => Returning(f, BinaryOperator.LeftShift)),
		new("sadd", "short", "32767, 1", Invariant(unchecked((short)(32767 + 1))), f => Returning(f, BinaryOperator.Add)),
		new("smul", "short", "256, 256", Invariant(unchecked((short)(256 * 256))), f => Returning(f, BinaryOperator.Multiply)),
		new("sshl", "short", "16384, 1", Invariant(unchecked((short)(16384 << 1))), f => Returning(f, BinaryOperator.LeftShift)),
		new("usadd", "ushort", "65535, 1", Invariant(unchecked((ushort)(65535 + 1))), f => Returning(f, BinaryOperator.Add)),
		new("usshl", "ushort", "65535, 1", Invariant(unchecked((ushort)(65535 << 1))), f => Returning(f, BinaryOperator.LeftShift)),
		new("usnot", "ushort", "0, 0", Invariant(unchecked((ushort)~0)), f => ReturningUnary(f, UnaryOperator.BitwiseNot)),
		new("usneg", "ushort", "5, 0", Invariant(unchecked((ushort)-5)), f => ReturningUnary(f, UnaryOperator.Negate)),
		new("sub_assign_uint", "uint", "0, 1", Invariant(unchecked(0U - 1U)), f => Assigning(f, AssignmentOperator.SubtractAssign)),
		new("add_assign_byte", "byte", "255, 1", Invariant(unchecked((byte)(255 + 1))), f => Assigning(f, AssignmentOperator.AddAssign)),
		new("mul_assign_ulong", "ulong", "4294967296, 4294967296", Invariant(unchecked(4294967296UL * 4294967296UL)), f => Assigning(f, AssignmentOperator.MultiplyAssign)),

		// Signed int overflow is undefined in C and C++, so it is left as the language computes it.
		new("iadd", "int", "2147483647, 1", "2147483648", f => Returning(f, BinaryOperator.Add)),
	];

	private static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);

	private static string Invariant(ulong value) => value.ToString(CultureInfo.InvariantCulture);

	private static FunctionDeclaration Returning(FunctionDeclaration function, BinaryOperator op)
	{
		function.Body.Add(new ReturnStatement(new BinaryExpression(new VariableReference("a"), op, new VariableReference("b"))));
		return function;
	}

	private static FunctionDeclaration ReturningUnary(FunctionDeclaration function, UnaryOperator op)
	{
		function.Body.Add(new ReturnStatement(new UnaryExpression(op, new VariableReference("a"))));
		return function;
	}

	private static FunctionDeclaration Assigning(FunctionDeclaration function, AssignmentOperator op)
	{
		function.Body.Add(new AssignmentStatement(new VariableReference("a"), new VariableReference("b"), op));
		function.Body.Add(new ReturnStatement(new VariableReference("a")));
		return function;
	}

	private static SourceFile File()
	{
		SourceFile file = new("main");
		foreach (Case entry in Cases)
		{
			FunctionDeclaration function = new(entry.Name) { ReturnType = new TypeReference(entry.Type) };
			function.Parameters.Add(new Parameter("a", entry.Type));
			function.Parameters.Add(new Parameter("b", entry.Type));
			file.Members.Add(entry.Body(function));
		}

		return file;
	}

	private static void RunAndCompare(string command, string file, string program, string expected, string source)
	{
		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			System.IO.File.WriteAllText(Path.Combine(directory, file), program);
			(int exitCode, string output) = ToolchainHarness.Run(command, file, directory);
			Assert.AreEqual(0, exitCode, $"{output}{Environment.NewLine}{source}");
			Assert.AreEqual(expected, output.Trim().ReplaceLineEndings("\n"), source);
		});
	}

	/// <summary>
	/// Tests that the Python output wraps unsigned and narrow arithmetic to the declared width.
	/// </summary>
	[TestMethod]
	public void Python_FixedWidthArithmetic_WrapsLikeC()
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
		StringBuilder expected = new();
		foreach (Case entry in Cases)
		{
			module.AppendLine(FormattableString.Invariant($"print(f\"{entry.Name} {{{entry.Name}({entry.Arguments})}}\")"));
			expected.Append(FormattableString.Invariant($"{entry.Name} {entry.Expected}\n"));
		}

		RunAndCompare(python, "check.py", module.ToString(), expected.ToString().Trim(), source);
	}

	/// <summary>
	/// Tests that the JavaScript output wraps unsigned and narrow arithmetic to the declared width.
	/// </summary>
	/// <remarks>
	/// A <c>ulong</c> past 2^53 is rounded by JavaScript's number conversion, which #256 accepted, so each
	/// result is compared with the exact one rounded the same way.
	/// </remarks>
	[TestMethod]
	public void JavaScript_FixedWidthArithmetic_WrapsLikeC()
	{
		string? node = ToolchainHarness.FindOnPath("--version", "node");
		if (node is null)
		{
			Assert.Inconclusive("No JavaScript runtime on the path, so nothing was run.");
			return;
		}

		string source = new JavaScriptGenerator().Generate(File());
		StringBuilder module = new(source);
		module.AppendLine();
		StringBuilder expected = new();
		foreach (Case entry in Cases)
		{
			string arguments = entry.Type == "ulong"
				? string.Join(", ", entry.Arguments.Split(", ").Select(argument => $"Number({argument}n)"))
				: entry.Arguments;
			module.AppendLine(FormattableString.Invariant($"console.log(`{entry.Name} ${{{entry.Name}({arguments}) === Number({entry.Expected}n)}}`);"));
			expected.Append(FormattableString.Invariant($"{entry.Name} true\n"));
		}

		RunAndCompare(node, "check.js", module.ToString(), expected.ToString().Trim(), source);
	}
}
