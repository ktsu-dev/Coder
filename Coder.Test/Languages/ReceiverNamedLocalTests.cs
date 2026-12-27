// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Test.Languages;

using ktsu.Coder.Ast;
using ktsu.Coder.Languages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Compiles and runs what the Python, Go, Rust and C++ generators write for a parameter or local
/// named after the target's receiver: <c>self</c>, or <c>this</c> in C++ (#403). The name is
/// ordinary in the AST, so it has to be declared escaped, so as not to collide with the receiver the
/// generator inserts, and every reference to it has to use the escaped spelling rather than reach
/// the receiver. A reference to the receiver itself, in a body that declares no such name, is left as it was.
/// </summary>
/// <remarks>
/// The tests are inconclusive rather than failing where no compiler is on the path, which is the
/// honest result: nothing was checked.
/// </remarks>
[TestClass]
public class ReceiverNamedLocalTests
{
	private static readonly string[] CppCompilers = ["c++", "g++", "clang++"];

	private const string PythonDriver = """


		import sys

		holder = Holder()
		holder.seed = 7
		if holder.dot(5) != 10:
		    sys.exit(1)
		if holder.read() != 7:
		    sys.exit(2)
		if twice(4) != 8:
		    sys.exit(3)
		if thrice(2) != 6:
		    sys.exit(4)

		""";

	private const string GoModule = """
		module holder

		go 1.21

		""";

	private const string GoDriver = """
		package main

		import "os"

		func main() {
			holder := HolderMake()
			if holder.dot(5) != 10 {
				os.Exit(1)
			}
			if holder.read() != 7 {
				os.Exit(2)
			}
			if twice(4) != 8 {
				os.Exit(3)
			}
			if thrice(2) != 6 {
				os.Exit(4)
			}
		}

		""";

	private const string RustDriver = """

		fn main() {
		    let holder = Holder::make();
		    if holder.dot(5) != 10 { std::process::exit(1); }
		    if holder.read() != 7 { std::process::exit(2); }
		    if twice(4) != 8 { std::process::exit(3); }
		    if thrice(2) != 6 { std::process::exit(4); }
		}

		""";

	private const string CppDriver = """
		#include "holder.hpp"

		int main()
		{
			Holder holder = Holder::make();
			if (holder.dot(5) != 10) { return 1; }
			if (holder.read() != 7) { return 2; }
			if (twice(4) != 8) { return 3; }
			if (thrice(2) != 6) { return 4; }
			return 0;
		}

		""";

	/// <summary>
	/// Tests that Python declares a parameter named <c>self</c> as <c>self_</c> beside the receiver,
	/// and that its uses say so, while <c>self.seed</c> still reads the receiver.
	/// </summary>
	[TestMethod]
	public void Python_SelfNamedParameterIsEscapedWhereDeclaredAndUsed()
	{
		string source = new PythonGenerator().Generate(ReceiverNamed("self", "self.seed"));

		Assert.Contains("def dot(self, self_: int)", source, StringComparison.Ordinal, source);
		Assert.Contains("self_ * 2", source, StringComparison.Ordinal, source);
		Assert.Contains("self_ + self_", source, StringComparison.Ordinal, source);
		Assert.Contains("return self.seed", source, StringComparison.Ordinal, source);
	}

	/// <summary>
	/// Tests that Go declares a parameter named <c>self</c> as <c>self_</c> beside the receiver, and
	/// that its uses say so, while <c>self.seed</c> still reads the receiver.
	/// </summary>
	[TestMethod]
	public void Go_SelfNamedParameterIsEscapedWhereDeclaredAndUsed()
	{
		string source = new GoGenerator().Generate(ReceiverNamed("self", "self.seed"));

		Assert.Contains("dot(self_ int)", source, StringComparison.Ordinal, source);
		Assert.Contains("self_ * 2", source, StringComparison.Ordinal, source);
		Assert.Contains("self_ + self_", source, StringComparison.Ordinal, source);
		Assert.Contains("return self.seed", source, StringComparison.Ordinal, source);
	}

