// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Test.Languages;

using ktsu.Coder.Ast;
using ktsu.Coder.Languages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Compiles what <see cref="CppGenerator"/> writes, with a real C++ compiler.
/// </summary>
/// <remarks>
/// C, Rust and Go were each given a compile test because their rules are not visible in the text.
/// C++ was not, and the gap had a cost: an array-typed parameter came out as <c>int[] steps</c> in
/// every release until this test existed. Every pinned spelling around it passed, because a spelling
/// can be pinned and still be one a compiler refuses.
/// <para>
/// Where an array's brackets go is exactly that kind of rule. C++ has one position for them — after
/// the name being declared — and no position at all in the places that spell a type without a name,
/// so the same <see cref="TypeReference"/> is written two ways depending on where it stands. Only a
/// compiler can say whether the generator picked the right one each time.
/// </para>
/// <para>
/// The test is inconclusive rather than failing where no compiler is on the path, which is the
/// honest result: nothing was checked.
/// </para>
/// </remarks>
[TestClass]
public class CppGeneratedSourceCompilesTests
{
	/// <summary>
	/// The compilers to look for, in the order a C++ project would.
	/// </summary>
	private static readonly string[] Compilers = ["c++", "g++", "clang++"];

	/// <summary>
	/// The consumer of the generated header, which calls each declaration so that a declaration that
	/// compiles but cannot be used fails here rather than passing quietly.
	/// </summary>
	private const string Driver = """
		#include "arrays.h"

		int main()
		{
			int steps[3] = { 1, 2, 3 };
			return (Table::sum(steps, 3) + STRIDES[1]) * 0;
		}

		""";

