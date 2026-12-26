// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Test.Languages;

using System.Text;
using ktsu.Coder.Ast;
using ktsu.Coder.Languages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Tests that a unary <c>-</c>, <c>+</c> or <c>~</c> has its operand's static type (#267).
/// </summary>
/// <remarks>
/// <c>StaticType</c> had no case for them, so <c>-a</c> was of unknown type: C declared a local
/// initialised from it <c>void*</c>, Go typed <c>-(1.5f)</c> as <c>float64</c>, and Python and
/// JavaScript did true division on <c>-a / 2</c>, giving -3.5 where every other target gives -3.
/// The generated code is compiled or run, since the wrong answer is a number like the right one.
/// </remarks>
[TestClass]
public class UnaryStaticTypeTests
{
	private static UnaryExpression Negated(Expression operand) => new(UnaryOperator.Negate, operand);

	private static BinaryExpression Halved(Expression value) => new(value, BinaryOperator.Divide, new LiteralExpression<int>(2));

	private static SourceFile File()
	{
		SourceFile file = new("main");

		// int f(int a) { var b = -a; return b / 2; }
		FunctionDeclaration f = new("f") { ReturnType = new TypeReference("int") };
		f.Parameters.Add(new Parameter("a", "int"));
		f.Body.Add(new VariableDeclaration("b", null, Negated(new VariableReference("a"))));
		f.Body.Add(new ReturnStatement(Halved(new VariableReference("b"))));
		file.Members.Add(f);

		// float g() { var x = -(1.5f); return x; }
		FunctionDeclaration g = new("g") { ReturnType = new TypeReference("float") };
		g.Body.Add(new VariableDeclaration("x", null, Negated(new LiteralExpression<float>(1.5f))));
		g.Body.Add(new ReturnStatement(new VariableReference("x")));
		file.Members.Add(g);

		// int k(int a) { return -a / 2; }
		FunctionDeclaration k = new("k") { ReturnType = new TypeReference("int") };
		k.Parameters.Add(new Parameter("a", "int"));
		k.Body.Add(new ReturnStatement(Halved(Negated(new VariableReference("a")))));
		file.Members.Add(k);

		// int m(int a) { var c = ~a; return c / 2; }
		FunctionDeclaration m = new("m") { ReturnType = new TypeReference("int") };
		m.Parameters.Add(new Parameter("a", "int"));
		m.Body.Add(new VariableDeclaration("c", null, new UnaryExpression(UnaryOperator.BitwiseNot, new VariableReference("a"))));
		m.Body.Add(new ReturnStatement(Halved(new VariableReference("c"))));
		file.Members.Add(m);

		return file;
	}

	// f(7) = -7 / 2, g() = -1.5, k(7) = -7 / 2 and m(6) = ~6 / 2 = -7 / 2, each truncated toward zero.
	private const string Expected = "-3\n-1.5\n-3\n-3";

	private static void RunAndCompare(string command, string arguments, string file, string program, string source, string expected = Expected)
	{
		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			System.IO.File.WriteAllText(Path.Combine(directory, file), program);
			(int exitCode, string output) = ToolchainHarness.Run(command, arguments, directory);
			Assert.AreEqual(0, exitCode, $"{output}{Environment.NewLine}{source}");
			Assert.AreEqual(expected, output.Trim().ReplaceLineEndings("\n"), source);
		});
	}

	/// <summary>
	/// Tests that Python truncates an integer quotient whose dividend is a unary expression.
	/// </summary>
	[TestMethod]
	public void Python_UnaryOperand_DividesAsInteger()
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
		module.AppendLine("print(f(7))");
		module.AppendLine("print(g())");
		module.AppendLine("print(k(7))");
		module.AppendLine("print(m(6))");
		RunAndCompare(python, "check.py", "check.py", module.ToString(), source);
	}

	/// <summary>
	/// Tests that JavaScript truncates an integer quotient whose dividend is a unary expression.
	/// </summary>
	[TestMethod]
	public void JavaScript_UnaryOperand_DividesAsInteger()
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
		module.AppendLine("console.log(f(7));");
		module.AppendLine("console.log(g());");
		module.AppendLine("console.log(k(7));");
		module.AppendLine("console.log(m(6));");
		RunAndCompare(node, "check.js", "check.js", module.ToString(), source);
	}

	/// <summary>
	/// Tests that C declares a local initialised from a unary expression with its operand's type.
	/// </summary>
	[TestMethod]
	public void C_UnaryInitialiser_DeclaresOperandType()
	{
		string source = new CGenerator().Generate(File());
		Assert.Contains("int b = (-a);", source, StringComparison.Ordinal, source);
		Assert.Contains("float x = (-1.5f);", source, StringComparison.Ordinal, source);
		Assert.Contains("int c = (~a);", source, StringComparison.Ordinal, source);
		Assert.DoesNotContain("void*", source, StringComparison.Ordinal, source);

		string? gcc = ToolchainHarness.FindOnPath("--version", "gcc", "cc");
		if (gcc is null)
		{
			Assert.Inconclusive("No C compiler on the path, so the output was not compiled.");
			return;
		}

		string program = $$"""
			#include <stdio.h>
			{{source}}
			int main(void)
			{
			    printf("%d\n%g\n%d\n%d\n", f(7), g(), k(7), m(6));
			    return 0;
			}
			""";
		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			System.IO.File.WriteAllText(Path.Combine(directory, "unary.c"), program);
			(int exitCode, string output) = ToolchainHarness.Run(gcc, "-std=c11 -Werror=int-conversion -o unary unary.c", directory);
			Assert.AreEqual(0, exitCode, $"gcc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
			(exitCode, output) = ToolchainHarness.Run(Path.Combine(directory, "unary"), string.Empty, directory);
			Assert.AreEqual(0, exitCode, output);
			Assert.AreEqual(Expected, output.Trim().ReplaceLineEndings("\n"), source);
		});
	}

	/// <summary>
	/// Tests that Go keeps <c>float32</c> for a local initialised from <c>-(1.5f)</c>.
	/// </summary>
	[TestMethod]
	public void Go_NegatedFloatLiteral_KeepsFloat32()
	{
		string source = new GoGenerator().Generate(File());
		Assert.Contains("var x float32 = (-1.5)", source, StringComparison.Ordinal, source);

		string? go = ToolchainHarness.FindOnPath("version", "go");
		if (go is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so the output was not compiled.");
			return;
		}

		string program = source.Replace("package main", "package main\n\nimport \"fmt\"", StringComparison.Ordinal)
			+ "\nfunc main() {\n\tfmt.Println(f(7))\n\tfmt.Println(g())\n\tfmt.Println(k(7))\n\tfmt.Println(m(6))\n}\n";
		RunAndCompare(go, "run unary.go", "unary.go", program, source);
	}
}
