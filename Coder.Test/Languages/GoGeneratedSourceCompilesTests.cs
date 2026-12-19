// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Test.Languages;

using ktsu.Coder.Ast;
using ktsu.Coder.Languages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Compiles what <see cref="GoGenerator"/> writes, with a real Go toolchain, and checks that it is
/// already what <c>gofmt</c> would write.
/// </summary>
/// <remarks>
/// Go refuses things the other two only grumble about, and each of them is invisible in the text: an
/// import nothing uses and a local nothing reads are errors rather than warnings, a method declared
/// twice under one name is an error, and a <c>const</c> holding anything the compiler cannot
/// evaluate is an error. A test that pinned the spelling would pass on all four.
/// <para>
/// The formatting check is the one no other generator here can have, and it is worth more than it
/// looks. Go has a single formatter that everybody runs, so "what <c>gofmt</c> would write" is not a
/// style this generator picked but the only spelling the file has — and a generated file that fails
/// it produces a diff the first time anybody opens it. Asserting it also pins the two rules
/// <c>gofmt</c> has that nothing else here does: the tab, and the columns of a struct's fields and a
/// constant block lining up.
/// </para>
/// <para>
/// The driver is a second file in the same package, written the way a person would write one, and it
/// uses every declaration the generated file makes — so a declaration that compiles on its own but
/// cannot be used fails here rather than passing quietly. It is what proves the two mappings that
/// are only claims otherwise: that <c>Circle</c> satisfies <c>Shape</c> without saying so, which is
/// the whole of what a Go interface is, and that an embedded <c>Point</c> answers <c>Sum</c>, which
/// is the whole of what Go has in place of inheritance. The first of those is now asserted in the
/// generated file itself — <c>var _ Shape = (*Circle)(nil)</c>, which the compiler checks — so a
/// declaration saying <c>Circle</c> implements <c>Shape</c> is a claim this test can break rather
/// than a comment it cannot.
/// </para>
/// <para>
/// The test is inconclusive rather than failing where no toolchain is on the path, which is the
/// honest result: nothing was checked.
/// </para>
/// </remarks>
[TestClass]
public class GoGeneratedSourceCompilesTests
{
	/// <summary>
	/// The module the generated file is compiled as.
	/// </summary>
	/// <remarks>
	/// Go compiles a module rather than a file, and a directory without one of these is not a module
	/// however much Go source is in it. Nothing is required, so nothing is fetched.
	/// </remarks>
	private const string Module = """
		module exemplar

		go 1.21

		""";

	/// <summary>
	/// The consumer of the generated package, written the way a person would write one.
	/// </summary>
	private const string Driver = """
		package exemplar

		// Circle satisfies Shape by having the methods, and says so nowhere — which is the one thing
		// Go's interfaces do that no other target here does at all.
		func (self *Circle) draw(scale float64) { _ = scale }

		func (self Circle) area() float64 { return self.radius }

		func use() int {
			built := NewPoint(1, 2)
			zeroed := PointZero()
			first := ORIGINS[0]
			var shape Shape = &Circle{}
			var named Origin = built

			built.Shift(1)
			shape.draw(2.0)

			circle := Circle{Point: built, radius: 1.0}
			circle.Close()

			// Boxed was written down rather than written, so nothing about it is spelled over a
			// parameter: it is held as the most general thing there is and read back as one.
			boxed := BoxedHold(3)

			// circle.Sum is Point's, reached through the embedded field rather than inherited.
			return built.Sum() + zeroed.y + first.x + named.x + circle.Sum() + built.Pick() +
				built.Add(zeroed).x + built.Negate().x + Corner.y +
				int(built.ToFloat64()) + int(shape.area()) + int(ColourGreen) + measure("a", []int{1}) +
				boxed.Held().(int)
		}

		""";