	/// <summary>
	/// Tests that the two positions an unbounded array may stand in compile.
	/// </summary>
	/// <remarks>
	/// A parameter, and a namespace-scope constant table whose initialiser supplies the bound — which
	/// is the pair <see cref="TypeReference.IsArray"/> exists for, an array with no bound having
	/// nowhere else to stand: a data member and a local both need a bound C++ can see, and
	/// <c>IsArray</c> deliberately carries none.
	/// <para>
	/// Both are declarators, so both take the brackets after the name. The function's return type is
	/// the position with no name to put them after, and the generator has to leave them off there
	/// rather than write a type C++ cannot form.
	/// </para>
	/// </remarks>
	[TestMethod]
	public void AnArrayDeclarationCompilesWhereverAnUnboundedOneMayStand()
	{
		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(
				Path.Combine(directory, "arrays.h"),
				new CppGenerator().Generate(ArrayExemplar()));
			File.WriteAllText(Path.Combine(directory, "driver.cpp"), Driver);

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -pedantic -c driver.cpp -o driver.o",
				directory);

			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated header:{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that a static property with a getter compiles and answers from the class.
	/// </summary>
	/// <remarks>
	/// A getter is lowered to a <c>const</c> member function, and a static member function cannot be
	/// <c>const</c>, so <c>static int limit() const</c> was rejected (issue #180).
	/// </remarks>
	[TestMethod]
	public void AStaticPropertyGetterCompiles()
	{
		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		ClassDeclaration counter = new("Counter");
		counter.Members.Add(new PropertyDeclaration("Limit", "int")
		{
			IsStatic = true,
			GetterBody = { new ReturnStatement(new LiteralExpression<int>(10)) },
		});
		SourceFile file = new("counter");
		file.Members.Add(counter);

		string header = new CppGenerator().Generate(file);
		Assert.Contains("static int limit()", header, StringComparison.Ordinal, header);
		Assert.DoesNotContain("limit() const", header, StringComparison.Ordinal, header);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "counter.h"), header);
			File.WriteAllText(
				Path.Combine(directory, "driver.cpp"),
				$"#include \"counter.h\"{Environment.NewLine}{Environment.NewLine}int main() {{ return Counter::limit() == 10 ? 0 : 1; }}{Environment.NewLine}");

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -pedantic -Werror -c driver.cpp -o driver.o",
				directory);

			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated header:{Environment.NewLine}{output}{Environment.NewLine}{header}");
		});
	}

	/// <summary>
	/// Tests that a void function marked pure or must-use compiles under <c>-Werror</c>, and that a
	/// function returning a value keeps <c>[[nodiscard]]</c>.
	/// </summary>
	/// <remarks>
	/// <c>[[nodiscard]]</c> on a <c>void</c> function is a warning in g++ and clang rather than a
	/// promise, so a project building the output with <c>-Werror</c> failed (issue #404).
	/// </remarks>
	[TestMethod]
	public void AVoidPureOrMustUseFunctionCompilesWithoutNodiscard()
	{
		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		ClassDeclaration counter = new("Counter");
		counter.Members.Add(new FunctionDeclaration("Reset") { MustUseResult = true });
		counter.Members.Add(new FunctionDeclaration("Touch") { IsPure = true, IsStatic = true });
		counter.Members.Add(new FunctionDeclaration("Limit")
		{
			ReturnType = "int",
			IsPure = true,
			IsStatic = true,
			Body = { new ReturnStatement(new LiteralExpression<int>(10)) },
		});
		SourceFile file = new("counter");
		file.Members.Add(counter);

		string header = new CppGenerator().Generate(file);
		Assert.DoesNotContain("[[nodiscard]] void", header, StringComparison.Ordinal, header);
		Assert.Contains("[[nodiscard]] static int Limit()", header, StringComparison.Ordinal, header);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "counter.h"), header);
			File.WriteAllText(
				Path.Combine(directory, "driver.cpp"),
				$"#include \"counter.h\"{Environment.NewLine}{Environment.NewLine}int main() {{ Counter c; c.Reset(); Counter::Touch(); return Counter::Limit() == 10 ? 0 : 1; }}{Environment.NewLine}");

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -pedantic -Werror -c driver.cpp -o driver.o",
				directory);

			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated header:{Environment.NewLine}{output}{Environment.NewLine}{header}");
		});
	}

	/// <summary>
	/// Tests that a property with bodies over a same-named backing field compiles, and a driver can
	/// call both accessors.
	/// </summary>
	/// <remarks>
	/// Field <c>count</c> and property <c>Count</c> is the ordinary C# shape, and the getter's
	/// snake-case name was <c>count()</c>, which C++ refuses beside the field <c>count</c> (issue #140).
	/// </remarks>
	[TestMethod]
	public void APropertyOverASameNamedBackingFieldCompiles()
	{
		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("counter");
		file.Members.Add(CounterOverBackingField());
		string header = new CppGenerator().Generate(file);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "counter.h"), header);
			File.WriteAllText(
				Path.Combine(directory, "driver.cpp"),
				$"#include \"counter.h\"{Environment.NewLine}{Environment.NewLine}int main() {{ Counter c; c.set_count(3); return c.get_count() == 3 ? 0 : 1; }}{Environment.NewLine}");

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -pedantic -Werror -c driver.cpp -o driver.o",
				directory);

			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated header:{Environment.NewLine}{output}{Environment.NewLine}{header}");
		});
	}

	/// <summary>
	/// A class holding a private field <c>count</c> and a public property <c>Count</c> whose
	/// accessors read and write it.
	/// </summary>
	/// <returns>The class.</returns>
	internal static ClassDeclaration CounterOverBackingField()
	{
		ClassDeclaration counter = new("Counter");
		counter.Members.Add(new FieldDeclaration("count", new TypeReference("int"))
		{
			Visibility = Visibility.Private,
			InitialValue = new LiteralExpression<int>(0),
		});

		PropertyDeclaration property = new("Count", new TypeReference("int"))
		{
			Visibility = Visibility.Public,
			HasSetter = true,
		};
		property.GetterBody.Add(new ReturnStatement(new VariableReference("count")));
		property.SetterBody.Add(new AssignmentStatement(new VariableReference("count"), new VariableReference("value")));
		counter.Members.Add(property);
		return counter;
	}

	/// <summary>
	/// Tests that a class's mutable static fields compile, with and without an initialiser.
	/// </summary>
	/// <remarks>
	/// ISO C++ forbids an in-class initialiser on a non-const static data member, and the generator
	/// writes one on every field — the value it was given, or <c>{}</c> when it was given none. Only
	/// <c>inline static</c> lets both stand inside the class.
	/// </remarks>
	[TestMethod]
	public void AMutableStaticFieldCompilesInsideAClass()
	{
		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("statics") { IsHeader = true };
		ClassDeclaration config = new("Cfg") { Kind = TypeDeclarationKind.Struct };
		config.Members.Add(new FieldDeclaration("count", "int") { IsStatic = true, InitialValue = new LiteralExpression<int>(0) });
		config.Members.Add(new FieldDeclaration("limit", "int") { IsStatic = true });
		file.Members.Add(config);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "statics.h"), new CppGenerator().Generate(file));
			File.WriteAllText(
				Path.Combine(directory, "driver.cpp"),
				"#include \"statics.h\"\n\nint main()\n{\n\tCfg::count = Cfg::limit + 1;\n\treturn Cfg::count * 0;\n}\n");

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -pedantic -c driver.cpp -o driver.o",
				directory);

			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated header:{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that a constant string longer than the small-string buffer compiles in each position a
	/// constant may stand.
	/// </summary>
	/// <remarks>
	/// <c>constexpr std::string</c> compiles only while the value fits libstdc++'s small-string buffer,
	/// so a short literal would pass whichever way the generator spelled it. The value here is longer
	/// than that buffer, which is what makes the spelling load-bearing.
	/// </remarks>
	[TestMethod]
	public void ALongConstantStringCompilesWhereverAConstantMayStand()
	{
		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		const string Long = "a string longer than fifteen chars";

		SourceFile file = new("strings") { IsHeader = true, Imports = { "<string>" } };
		file.Members.Add(new FieldDeclaration("GREETING", "string") { IsConstant = true, InitialValue = Literal.Text(Long) });

		ClassDeclaration holder = new("Names") { Kind = TypeDeclarationKind.Struct };
		holder.Members.Add(new FieldDeclaration("Name", "string") { IsStatic = true, IsConstant = true, InitialValue = Literal.Text(Long) });
		file.Members.Add(holder);

		ClassDeclaration labels = new("Labels");
		labels.Members.Add(new VariableDeclaration("Title", "string") { Visibility = Visibility.Public, IsConstant = true, InitialValue = Literal.Text(Long) });
		file.Members.Add(labels);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "strings.h"), new CppGenerator().Generate(file));
			File.WriteAllText(
				Path.Combine(directory, "driver.cpp"),
				"#include \"strings.h\"\n\nint main()\n{\n\treturn static_cast<int>(GREETING.size() + Names::Name.size() + Labels::Title.size()) * 0;\n}\n");

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -pedantic -c driver.cpp -o driver.o",
				directory);

			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated header:{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that a call on a reference parameter, on a pointer parameter, and on another call's
	/// result compile and run (#170).
	/// </summary>
	/// <remarks>
	/// The pointer was reached with a dot, which C++ refuses: a member call through one is an arrow.
	/// </remarks>
	[TestMethod]
	public void CallsOnAReferenceAPointerAndACallResult_CompileAndRun()
	{
		string header = new CppGenerator().Generate(ReceiverExemplar.Build(method => method));

		Assert.Contains("return other->length();", header, StringComparison.Ordinal, header);
		Assert.Contains("return other.length();", header, StringComparison.Ordinal, header);

		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "receivers.h"), header);
			File.WriteAllText(
				Path.Combine(directory, "driver.cpp"),
				$"#include \"receivers.h\"{Environment.NewLine}{Environment.NewLine}int main() {{ Vec2 v{{}}; return static_cast<int>(through_reference(v) + through_pointer(&v) + chained(v)) - 3; }}{Environment.NewLine}");

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -pedantic -Werror driver.cpp -o driver",
				directory);

			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated header:{Environment.NewLine}{output}{Environment.NewLine}{header}");

			(exitCode, output) = ToolchainHarness.Run(Path.Combine(directory, "driver"), string.Empty, directory);

			Assert.AreEqual(0, exitCode, $"A call did not reach its method:{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that a local marked inferred but with no initialiser says the type it was given, which
	/// is all there is to infer from, and compiles and runs; and that <c>std::any</c> is left for a
	/// local with neither a type nor an initialiser (#407).
	/// </summary>
	[TestMethod]
	public void InferredLocalsWithoutAnInitialiser_CompileAndRun()
	{
		FunctionDeclaration next = new("next") { ReturnType = "int" };
		next.Body.Add(new VariableDeclaration("x", "int") { IsTypeInferred = true });
		next.Body.Add(new VariableDeclaration("started", "int", Literal.Number(2)) { IsTypeInferred = true });
		next.Body.Add(new AssignmentStatement(new VariableReference("x"), Literal.Number(5)));
		next.Body.Add(new ReturnStatement(new BinaryExpression(new VariableReference("x"), BinaryOperator.Add, new VariableReference("started"))));

		SourceFile file = new("locals") { IsHeader = true };
		file.Members.Add(next);
		string header = new CppGenerator().Generate(file);

		Assert.Contains("int x;", header, StringComparison.Ordinal, header);
		Assert.Contains("auto started = 2;", header, StringComparison.Ordinal, header);

		// Spelled only, not compiled: the header does not include <any> for it, which is its own gap.
		FunctionDeclaration untyped = new("untyped") { ReturnType = "void" };
		untyped.Body.Add(new VariableDeclaration("u") { IsTypeInferred = true });
		SourceFile fallback = new("fallback") { IsHeader = true };
		fallback.Members.Add(untyped);
		string fallbackHeader = new CppGenerator().Generate(fallback);
		Assert.Contains("std::any u;", fallbackHeader, StringComparison.Ordinal, fallbackHeader);

		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "locals.h"), header);
			File.WriteAllText(
				Path.Combine(directory, "driver.cpp"),
				$"#include \"locals.h\"{Environment.NewLine}{Environment.NewLine}int main() {{ return next() - 7; }}{Environment.NewLine}");

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -pedantic -Werror -Wno-unused-variable driver.cpp -o driver",
				directory);

			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated header:{Environment.NewLine}{output}{Environment.NewLine}{header}");

			(exitCode, output) = ToolchainHarness.Run(Path.Combine(directory, "driver"), string.Empty, directory);

			Assert.AreEqual(0, exitCode, $"next() did not return 7:{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Builds a header declaring an array in each position one with no bound may stand in.
	/// </summary>
	/// <returns>The file to generate.</returns>
	private static SourceFile ArrayExemplar()
	{
		SourceFile file = new("arrays") { IsHeader = true };
		file.HeaderComment.Add("Generated by Coder. Do not edit.");

		// A constant table, which is what IsArray was added for. The initialiser is what gives the
		// bound C++ needs, which is why this is a position an unbounded array may stand in at all.
		ConstructionExpression strides = new(type: null);
		strides.Arguments.Add(new LiteralExpression<int>(1));
		strides.Arguments.Add(new LiteralExpression<int>(2));

		FieldDeclaration table = new()
		{
			Name = "STRIDES",
			Type = new TypeReference("int") { IsArray = true, IsReadOnly = true },
			IsConstant = true,
			InitialValue = strides,
		};
		table.Documentation.Add("How far each step goes.");
		file.Members.Add(table);

		// The free function taking the array, declared before what calls it.
		file.Members.Add(Walk("walk_impl"));
		file.Members.Add(CompiledExemplar.Widths());

		ClassDeclaration holder = new("Table") { Kind = TypeDeclarationKind.Struct };
		holder.Documentation.Add("Something taking an array through a member.");

		FunctionDeclaration sum = new("sum") { ReturnType = "int", IsStatic = true };
		sum.Parameters.Add(new Parameter("steps") { Type = new TypeReference("int") { IsArray = true } });
		sum.Parameters.Add(new Parameter("count", "int"));
		sum.Body.Add(new ReturnStatement(
			new CallExpression("walk_impl")
			{
				Arguments = { new VariableReference("steps"), new VariableReference("count") },
			}));
		holder.Members.Add(sum);

		file.Members.Add(holder);

		return file;
	}

	/// <summary>
	/// Builds a function taking an array by parameter and reading through it.
	/// </summary>
	/// <param name="name">What to call it.</param>
	/// <returns>The declaration.</returns>
	/// <remarks>
	/// The body subscripts the parameter, so the parameter's spelling is load-bearing rather than
	/// merely present: a signature nobody reads through would compile with the brackets anywhere.
	/// </remarks>
	private static FunctionDeclaration Walk(string name)
	{
		FunctionDeclaration walk = new(name) { ReturnType = "int", IsStatic = true };
		walk.Parameters.Add(new Parameter("steps") { Type = new TypeReference("int") { IsArray = true } });
		walk.Parameters.Add(new Parameter("count", "int"));
		walk.Body.Add(new ReturnStatement(
			new BinaryExpression(
				new VariableReference("steps[0]"),
				BinaryOperator.Add,
				new VariableReference("count"))));

		return walk;
	}

	/// <summary>
	/// Tests that a constant whose type is already const says const once and compiles, wherever a
	/// constant may stand (#415).
	/// </summary>
	/// <remarks>
	/// <c>const const T</c> is a hard error in C++ (duplicate 'const'), under any flags.
	/// </remarks>
	[TestMethod]
	public void ConstantsWhoseTypeIsAlreadyConst_SayConstOnce()
	{
		SourceFile file = new("constants") { IsHeader = true, Imports = { "<string>" } };
		file.Members.Add(new FieldDeclaration("GREETING", "const string") { IsConstant = true, InitialValue = Literal.Text("hi") });

		ClassDeclaration holder = new("Names") { Kind = TypeDeclarationKind.Struct };
		holder.Members.Add(new FieldDeclaration("Name", "const string") { IsStatic = true, IsConstant = true, InitialValue = Literal.Text("hi") });
		file.Members.Add(holder);

		ClassDeclaration labels = new("Labels");
		labels.Members.Add(new VariableDeclaration("Title", "const string") { Visibility = Visibility.Public, IsConstant = true, InitialValue = Literal.Text("hi") });
		file.Members.Add(labels);

		FunctionDeclaration measure = new("measure") { ReturnType = "int" };
		measure.Body.Add(new VariableDeclaration("n", "const int", Literal.Number(1)) { IsConstant = true });
		measure.Body.Add(new VariableDeclaration("p", "const char*", Literal.Text("x")) { IsConstant = true });
		measure.Body.Add(new ReturnStatement(new VariableReference("n")));
		file.Members.Add(measure);

		string header = new CppGenerator().Generate(file);

		Assert.DoesNotContain("const const", header, StringComparison.Ordinal, header);
		Assert.Contains("const int n = 1;", header, StringComparison.Ordinal, header);
		Assert.Contains("const char* const p = \"x\";", header, StringComparison.Ordinal, header);

		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "constants.h"), header);
			File.WriteAllText(
				Path.Combine(directory, "driver.cpp"),
				"#include \"constants.h\"\n\nint main()\n{\n\treturn static_cast<int>(GREETING.size() + Names::Name.size() + Labels::Title.size() + measure()) * 0;\n}\n");

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -Wno-unused-variable -pedantic -c driver.cpp -o driver.o",
				directory);

			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated constants:{Environment.NewLine}{output}{Environment.NewLine}{header}");
		});
	}

	/// <summary>
	/// Tests that an array-typed instance field compiles inside a type, with and without an
	/// initialiser and with a member after it (issue #410).
	/// </summary>
	/// <remarks>
	/// A data member's brackets need a bound C++ can see, and <see cref="TypeReference.IsArray"/>
	/// carries none, so <c>int items[] = { 3 };</c> is an "initializer for flexible array member"
	/// error in every case. The driver reads an element, so the field has to hold one.
	/// </remarks>
	[TestMethod]
	public void AnArrayInstanceFieldCompilesInsideAType()
	{
		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		string header = new CppGenerator().Generate(ArrayFieldExemplar());

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "bag.h"), header);
			File.WriteAllText(
				Path.Combine(directory, "driver.cpp"),
				"#include \"bag.h\"\n\nint main()\n{\n\tBag bag;\n\tbag.items[0] = bag.count;\n\treturn bag.items[0] * 0;\n}\n");

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -pedantic -c driver.cpp -o driver.o",
				directory);

			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated header:{Environment.NewLine}{output}{Environment.NewLine}{header}");
		});
	}

	/// <summary>
	/// Builds a header holding a type whose array fields are not static.
	/// </summary>
	/// <returns>The file to generate.</returns>
	internal static SourceFile ArrayFieldExemplar()
	{
		SourceFile file = new("bag") { IsHeader = true };

		ConstructionExpression three = new(type: null);
		three.Arguments.Add(new LiteralExpression<int>(3));

		ClassDeclaration bag = new("Bag") { Kind = TypeDeclarationKind.Struct };
		bag.Members.Add(new FieldDeclaration("items", new TypeReference("int") { IsArray = true }) { InitialValue = three });
		bag.Members.Add(new FieldDeclaration("spare", new TypeReference("int") { IsArray = true }));
		bag.Members.Add(new FieldDeclaration("count", "int"));
		bag.Members.Add(new FunctionDeclaration("Bag") { Kind = FunctionKind.Constructor, Visibility = Visibility.Public });
		file.Members.Add(bag);

		return file;
	}

	/// <summary>
	/// Tests that an inferred variable declared as a member of a type compiles, with the type it was
	/// declared with or else the one its initialiser establishes (#432).
	/// </summary>
	/// <remarks>
	/// A non-static data member cannot be declared <c>auto</c>, whatever its initialiser. The driver
	/// binds each member to a reference of its type, which only compiles where that type was said.
	/// </remarks>
	[TestMethod]
	public void AnInferredDataMemberCompiles()
	{
		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("counter") { IsHeader = true };
		file.Members.Add(CSharpGeneratedSourceCompilesTests.InferredMembers());
		string header = new CppGenerator().Generate(file);

		// The driver includes <string> ahead of the header: that a string member brings no include is #334.
		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "counter.h"), header);
			File.WriteAllText(
				Path.Combine(directory, "driver.cpp"),
				"#include <string>\n#include \"counter.h\"\n\nint main()\n{\n\tCounter counter;\n\tint& count = counter.count;\n\tdouble& ratio = counter.ratio;\n\tstd::string& label = counter.label;\n\treturn count + static_cast<int>(ratio) + static_cast<int>(label.size()) - 2;\n}\n");

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -pedantic -c driver.cpp -o driver.o",
				directory);

			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated header:{Environment.NewLine}{output}{Environment.NewLine}{header}");
		});
	}

	/// <summary>
	/// Tests that an inferred local initialised with a string literal is a <c>std::string</c>, so
	/// appending to it and returning it as one compile and run.
	/// </summary>
	/// <remarks>
	/// <c>auto s = "x";</c> deduces <c>const char*</c>, on which <c>s += "y"</c> does not compile,
	/// although everything else the generator writes treats the local as the AST's string (#496).
	/// </remarks>
	[TestMethod]
	public void AnInferredStringLocal_IsAStdStringWhenRun()
	{
		string? compiler = ToolchainHarness.FindOnPath("--version", Compilers);
		if (compiler is null)
		{
			Assert.Inconclusive("No C++ compiler on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("joined") { IsHeader = true, Imports = { "<string>" } };
		FunctionDeclaration f = new("f") { ReturnType = "string", IsStatic = true };
		f.Body.Add(new VariableDeclaration("s", null, Literal.Text("x")) { IsTypeInferred = true });
		f.Body.Add(new AssignmentStatement(new VariableReference("s"), Literal.Text("y"), AssignmentOperator.AddAssign));
		f.Body.Add(new ReturnStatement(new VariableReference("s")));
		file.Members.Add(f);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string header = new CppGenerator().Generate(file);
			File.WriteAllText(Path.Combine(directory, "joined.h"), header);
			File.WriteAllText(
				Path.Combine(directory, "driver.cpp"),
				"#include \"joined.h\"\n#include <cstdio>\n\nint main()\n{\n\tstd::puts(f().c_str());\n\treturn 0;\n}\n");

			(int exitCode, string output) = ToolchainHarness.Run(
				compiler,
				"-std=c++20 -Wall -Wextra -pedantic driver.cpp -o driver",
				directory);
			Assert.AreEqual(0, exitCode, $"{compiler} rejected the generated header:{Environment.NewLine}{header}{Environment.NewLine}{output}");

			(int ran, string printed) = ToolchainHarness.Run(Path.Combine(directory, "driver"), string.Empty, directory);
			Assert.AreEqual(0, ran, printed);
			Assert.AreEqual("xy", printed.Trim());
		});
	}
}
