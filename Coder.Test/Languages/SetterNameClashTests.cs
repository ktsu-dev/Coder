// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Test.Languages;

using ktsu.Coder.Ast;
using ktsu.Coder.Languages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Tests that the setter a property is separated into keeps clear of a method the user declared
/// under the same name, in the targets that write both into one scope.
/// </summary>
/// <remarks>
/// A property <c>Level</c> beside a method <c>SetLevel(double)</c>, an overload taking another unit,
/// is ordinary C#. The setter's invented name was the method's name: Go wrote two
/// <c>Dial.SetLevel</c> methods, Rust two <c>set_level</c> (E0592), C two <c>Dial_set_level</c>.
/// Only the getter was checked for a clash, and its <c>get_</c> fallback was not checked again
/// (issue #519).
/// </remarks>
[TestClass]
public class SetterNameClashTests
{
	private static readonly string[] CCompilers = ["cc", "gcc", "clang"];

	private const string AllowedRustLints = "#![allow(unused_parens, dead_code, unused_variables, unused_mut, non_upper_case_globals)]";

	/// <summary>
	/// Tests that Go renames a setter beside a user method <c>SetLevel</c>, and that the package
	/// passes vet and runs with both reachable.
	/// </summary>
	[TestMethod]
	public void Go_RenamesASetterBesideAUserMethodOfItsNameAndRuns()
	{
		SourceFile file = Dial("SetLevel");
		file.Name = "main";
		string source = new GoGenerator().Generate(file);
		Assert.AreEqual(1, Occurrences(source, ") SetLevel("), source);
		StringAssert.Contains(source, ") SetLevel2(value int)", StringComparison.Ordinal);

		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		const string module = """
			module dial

			go 1.21

			""";

		const string driver = """
			package main

			import "fmt"

			func main() {
				d := &Dial{}
				d.SetLevel2(5)
				fmt.Println(d.Level())
				d.SetLevel(0.5)
				fmt.Println(d.Level())
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), module);
			File.WriteAllText(Path.Combine(directory, "driver.go"), driver);
			File.WriteAllText(Path.Combine(directory, "dial.go"), source);

			(int vetted, string vetOutput) = ToolchainHarness.Run("go", "vet .", directory);
			Assert.AreEqual(0, vetted, $"go vet rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{vetOutput}");

			(int exitCode, string output) = ToolchainHarness.Run("go", "run .", directory);
			Assert.AreEqual(0, exitCode, $"go rejected the generated source:{Environment.NewLine}{output}");
			Assert.AreEqual($"5{Environment.NewLine}1", output.Trim().ReplaceLineEndings(), source);
		});
	}

	/// <summary>
	/// Tests that Rust renames a setter beside a user method <c>set_level</c>, and that the crate
	/// compiles and runs with both reachable.
	/// </summary>
	[TestMethod]
	public void Rust_RenamesASetterBesideAUserMethodOfItsNameAndRuns()
	{
		string source = new RustGenerator().Generate(Dial("set_level"));
		Assert.AreEqual(1, Occurrences(source, "fn set_level("), source);
		StringAssert.Contains(source, "fn set_level2(", StringComparison.Ordinal);

		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		const string driver = """
			fn main() {
			    let mut d = Dial { level: 0 };
			    d.set_level2(5);
			    println!("{}", d.level());
			    d.set_level(0.5);
			    println!("{}", d.level());
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(
				Path.Combine(directory, "dial.rs"),
				$"{AllowedRustLints}{Environment.NewLine}{source}{Environment.NewLine}{driver}");

			(int exitCode, string output) = ToolchainHarness.Run("rustc", "--edition 2021 -o dial dial.rs", directory);
			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(int ran, string printed) = ToolchainHarness.Run(Path.Combine(directory, "dial"), string.Empty, directory);
			Assert.AreEqual(0, ran, printed);
			Assert.AreEqual($"5{Environment.NewLine}1", printed.Trim().ReplaceLineEndings(), source);
		});
	}

	/// <summary>
	/// Tests that C renames a setter beside a user method <c>set_level</c>, and that the header
	/// compiles as strict C with both reachable.
	/// </summary>
	[TestMethod]
	public void C_RenamesASetterBesideAUserMethodOfItsNameAndCompiles()
	{
		string source = new CGenerator().Generate(Dial("set_level", "self->level"));
		Assert.AreEqual(1, Occurrences(source, " Dial_set_level("), source);
		StringAssert.Contains(source, " Dial_set_level2(", StringComparison.Ordinal);

		string? compiler = ToolchainHarness.FindOnPath("--version", CCompilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C compiler on the path, so nothing was compiled.");
			return;
		}

		const string driver = """
			#include <stdio.h>
			#include "dial.h"

			int main(void)
			{
				Dial d = {0};
				Dial_set_level2(&d, 5);
				printf("%d\n", Dial_level(&d));
				Dial_set_level(&d, 0.5);
				printf("%d\n", Dial_level(&d));
				return 0;
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "dial.h"), source);
			File.WriteAllText(Path.Combine(directory, "driver.c"), driver);

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c11 -Wall -Wextra -pedantic-errors -Wno-unused-parameter driver.c -o dial",
				directory);
			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(int ran, string printed) = ToolchainHarness.Run(Path.Combine(directory, "dial"), string.Empty, directory);
			Assert.AreEqual(0, ran, printed);
			Assert.AreEqual($"5{Environment.NewLine}1", printed.Trim().ReplaceLineEndings(), source);
		});
	}

	/// <summary>
	/// Tests that a getter that already clashes is not given its <c>get_</c> fallback when the user
	/// declared a method of that name too.
	/// </summary>
	[TestMethod]
	public void Rust_RechecksTheGetterFallbackAgainstUserMethods()
	{
		SourceFile file = Dial(null);
		ClassDeclaration dial = (ClassDeclaration)file.Members[0];
		dial.Members.Add(UserMethod("level"));
		dial.Members.Add(UserMethod("get_level"));

		string source = new RustGenerator().Generate(file);

		Assert.AreEqual(1, Occurrences(source, "fn level("), source);
		Assert.AreEqual(1, Occurrences(source, "fn get_level("), source);
		StringAssert.Contains(source, "fn get_level2(&self) -> i32", StringComparison.Ordinal);
	}

	/// <summary>
	/// Tests that a setter with nothing of its name beside it keeps the name it always had.
	/// </summary>
	[TestMethod]
	public void ASetterWithNoClash_KeepsItsName()
	{
		SourceFile file = Dial(null);

		StringAssert.Contains(new GoGenerator().Generate(file), ") SetLevel(value int)", StringComparison.Ordinal);
		StringAssert.Contains(new RustGenerator().Generate(file), "fn set_level(&mut self, value: i32)", StringComparison.Ordinal);
		StringAssert.Contains(new CGenerator().Generate(file), " Dial_set_level(Dial* self, int value)", StringComparison.Ordinal);
	}

	/// <summary>
	/// The issue's reproduction: a private field <c>level</c>, a property <c>Level</c> over it, and
	/// optionally a user method taking a <c>double</c> under the name the setter would get.
	/// </summary>
	/// <param name="methodName">The user method's name, or null for none.</param>
	/// <param name="field">How the bodies spell the field through the instance, which C reaches
	/// through a pointer.</param>
	/// <returns>The file holding the type.</returns>
	private static SourceFile Dial(string? methodName, string field = "self.level")
	{
		ClassDeclaration dial = new("Dial");
		dial.Members.Add(new FieldDeclaration("level", "int") { Visibility = Visibility.Private });

		PropertyDeclaration property = new("Level", "int") { Visibility = Visibility.Public };
		property.GetterBody.Add(new ReturnStatement(new VariableReference(field)));
		property.SetterBody.Add(new AssignmentStatement(new VariableReference(field), new VariableReference("value")));
		dial.Members.Add(property);

		if (methodName is not null)
		{
			FunctionDeclaration method = new(methodName) { Visibility = Visibility.Public };
			method.Parameters.Add(new Parameter("percent", "double"));
			method.Body.Add(new AssignmentStatement(new VariableReference(field), new LiteralExpression<int>(1)));
			dial.Members.Add(method);
		}

		SourceFile file = new("dial");
		file.Members.Add(dial);
		return file;
	}

	/// <summary>
	/// A public method taking nothing and returning nothing.
	/// </summary>
	/// <param name="name">The method's name.</param>
	/// <returns>The method.</returns>
	private static FunctionDeclaration UserMethod(string name) => new(name) { Visibility = Visibility.Public };

	private static int Occurrences(string source, string text)
	{
		int count = 0;
		for (int index = source.IndexOf(text, StringComparison.Ordinal); index >= 0; index = source.IndexOf(text, index + text.Length, StringComparison.Ordinal))
		{
			count++;
		}

		return count;
	}
}