	/// <summary>
	/// Tests that Rust uses the escaped name it declares a <c>self</c> parameter or local with, rather
	/// than the receiver, while <c>self.seed</c> still reads the receiver.
	/// </summary>
	[TestMethod]
	public void Rust_SelfNamedParameterIsEscapedWhereUsed()
	{
		string source = new RustGenerator().Generate(ReceiverNamed("self", "self.seed"));

		Assert.Contains("self_ * 2", source, StringComparison.Ordinal, source);
		Assert.Contains("self_ + self_", source, StringComparison.Ordinal, source);
		Assert.DoesNotContain("self + self", source, StringComparison.Ordinal, source);
		Assert.Contains("self.seed", source, StringComparison.Ordinal, source);
	}

	/// <summary>
	/// Tests that C++ uses the escaped name it declares a <c>this</c> parameter or local with, rather
	/// than the receiver.
	/// </summary>
	[TestMethod]
	public void Cpp_ThisNamedParameterIsEscapedWhereUsed()
	{
		string source = new CppGenerator().Generate(ReceiverNamed("this", "seed"));

		Assert.Contains("this_ * 2", source, StringComparison.Ordinal, source);
		Assert.Contains("this_ + this_", source, StringComparison.Ordinal, source);
		Assert.DoesNotContain("this + this", source, StringComparison.Ordinal, source);
	}

	/// <summary>
	/// Tests that the Python output runs and each function reads the value it was given.
	/// </summary>
	[TestMethod]
	public void Python_SelfNamedParameterRuns()
	{
		string? python = ToolchainHarness.FindOnPath("--version", "python3", "python");
		if (python is null)
		{
			Assert.Inconclusive("No Python interpreter on the path, so nothing was run.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new PythonGenerator().Generate(ReceiverNamed("self", "self.seed")) + PythonDriver;
			File.WriteAllText(Path.Combine(directory, "holder.py"), source);

			(int ran, string output) = ToolchainHarness.Run(python, "holder.py", directory);
			Assert.AreEqual(0, ran, $"the generated module failed, or read the receiver for the parameter (driver check {ran}):{Environment.NewLine}{output}{Environment.NewLine}{source}");
		});
	}

	/// <summary>
	/// Tests that the Go output builds and runs and each function reads the value it was given.
	/// </summary>
	[TestMethod]
	public void Go_SelfNamedParameterBuildsAndRuns()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			SourceFile file = ReceiverNamed("self", "self.seed");
			file.Name = "main";
			string source = new GoGenerator().Generate(file);
			File.WriteAllText(Path.Combine(directory, "go.mod"), GoModule);
			File.WriteAllText(Path.Combine(directory, "driver.go"), GoDriver);
			File.WriteAllText(Path.Combine(directory, "holder.go"), source);

			(int vetted, string vetOutput) = ToolchainHarness.Run("go", "vet .", directory);
			Assert.AreEqual(0, vetted, $"go vet rejected the generated source:{Environment.NewLine}{vetOutput}{Environment.NewLine}{source}");