	/// <summary>
	/// Tests that a package holding every kind of declaration the generator writes compiles, that a
	/// second file in the package can use all of it, and that the generated file is already
	/// formatted.
	/// </summary>
	[TestMethod]
	public void GeneratedSource_CompilesAndIsFormatted()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "driver.go"), Driver);
			File.WriteAllText(
				Path.Combine(directory, "exemplar.go"),
				new GoGenerator().Generate(Exemplar()));

			(int exitCode, string output) = ToolchainHarness.Run("go", "build ./...", directory);
			Assert.AreEqual(0, exitCode, $"go rejected the generated source:{Environment.NewLine}{output}");

			// gofmt lists the files it would change, so the evidence of agreement is that it named
			// none. Only the generated file is offered: how the driver is written is nobody's claim.
			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l exemplar.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(
				string.Empty,
				differs.Trim(),
				"gofmt would rewrite the generated source, so it is not what a Go file looks like");
		});
	}

	/// <summary>
	/// Tests that a constant field keeps its value and that a constructor starts an initialised
	/// instance field at its value, by running the generated code rather than reading it.
	/// </summary>
	/// <remarks>
	/// Go placed a field by <see cref="FieldDeclaration.IsStatic"/> alone, so a constant became a
	/// struct member and its value went nowhere, and an instance field's initialiser was dropped from
	/// the constructor: both printed 0 (issue #111).
	/// </remarks>
	[TestMethod]
	public void ConstantAndInitialisedFields_KeepTheirValuesWhenRun()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("main");
		ClassDeclaration cfg = new("Cfg") { Kind = TypeDeclarationKind.Struct };
		cfg.Members.Add(new FieldDeclaration("Ratio", new TypeReference("double")) { IsConstant = true, InitialValue = Literal.DecimalValue(0.5) });
		cfg.Members.Add(new FieldDeclaration("Hits", new TypeReference("int")) { InitialValue = Literal.Number(5) });
		cfg.Members.Add(new FunctionDeclaration("Cfg") { Kind = FunctionKind.Constructor });
		file.Members.Add(cfg);

		const string driver = """
			package main

			import "fmt"

			func main() {
				built := NewCfg()
				fmt.Println(CfgRatio, built.Hits)
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "driver.go"), driver);
			File.WriteAllText(Path.Combine(directory, "cfg.go"), new GoGenerator().Generate(file));

			(int exitCode, string output) = ToolchainHarness.Run("go", "run .", directory);
			Assert.AreEqual(0, exitCode, $"go rejected the generated source:{Environment.NewLine}{output}");
			Assert.AreEqual("0.5 5", output.Trim());

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l cfg.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), "gofmt would rewrite the generated source.");
		});
	}

	/// <summary>
	/// Tests that an interface taken by reference or by pointer is passed as the interface itself,
	/// and that a call through it reaches the implementation when run.
	/// </summary>
	/// <remarks>
	/// The method set of a pointer to an interface is empty, so <c>s *Shape</c> made <c>s.Area()</c>
	/// an error, and no implementer converts to one either (issue #298).
	/// </remarks>
	[TestMethod]
	public void InterfaceParameters_AreCalledThroughWhenRun()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = CompiledExemplar.Measured();
		file.Members.Add(CompiledExemplar.Measures("measurePointer", "Shape*"));

		const string driver = """
			package main

			import "fmt"

			func main() {
				square := Square{side: 2}
				fmt.Println(measure(square), measureMutable(square), measurePointer(square))
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "driver.go"), driver);
			File.WriteAllText(Path.Combine(directory, "measured.go"), new GoGenerator().Generate(file));

			(int exitCode, string output) = ToolchainHarness.Run("go", "run .", directory);
			Assert.AreEqual(0, exitCode, $"go rejected the generated source:{Environment.NewLine}{output}");
			Assert.AreEqual("4 4 4", output.Trim());

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l measured.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), "gofmt would rewrite the generated source.");
		});
	}

	/// <summary>
	/// Tests that a negative-zero literal keeps its sign in a returned value, a typed local and a
	/// package-level constant, by running the generated code rather than reading it.
	/// </summary>
	/// <remarks>
	/// Go evaluates constant expressions exactly, and exact arithmetic has no negative zero, so the
	/// <c>-0.0</c> every other target writes is positive zero in Go: <c>1/negZero()</c> was
	/// <c>+Inf</c> (issue #286).
	/// </remarks>
	[TestMethod]
	public void NegativeZeroLiterals_KeepTheirSignWhenRun()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("main");
		ClassDeclaration zeros = new("Zeros") { Kind = TypeDeclarationKind.Struct };
		zeros.Members.Add(new FieldDeclaration("Double", new TypeReference("double")) { IsConstant = true, InitialValue = new LiteralExpression<double>(-0.0) });
		zeros.Members.Add(new FieldDeclaration("Single", new TypeReference("float")) { IsConstant = true, InitialValue = new LiteralExpression<float>(-0.0f) });
		file.Members.Add(zeros);

		FunctionDeclaration returned = new("returned") { ReturnType = new TypeReference("double") };
		returned.Body.Add(new ReturnStatement(new LiteralExpression<double>(-0.0)));
		file.Members.Add(returned);

		FunctionDeclaration local = new("local") { ReturnType = new TypeReference("float") };
		local.Body.Add(new VariableDeclaration("z", "float", new LiteralExpression<float>(-0.0f)));
		local.Body.Add(new ReturnStatement(new VariableReference("z")));
		file.Members.Add(local);

		const string driver = """
			package main

			import (
				"fmt"
				"math"
			)

			func main() {
				fmt.Println(
					math.Signbit(returned()),
					math.Signbit(float64(local())),
					math.Signbit(ZerosDouble),
					math.Signbit(float64(ZerosSingle)),
					1/returned())
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string generated = new GoGenerator().Generate(file);
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "driver.go"), driver);
			File.WriteAllText(Path.Combine(directory, "zeros.go"), generated);

			(int exitCode, string output) = ToolchainHarness.Run("go", "run .", directory);
			Assert.AreEqual(0, exitCode, $"go rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{generated}");
			Assert.AreEqual("true true true true -Inf", output.Trim(), generated);

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l zeros.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), "gofmt would rewrite the generated source.");
		});
	}

	[TestMethod]
	public void ConditionalExpressions_InferParameterTypesAndLowerNestedReturns()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("conditionals");
		FunctionDeclaration nested = new("choose") { ReturnType = new TypeReference("int") };
		nested.Parameters.Add(new Parameter("condition", "bool"));
		nested.Parameters.Add(new Parameter("inner", "bool"));
		nested.Parameters.Add(new Parameter("a", "int"));
		nested.Parameters.Add(new Parameter("b", "int"));
		nested.Parameters.Add(new Parameter("c", "int"));
		nested.Body.Add(new ReturnStatement(new ConditionalExpression(
			new VariableReference("condition"),
			new ConditionalExpression(new VariableReference("inner"), new VariableReference("a"), new VariableReference("b")),
			new VariableReference("c"))));
		file.Members.Add(nested);

		FunctionDeclaration operand = new("add") { ReturnType = new TypeReference("int") };
		operand.Parameters.Add(new Parameter("condition", "bool"));
		operand.Parameters.Add(new Parameter("a", "int"));
		operand.Parameters.Add(new Parameter("b", "int"));
		operand.Parameters.Add(new Parameter("d", "int"));
		operand.Body.Add(new ReturnStatement(new BinaryExpression(
			new ConditionalExpression(new VariableReference("condition"), new VariableReference("a"), new VariableReference("b")),
			BinaryOperator.Add,
			new VariableReference("d"))));
		file.Members.Add(operand);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "conditionals.go"), new GoGenerator().Generate(file));
			(int exitCode, string output) = ToolchainHarness.Run("go", "build ./...", directory);
			Assert.AreEqual(0, exitCode, $"Go rejected the generated source:{Environment.NewLine}{output}");

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l conditionals.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), "gofmt would rewrite the generated source.");
		});
	}

	/// <summary>
	/// Tests that mixing an integer and a floating operand types the whole as the floating one, so
	/// the function literal a conditional argument becomes returns <c>float64</c>, and a local
	/// inferred from <c>1 + 0.5</c> is known to be one where a later conditional uses it (issue #152).
	/// </summary>
	[TestMethod]
	public void MixedIntegerAndFloatingOperands_PromoteToFloating()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("promotion");

		FunctionDeclaration half = new("half") { ReturnType = new TypeReference("double") };
		half.Parameters.Add(new Parameter("v", "double"));
		half.Body.Add(new ReturnStatement(new BinaryExpression(new VariableReference("v"), BinaryOperator.Divide, Literal.DecimalValue(2.0))));
		file.Members.Add(half);

		FunctionDeclaration argument = new("argument") { ReturnType = new TypeReference("double") };
		argument.Parameters.Add(new Parameter("ready", "bool"));
		CallExpression halfOfChoice = new("half");
		halfOfChoice.Arguments.Add(new ConditionalExpression(new VariableReference("ready"), Literal.Number(1), Literal.DecimalValue(2.5)));
		argument.Body.Add(new ReturnStatement(halfOfChoice));
		file.Members.Add(argument);

		FunctionDeclaration inferred = new("inferred") { ReturnType = new TypeReference("double") };
		inferred.Parameters.Add(new Parameter("ready", "bool"));
		inferred.Body.Add(new VariableDeclaration("x", initialValue: new BinaryExpression(Literal.Number(1), BinaryOperator.Add, Literal.DecimalValue(0.5))));
		CallExpression halfOfLocal = new("half");
		halfOfLocal.Arguments.Add(new ConditionalExpression(new VariableReference("ready"), new VariableReference("x"), Literal.Number(1)));
		inferred.Body.Add(new ReturnStatement(halfOfLocal));
		file.Members.Add(inferred);

		string source = new GoGenerator().Generate(file);
		Assert.Contains("func() float64 {", source, StringComparison.Ordinal);
		Assert.DoesNotContain("func() int {", source, StringComparison.Ordinal);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "promotion.go"), source);
			(int exitCode, string output) = ToolchainHarness.Run("go", "build ./...", directory);
			Assert.AreEqual(0, exitCode, $"Go rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l promotion.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), "gofmt would rewrite the generated source.");
		});
	}

	/// <summary>
	/// Tests that a conditional whose condition compares numbers of different widths widens the
	/// narrower one, as the same comparison outside a conditional does, so the output compiles and is
	/// still what <c>gofmt</c> writes (issue #395).
	/// </summary>
	[TestMethod]
	public void ConditionComparingMixedNumericWidths_Compiles()
	{
		SourceFile file = new("conditions");
		file.Members.Add(Size("size", "int", new VariableReference("limit"), "long"));
		file.Members.Add(Size("half", "int", Literal.DecimalValue(0.5), null));
		file.Members.Add(Size("single", "float", new VariableReference("limit"), "double"));

		string source = new GoGenerator().Generate(file);
		Assert.Contains("if int64(n) < limit {", source, StringComparison.Ordinal, source);
		Assert.Contains("if float64(n) < 0.5 {", source, StringComparison.Ordinal, source);
		Assert.Contains("if float64(n) < limit {", source, StringComparison.Ordinal, source);

		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "conditions.go"), source);
			(int exitCode, string output) = ToolchainHarness.Run("go", "build ./...", directory);
			Assert.AreEqual(0, exitCode, $"Go rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l conditions.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), $"gofmt would rewrite the generated source.{Environment.NewLine}{source}");
		});

		// string name(<type> n[, <limitType> limit]) => n < limit ? "small" : "large";
		static FunctionDeclaration Size(string name, string type, Expression limit, string? limitType)
		{
			FunctionDeclaration function = new(name) { ReturnType = new TypeReference("string") };
			function.Parameters.Add(new Parameter("n", type));
			if (limitType is not null)
			{
				function.Parameters.Add(new Parameter("limit", limitType));
			}

			function.Body.Add(new ReturnStatement(new ConditionalExpression(
				new BinaryExpression(new VariableReference("n"), BinaryOperator.LessThan, limit),
				new LiteralExpression<string>("small"),
				new LiteralExpression<string>("large"))));
			return function;
		}
	}

	/// <summary>
	/// Tests that a condition comparing against a struct literal compiles in every position a
	/// conditional is lowered to an <c>if</c>, and is still what <c>gofmt</c> writes.
	/// </summary>
	/// <remarks>
	/// Go reads <c>Pair{</c> in the header of an <c>if</c> as the start of the block, so the literal
	/// has to be parenthesised once the clause's own parentheses are left off (issue #105).
	/// </remarks>
	[TestMethod]
	public void ConditionComparingAgainstAStructLiteral_Compiles()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("literals");
		ClassDeclaration pair = new("Pair") { Kind = TypeDeclarationKind.Struct };
		pair.Members.Add(new VariableDeclaration("x", "int"));
		pair.Members.Add(new VariableDeclaration("y", "int"));
		file.Members.Add(pair);

		// The return the issue reproduced with, the struct on the right.
		FunctionDeclaration returned = new("returned") { ReturnType = new TypeReference("int") };
		returned.Parameters.Add(new Parameter("p", "Pair"));
		returned.Body.Add(new ReturnStatement(new ConditionalExpression(
			new BinaryExpression(new VariableReference("p"), BinaryOperator.Equal, PairLiteral()),
			new LiteralExpression<int>(1),
			new LiteralExpression<int>(0))));
		file.Members.Add(returned);

		// An assignment, the struct on the left and spelled with field names.
		FunctionDeclaration assigned = new("assigned") { ReturnType = new TypeReference("int") };
		assigned.Parameters.Add(new Parameter("p", "Pair"));
		assigned.Body.Add(new VariableDeclaration("r", "int", new LiteralExpression<int>(0)));
		ConstructionExpression named = new(new TypeReference("Pair"));
		named.Arguments.Add(new MemberInitialiser("x") { Value = new LiteralExpression<int>(1) });
		named.Arguments.Add(new MemberInitialiser("y") { Value = new LiteralExpression<int>(2) });
		assigned.Body.Add(new AssignmentStatement(
			new VariableReference("r"),
			new ConditionalExpression(
				new BinaryExpression(named, BinaryOperator.NotEqual, new VariableReference("p")),
				new LiteralExpression<int>(1),
				new LiteralExpression<int>(0))));
		assigned.Body.Add(new ReturnStatement(new VariableReference("r")));
		file.Members.Add(assigned);

		// Inside another expression, where the conditional becomes a function literal called in place.
		FunctionDeclaration nested = new("nested") { ReturnType = new TypeReference("int") };
		nested.Parameters.Add(new Parameter("p", "Pair"));
		nested.Body.Add(new ReturnStatement(new BinaryExpression(
			new ConditionalExpression(
				new BinaryExpression(new VariableReference("p"), BinaryOperator.Equal, PairLiteral()),
				new LiteralExpression<int>(1),
				new LiteralExpression<int>(0)),
			BinaryOperator.Add,
			new LiteralExpression<int>(1))));
		file.Members.Add(nested);

		string generated = new GoGenerator().Generate(file);
		Assert.Contains("p == (Pair{1, 2})", generated, StringComparison.Ordinal, generated);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "literals.go"), generated);
			(int exitCode, string output) = ToolchainHarness.Run("go", "build ./...", directory);
			Assert.AreEqual(0, exitCode, $"Go rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{generated}");

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l literals.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), "gofmt would rewrite the generated source.");
		});

		static ConstructionExpression PairLiteral()
		{
			ConstructionExpression literal = new(new TypeReference("Pair"));
			literal.Arguments.Add(new LiteralExpression<int>(1));
			literal.Arguments.Add(new LiteralExpression<int>(2));
			return literal;
		}
	}

	/// <summary>
	/// Tests that a struct literal which is the receiver of a call in an <c>if</c> condition is
	/// parenthesised, both where the call is an operand of a comparison and where it is the whole
	/// condition.
	/// </summary>
	/// <remarks>
	/// Go reads <c>Pair{</c> as the start of the block wherever it stands in the clause, and the
	/// receiver of a call is no exception (issue #185).
	/// </remarks>
	[TestMethod]
	public void ConditionCallingAMethodOnAStructLiteral_Compiles()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("receivers");
		ClassDeclaration pair = new("Pair") { Kind = TypeDeclarationKind.Struct };
		pair.Members.Add(new VariableDeclaration("x", "int"));
		pair.Members.Add(new VariableDeclaration("y", "int"));
		FunctionDeclaration len = new("Len") { ReturnType = new TypeReference("int"), IsReadOnly = true };
		len.Body.Add(new ReturnStatement(new LiteralExpression<int>(2)));
		pair.Members.Add(len);
		FunctionDeclaration ok = new("Ok") { ReturnType = new TypeReference("bool"), IsReadOnly = true };
		ok.Body.Add(new ReturnStatement(new LiteralExpression<bool>(true)));
		pair.Members.Add(ok);
		FunctionDeclaration self = new("Self") { ReturnType = new TypeReference("Pair"), IsReadOnly = true };
		self.Body.Add(new ReturnStatement(PairLiteral()));
		pair.Members.Add(self);
		file.Members.Add(pair);

		// The issue's reproduction: the call is an operand of a comparison.
		FunctionDeclaration compared = new("compared") { ReturnType = new TypeReference("int") };
		compared.Body.Add(new ReturnStatement(new ConditionalExpression(
			new BinaryExpression(
				new CallExpression("Len") { Receiver = PairLiteral() },
				BinaryOperator.GreaterThan,
				new LiteralExpression<int>(0)),
			new LiteralExpression<int>(1),
			new LiteralExpression<int>(2))));
		file.Members.Add(compared);

		// The call is the whole condition, and the literal is two receivers down.
		FunctionDeclaration whole = new("whole") { ReturnType = new TypeReference("int") };
		whole.Body.Add(new ReturnStatement(new ConditionalExpression(
			new CallExpression("Ok") { Receiver = new CallExpression("Self") { Receiver = PairLiteral() } },
			new LiteralExpression<int>(1),
			new LiteralExpression<int>(2))));
		file.Members.Add(whole);

		// The call is negated.
		FunctionDeclaration negated = new("negated") { ReturnType = new TypeReference("int") };
		negated.Body.Add(new ReturnStatement(new ConditionalExpression(
			new UnaryExpression(UnaryOperator.LogicalNot, new CallExpression("Ok") { Receiver = PairLiteral() }),
			new LiteralExpression<int>(1),
			new LiteralExpression<int>(2))));
		file.Members.Add(negated);

		string generated = new GoGenerator().Generate(file);
		Assert.Contains("if (Pair{1, 2}).Len() > 0 {", generated, StringComparison.Ordinal, generated);
		Assert.Contains("if (Pair{1, 2}).Self().Ok() {", generated, StringComparison.Ordinal, generated);
		Assert.Contains("if !(Pair{1, 2}).Ok() {", generated, StringComparison.Ordinal, generated);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "receivers.go"), generated);
			(int exitCode, string output) = ToolchainHarness.Run("go", "build ./...", directory);
			Assert.AreEqual(0, exitCode, $"Go rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{generated}");

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l receivers.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), "gofmt would rewrite the generated source.");
		});

		static ConstructionExpression PairLiteral()
		{
			ConstructionExpression literal = new(new TypeReference("Pair"));
			literal.Arguments.Add(new LiteralExpression<int>(1));
			literal.Arguments.Add(new LiteralExpression<int>(2));
			return literal;
		}
	}

	/// <summary>
	/// Tests that a generic method and a generic interface method compile, run and are formatted,
	/// and that a free generic function keeps its type parameters.
	/// </summary>
	/// <remarks>
	/// Go has no generic methods, so <c>func (self *Box) Get[V any](x V) int</c> was "method must have
	/// no type parameters", and an interface method was refused the same way. A method's parameters
	/// are now written down and typed <c>any</c>, as a generic type's are (issue #241).
	/// </remarks>
	[TestMethod]
	public void GenericMethods_CompileAndRun()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("main");

		ClassDeclaration getter = new("Getter") { Kind = TypeDeclarationKind.Interface };
		FunctionDeclaration required = new("Get") { ReturnType = "int", Visibility = Visibility.Public, IsAbstract = true };
		required.TypeParameters.Add(TypeParameter.Parse("V"));
		required.Parameters.Add(new Parameter("x", "V"));
		getter.Members.Add(required);
		file.Members.Add(getter);

		ClassDeclaration box = new("Box") { Kind = TypeDeclarationKind.Struct };
		box.Interfaces.Add(TypeReference.Parse("Getter"));
		box.Members.Add(new FieldDeclaration("n", "int"));
		FunctionDeclaration get = new("Get") { ReturnType = "int", Visibility = Visibility.Public };
		get.TypeParameters.Add(TypeParameter.Parse("V"));
		get.Parameters.Add(new Parameter("x", "V"));
		get.Body.Add(new ReturnStatement(new LiteralExpression<int>(1)));
		box.Members.Add(get);
		file.Members.Add(box);

		FunctionDeclaration identity = new("Id") { ReturnType = "V", Visibility = Visibility.Public };
		identity.TypeParameters.Add(TypeParameter.Parse("V"));
		identity.Parameters.Add(new Parameter("x", "V"));
		identity.Body.Add(new ReturnStatement(new VariableReference("x")));
		file.Members.Add(identity);

		string source = new GoGenerator().Generate(file);
		StringAssert.Contains(source, "func Id[V any](x V) V", StringComparison.Ordinal);

		const string driver = """
			package main

			import "fmt"

			func main() {
				var getter Getter = &Box{}
				fmt.Println(getter.Get("a"), Id(2))
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "driver.go"), driver);
			File.WriteAllText(Path.Combine(directory, "box.go"), source);

			(int exitCode, string output) = ToolchainHarness.Run("go", "run .", directory);
			Assert.AreEqual(0, exitCode, $"go rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
			Assert.AreEqual("1 2", output.Trim());

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l box.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), "gofmt would rewrite the generated source.");
		});
	}

	/// <summary>
	/// Tests that the arguments an entry point is handed are the ones the user typed, without the
	/// program's own path that Go puts first — which is what they are in every other target.
	/// </summary>
	[TestMethod]
	public void EntryPointArguments_LeaveOutTheProgramPath()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("counting");
		EntryPoint entryPoint = new() { AcceptsArguments = true, ReturnsExitCode = true };
		entryPoint.Body.Add(new ReturnStatement(new VariableReference("len(args)")));
		file.Members.Add(entryPoint);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string program = OperatingSystem.IsWindows() ? "counting.exe" : "counting";
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "counting.go"), new GoGenerator().Generate(file));

			(int built, string output) = ToolchainHarness.Run("go", $"build -o {program} .", directory);
			Assert.AreEqual(0, built, $"go rejected the generated source:{Environment.NewLine}{output}");

			(int counted, _) = ToolchainHarness.Run(Path.Combine(directory, program), "first second", directory);
			Assert.AreEqual(2, counted, "the entry point was not handed exactly the two arguments typed");
		});
	}

	/// <summary>
	/// Tests that an entry point may take its arguments and never read them, which Go would refuse
	/// as a local nothing reads if the generator bound them and said nothing more.
	/// </summary>
	[TestMethod]
	public void EntryPointIgnoringItsArguments_Compiles()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("ignoring");
		file.Members.Add(new EntryPoint { AcceptsArguments = true });

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "ignoring.go"), new GoGenerator().Generate(file));

			(int exitCode, string output) = ToolchainHarness.Run("go", "build ./...", directory);
			Assert.AreEqual(0, exitCode, $"go rejected the generated source:{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Builds a file holding one of everything the generator has a spelling for.
	/// </summary>
	/// <returns>The file to generate.</returns>
	private static SourceFile Exemplar()
	{
		SourceFile file = new("exemplar");
		file.HeaderComment.Add("Generated by Coder. Do not edit.");
		file.Imports.Add("unsafe");

		ClassDeclaration point = CompiledExemplar.Point();
		point.Members.Add(CompiledExemplar.Sum("Sum"));
		point.Members.Add(CompiledExemplar.Shift("Shift"));
		point.Members.Add(CompiledExemplar.Plus());
		point.Members.Add(CompiledExemplar.Negate());
		point.Members.Add(CompiledExemplar.Times());
		point.Members.Add(CompiledExemplar.ToDouble("float64(self.x)"));
		point.Members.Add(CompiledExemplar.Pick("Pick", "Shift"));

		ClassDeclaration circle = new("Circle") { BaseType = "Point" };
		circle.Documentation.Add("A shape with one radius.");

		// The assertion the generator writes for this is the point of declaring it: Circle satisfies
		// Shape by having the methods the driver supplies, and Go would otherwise have nothing in the
		// file that says so and nothing that fails when one of them is renamed.
		circle.Interfaces.Add(TypeReference.Parse("Shape"));
		circle.Members.Add(new VariableDeclaration("radius", "double"));
		circle.Members.Add(Released());

		file.Members.Add(CompiledExemplar.Colour());
		file.Members.Add(CompiledExemplar.Widths());
		file.Members.Add(point);
		file.Members.Add(CompiledExemplar.Shape());
		file.Members.Add(circle);
		file.Members.Add(DescribesPoint());
		file.Members.Add(CompiledExemplar.OriginAlias());
		file.Members.Add(CompiledExemplar.OriginTable());
		file.Members.Add(Corner());
		file.Members.Add(CompiledExemplar.Measure());
		file.Members.Add(Boxed());
		file.Members.Add(new CompileTimeAssertion
		{
			Condition = "unsafe.Sizeof(Point{}) == 2*unsafe.Sizeof(0)",
			Message = "Point must stay two ints",
		});

		return file;
	}

	/// <summary>
	/// Builds a type written over a parameter, which Go writes down rather than writes.
	/// </summary>
	/// <returns>The declaration.</returns>
	/// <remarks>
	/// The one shape no other case here has, and the one a compiler is needed for: a type parameter
	/// on a <see cref="ClassDeclaration"/> is written down — the decision <c>CLAUDE.md</c> states —
	/// so the file holds a <c>Boxed</c> that takes no parameters, and every place the declaration
	/// spelled one has to agree with that. A field typed <c>T</c>, a result typed <c>Boxed&lt;T&gt;</c>
	/// and a value built as one are the three positions that can disagree, and all three are here:
	/// a file naming a parameter the type never declared is <c>undefined: T</c>, and one subscripting
	/// a type that takes none is <c>Boxed is not a generic type</c>. Neither is visible in the text.
	/// </remarks>
	private static ClassDeclaration Boxed()
	{
		ClassDeclaration boxed = new("Boxed") { Kind = TypeDeclarationKind.Struct };
		boxed.Documentation.Add("Holds one of whatever it was given.");
		boxed.TypeParameters.Add(TypeParameter.Parse("T : Stringer"));
		boxed.Members.Add(new FieldDeclaration("held", "T"));

		ConstructionExpression built = new(TypeReference.Parse("Boxed<T>"));
		built.Arguments.Add(new MemberInitialiser("held", new VariableReference("value")));

		FunctionDeclaration hold = new("Hold")
		{
			ReturnType = TypeReference.Parse("Boxed<T>"),
			IsStatic = true,
		};
		hold.Parameters.Add(new Parameter("value", "T"));
		hold.Body.Add(new ReturnStatement(built));
		boxed.Members.Add(hold);

		FunctionDeclaration held = new("Held") { ReturnType = "T", IsReadOnly = true };
		held.Body.Add(new ReturnStatement(new VariableReference("self.held")));
		boxed.Members.Add(held);

		return boxed;
	}

	/// <summary>
	/// Builds a value constructed from a type and two plain arguments, which is the shape neither of
	/// the other two composite literals here has.
	/// </summary>
	/// <returns>The declaration.</returns>
	/// <remarks>
	/// This is here because it is the one construction Go cannot write as a call: a conversion takes
	/// one operand, so <c>Point(1, 2)</c> is <c>too many arguments in conversion to Point</c> rather
	/// than a longer conversion, and only a compiler says so. The table above lists its members by
	/// name and the assertion below constructs nothing at all, so without this the positional
	/// literal is the one shape nothing compiles.
	/// </remarks>
	private static FieldDeclaration Corner()
	{
		ConstructionExpression built = new(new TypeReference("Point"));
		built.Arguments.Add(new LiteralExpression<int>(1));
		built.Arguments.Add(new LiteralExpression<int>(2));

		FieldDeclaration corner = new()
		{
			Name = "Corner",
			Type = new TypeReference("Point"),
			InitialValue = built,
		};
		corner.Documentation.Add("The far corner, built from its members in order.");

		return corner;
	}

	/// <summary>
	/// Builds the destructor, which becomes the <c>Close</c> the caller has to call.
	/// </summary>
	/// <returns>The declaration.</returns>
	private static FunctionDeclaration Released()
	{
		FunctionDeclaration close = new("Circle") { Kind = FunctionKind.Destructor };
		close.Body.Add(new VariableDeclaration("going", "bool", new LiteralExpression<bool>(true))
		{
			IsTypeInferred = true,
		});
		close.Body.Add(new AssignmentStatement(
			new VariableReference("_"), new VariableReference("going"), AssignmentOperator.Assign));
		return close;
	}

	/// <summary>
	/// Builds the declaration that is for a type rather than of one, which Go cannot write.
	/// </summary>
	/// <returns>The declaration.</returns>
	private static ClassDeclaration DescribesPoint() =>
		new("Describe") { SpecialisationArguments = { new TypeReference("Point") } };

	/// <summary>
	/// Tests that a local nothing reads, and one that is only assigned to, compile, which Go refuses
	/// as "declared and not used" unless something reads them, and that the output is still what
	/// <c>gofmt</c> writes (#272).
	/// </summary>
	[TestMethod]
	public void UnreadLocals_Compile()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("locals");
		FunctionDeclaration unused = new("unused") { ReturnType = new TypeReference("int") };
		unused.Body.Add(new VariableDeclaration("t", "int", Literal.Number(3)));
		unused.Body.Add(new ReturnStatement(Literal.Number(1)));
		file.Members.Add(unused);

		FunctionDeclaration writeOnly = new("writeOnly") { ReturnType = new TypeReference("int") };
		writeOnly.Body.Add(new VariableDeclaration("w", initialValue: Literal.Number(1)) { IsTypeInferred = true });
		writeOnly.Body.Add(new AssignmentStatement(new VariableReference("w"), Literal.Number(2)));
		writeOnly.Body.Add(new VariableDeclaration("z", "int"));
		writeOnly.Body.Add(new ReturnStatement(Literal.Number(0)));
		file.Members.Add(writeOnly);

		FunctionDeclaration read = new("read") { ReturnType = new TypeReference("int") };
		read.Body.Add(new VariableDeclaration("r", "int", Literal.Number(4)));
		read.Body.Add(new ReturnStatement(new VariableReference("r")));
		file.Members.Add(read);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new GoGenerator().Generate(file);
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "locals.go"), source);
			(int exitCode, string output) = ToolchainHarness.Run("go", "build ./...", directory);
			Assert.AreEqual(0, exitCode, $"Go rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l locals.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), $"gofmt would rewrite the generated source.{Environment.NewLine}{source}");
		});
	}

	/// <summary>
	/// Tests that numbers of different widths meeting in an operator, an initialiser, an assignment,
	/// a return and a call argument compile, which Go only allows once the narrower is converted,
	/// and that the result is still what <c>gofmt</c> writes (issue #238).
	/// </summary>
	[TestMethod]
	public void MixedNumericWidths_Compile()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		string source = new GoGenerator().Generate(NumericWideningTests.Widening());

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "widening.go"), source);
			(int exitCode, string output) = ToolchainHarness.Run("go", "build ./...", directory);
			Assert.AreEqual(0, exitCode, $"Go rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-l widening.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), "gofmt would rewrite the generated source.");
		});
	}

	/// <summary>
	/// Tests that a struct whose fields have comments above them, and a constant block with a line of
	/// one column, are aligned the way <c>gofmt</c> aligns them.
	/// </summary>
	/// <remarks>
	/// <c>gofmt</c> lines up a column only within a run of lines with nothing between them: a comment
	/// on a line of its own ends the run, and so does a line with one column. The generator lined up
	/// the whole block, so the field above a documented one was padded to a width <c>gofmt</c> takes
	/// back out (issue #520).
	/// </remarks>
	[TestMethod]
	public void CommentedFieldsAndOneColumnConstants_AreAlignedAsGofmtAlignsThem()
	{
		if (ToolchainHarness.FindOnPath("version", "go") is null)
		{
			Assert.Inconclusive("No Go toolchain on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("main");
		ClassDeclaration box = new("Box") { Kind = TypeDeclarationKind.Struct, Visibility = Visibility.Public };
		box.Members.Add(new FieldDeclaration("a", new TypeReference("int")) { Visibility = Visibility.Private });
		FieldDeclaration documented = new("longername", new TypeReference("int")) { Visibility = Visibility.Private };
		documented.Documentation.Add("Doc.");
		box.Members.Add(documented);
		box.Members.Add(new FieldDeclaration("b", new TypeReference("int")) { Visibility = Visibility.Private });
		box.Members.Add(new FieldDeclaration("noted", new TypeReference("int")) { Visibility = Visibility.Private, InitialValue = Literal.Number(3) });
		box.Members.Add(new FieldDeclaration("c", new TypeReference("int")) { Visibility = Visibility.Private });
		FieldDeclaration annotated = new("annotatedfield", new TypeReference("int")) { Visibility = Visibility.Private };
		annotated.Annotations.Add(new Annotation("json"));
		box.Members.Add(annotated);
		box.Members.Add(new FieldDeclaration("d", new TypeReference("int")) { Visibility = Visibility.Private });
		file.Members.Add(box);

		EnumDeclaration level = new("Level") { Visibility = Visibility.Public };
		level.Members.Add(new EnumMember("A"));
		level.Members.Add(new EnumMember("B"));
		level.Members.Add(new EnumMember("LongerName") { Value = "7" });
		level.Members.Add(new EnumMember("C") { Value = "8" });
		file.Members.Add(level);

		const string driver = """
			package main

			import "fmt"

			func main() {
				box := Box{a: 1, longername: 2, b: 3, noted: 4, c: 5, annotatedfield: 6, d: 7}
				fmt.Println(box.a+box.longername+box.b+box.noted+box.c+box.annotatedfield+box.d, LevelB, LevelC)
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new GoGenerator().Generate(file);
			File.WriteAllText(Path.Combine(directory, "go.mod"), Module);
			File.WriteAllText(Path.Combine(directory, "driver.go"), driver);
			File.WriteAllText(Path.Combine(directory, "box.go"), source);

			(int exitCode, string output) = ToolchainHarness.Run("go", "run .", directory);
			Assert.AreEqual(0, exitCode, $"go rejected the generated source:{Environment.NewLine}{output}");
			Assert.AreEqual("28 1 8", output.Trim());

			(int formatted, string differs) = ToolchainHarness.Run("gofmt", "-d box.go", directory);
			Assert.AreEqual(0, formatted, $"gofmt did not run:{Environment.NewLine}{differs}");
			Assert.AreEqual(string.Empty, differs.Trim(), $"gofmt would rewrite the generated source.{Environment.NewLine}{source}");
		});
	}
}