			(int ran, string output) = ToolchainHarness.Run("go", "run .", directory);
			Assert.AreEqual(0, ran, $"the generated source read the receiver for the parameter (driver check {ran}):{Environment.NewLine}{output}{Environment.NewLine}{source}");
		});
	}

	/// <summary>
	/// Tests that the Rust output compiles and runs and each function reads the value it was given.
	/// </summary>
	[TestMethod]
	public void Rust_SelfNamedParameterCompilesAndRuns()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string program = OperatingSystem.IsWindows() ? "holder.exe" : "holder";
			string source = new RustGenerator().Generate(ReceiverNamed("self", "self.seed")) + RustDriver;
			File.WriteAllText(Path.Combine(directory, "holder.rs"), source);

			(int built, string output) = ToolchainHarness.Run("rustc", $"--edition 2021 -o {program} holder.rs", directory);
			Assert.AreEqual(0, built, $"rustc rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");

			(int ran, _) = ToolchainHarness.Run(Path.Combine(directory, program), string.Empty, directory);
			Assert.AreEqual(0, ran, $"the generated source read the receiver for the parameter (driver check {ran}):{Environment.NewLine}{source}");
		});
	}

	/// <summary>
	/// Tests that the C++ output compiles and runs and each function reads the value it was given.
	/// </summary>
	[TestMethod]
	public void Cpp_ThisNamedParameterCompilesAndRuns()
	{
		string? compiler = ToolchainHarness.FindOnPath("--version", CppCompilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string program = OperatingSystem.IsWindows() ? "holder.exe" : "holder";
			string header = new CppGenerator().Generate(ReceiverNamed("this", "seed"));
			File.WriteAllText(Path.Combine(directory, "holder.hpp"), header);
			File.WriteAllText(Path.Combine(directory, "driver.cpp"), CppDriver);

			(int built, string output) = ToolchainHarness.Run(
				compiler,
				$"-std=c++20 -Wall -Wextra -pedantic -o {program} driver.cpp",
				directory);
			Assert.AreEqual(0, built, $"{compiler} rejected the generated header:{Environment.NewLine}{output}{Environment.NewLine}{header}");

			(int ran, _) = ToolchainHarness.Run(Path.Combine(directory, program), string.Empty, directory);
			Assert.AreEqual(0, ran, $"the generated header read the receiver for the parameter (driver check {ran}):{Environment.NewLine}{header}");
		});
	}

	/// <summary>
	/// Builds a struct whose method takes a parameter named after the receiver, a free function that
	/// does the same, a free function with a local of that name, and a method that reads a field
	/// through the receiver.
	/// </summary>
	/// <param name="name">The receiver's name in the target: <c>self</c>, or <c>this</c> for C++.</param>
	/// <param name="fieldThroughReceiver">How the target's AST reads the <c>seed</c> field of the receiver.</param>
	/// <returns>The file to generate.</returns>
	private static SourceFile ReceiverNamed(string name, string fieldThroughReceiver)
	{
		ClassDeclaration holder = new("Holder") { Kind = TypeDeclarationKind.Struct };
		holder.Members.Add(new VariableDeclaration("seed", "int"));

		ConstructionExpression built = new(new TypeReference("Holder"));
		built.Arguments.Add(new MemberInitialiser("seed", new LiteralExpression<int>(7)));
		FunctionDeclaration make = new("make") { ReturnType = "Holder", IsStatic = true };
		make.Body.Add(new ReturnStatement(built));
		holder.Members.Add(make);

		FunctionDeclaration dot = new("dot") { ReturnType = "int", IsReadOnly = true };
		dot.Parameters.Add(new Parameter(name, "int"));
		dot.Body.Add(new ReturnStatement(new BinaryExpression(new VariableReference(name), BinaryOperator.Multiply, new LiteralExpression<int>(2))));
		holder.Members.Add(dot);

		FunctionDeclaration read = new("read") { ReturnType = "int", IsReadOnly = true };
		read.Body.Add(new ReturnStatement(new VariableReference(fieldThroughReceiver)));
		holder.Members.Add(read);

		FunctionDeclaration twice = new("twice") { ReturnType = "int" };
		twice.Parameters.Add(new Parameter(name, "int"));
		twice.Body.Add(new ReturnStatement(new BinaryExpression(new VariableReference(name), BinaryOperator.Add, new VariableReference(name))));

		FunctionDeclaration thrice = new("thrice") { ReturnType = "int" };
		thrice.Parameters.Add(new Parameter("value", "int"));
		thrice.Body.Add(new VariableDeclaration(name, "int", new BinaryExpression(new VariableReference("value"), BinaryOperator.Multiply, new LiteralExpression<int>(3))));
		thrice.Body.Add(new ReturnStatement(new VariableReference(name)));

		SourceFile file = new("holder");
		file.Members.Add(holder);
		file.Members.Add(twice);
		file.Members.Add(thrice);
		return file;
	}
}
