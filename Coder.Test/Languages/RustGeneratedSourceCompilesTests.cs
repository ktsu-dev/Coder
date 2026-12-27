// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Test.Languages;

using ktsu.Coder.Ast;
using ktsu.Coder.Languages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Compiles what <see cref="RustGenerator"/> writes, with a real Rust compiler.
/// </summary>
/// <remarks>
/// The C generator earned a test like this because C's rules about linkage and constant expressions
/// are invisible in the text. Rust's reason is larger: a receiver that should have been
/// <c>&amp;mut self</c>, an associated item carrying a visibility it is not allowed, a trait
/// implementation missing the <c>Output</c> it has to name, a <c>const</c> that cannot be one —
/// each of those is a spelling a test can pin and a compiler rejects, and only one of them notices.
/// <para>
/// The exemplar is compiled as a library rather than run, because what is being checked is that the
/// declarations are well formed, not what they compute. The lint that fires on the output is allowed
/// by name at the top of the file rather than by silencing everything: parentheses come from the
/// AST carrying no operator precedence, which is a property of the AST rather than a mistake in this
/// generator.
/// </para>
/// <para>
/// The test is inconclusive rather than failing where no compiler is on the path, which is the
/// honest result: nothing was checked.
/// </para>
/// </remarks>
[TestClass]
public class RustGeneratedSourceCompilesTests
{
	/// <summary>
	/// Tests that a file holding one of everything the generator writes compiles.
	/// </summary>
	[TestMethod]
	public void GeneratedSource_Compiles()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			// The AST carries no operator precedence, so every binary expression is parenthesised and
			// Rust says so. The lints are named rather than blanket-silenced: each one is a property
			// of what an exemplar is — declarations nothing calls, holding values nothing reads.
			string source = new RustGenerator().Generate(Exemplar());
			string allowed = "#![allow(unused_parens, dead_code, unused_variables, unused_mut)]";

			File.WriteAllText(
				Path.Combine(directory, "exemplar.rs"),
				$"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o exemplar.rlib exemplar.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that an interface taken by reference is a trait object, and that a call through it
	/// reaches the implementation when run.
	/// </summary>
	/// <remarks>
	/// A bare trait where a type belongs is an error from the 2021 edition on, so <c>s: &amp;Shape</c>
	/// had to become <c>s: &amp;dyn Shape</c> (issue #298). The driver supplies the
	/// <c>impl Shape for Square</c> the generator does not write for a struct's interfaces.
	/// </remarks>
	[TestMethod]
	public void InterfaceParameters_AreCalledThroughWhenRun()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		string driver = """
			impl Shape for Square {
			    fn area(&self) -> i32 {
			        Square::area(self)
			    }
			}

			fn main() {
			    let mut square = Square { side: 2 };
			    let first = measure(&square);
			    println!("{} {}", first, measureMutable(&mut square));
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(CompiledExemplar.Measured());
			string allowed = "#![allow(dead_code, unused_variables, unused_mut, non_snake_case)]";

			File.WriteAllText(
				Path.Combine(directory, "measured.rs"),
				$"{allowed}{Environment.NewLine}{source}{Environment.NewLine}{driver}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--edition 2021 -o measured measured.rs",
				directory);
			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(int ran, string printed) = ToolchainHarness.Run(Path.Combine(directory, "measured"), string.Empty, directory);
			Assert.AreEqual(0, ran, printed);
			Assert.AreEqual("4 4", printed.Trim());
		});
	}

	/// <summary>
	/// Tests that a getter returning a <c>String</c> or struct field of <c>self</c> compiles and runs,
	/// through <c>&amp;self</c> and <c>&amp;mut self</c> alike, while a numeric field is still read bare.
	/// </summary>
	/// <remarks>
	/// A method borrows its receiver, so a by-value read of a field that is not <c>Copy</c> moved out of
	/// the borrow and rustc rejected it with E0507 (#495). Such a read is a clone, and the struct it
	/// copies derives <c>Clone</c> for it.
	/// </remarks>
	[TestMethod]
	public void GettersReturningOwnedFieldsOfSelf_CompileAndRun()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ClassDeclaration point = new("Point") { Kind = TypeDeclarationKind.Struct };
		point.Members.Add(new VariableDeclaration("x", "int"));

		ClassDeclaration user = new("User") { Kind = TypeDeclarationKind.Struct };
		user.Members.Add(new VariableDeclaration("name", "str"));
		user.Members.Add(new VariableDeclaration("home", "Point"));
		user.Members.Add(new VariableDeclaration("tag", "string"));
		user.Members.Add(new VariableDeclaration("age", "int"));

		FunctionDeclaration getName = new("get_name") { ReturnType = "str", IsReadOnly = true };
		getName.Body.Add(new ReturnStatement(new VariableReference("self.name")));
		user.Members.Add(getName);

		FunctionDeclaration getHome = new("get_home") { ReturnType = "Point", IsReadOnly = true };
		getHome.Body.Add(new ReturnStatement(new VariableReference("self.home")));
		user.Members.Add(getHome);

		FunctionDeclaration takeName = new("take_name") { ReturnType = "str" };
		takeName.Body.Add(new ReturnStatement(new VariableReference("self.name")));
		user.Members.Add(takeName);

		FunctionDeclaration takeHome = new("take_home") { ReturnType = "Point" };
		takeHome.Body.Add(new ReturnStatement(new VariableReference("self.home")));
		user.Members.Add(takeHome);

		FunctionDeclaration pick = new("pick") { ReturnType = "string", IsReadOnly = true };
		pick.Parameters.Add(new Parameter("c", "bool"));
		pick.Body.Add(new ReturnStatement(new ConditionalExpression(
			new VariableReference("c"), Literal.Text("a"), new VariableReference("self.tag"))));
		user.Members.Add(pick);

		FunctionDeclaration getAge = new("get_age") { ReturnType = "int", IsReadOnly = true };
		getAge.Body.Add(new ReturnStatement(new VariableReference("self.age")));
		user.Members.Add(getAge);

		SourceFile file = new("getters");
		file.Members.Add(point);
		file.Members.Add(user);

		string driver = """
			fn main() {
			    let mut u = User { name: String::from("ann"), home: Point { x: 3 }, tag: String::from("t"), age: 4 };
			    let first = u.get_name();
			    let taken = u.take_name();
			    let home = u.get_home().x + u.take_home().x;
			    println!("{} {} {} {} {} {}", first, taken, home, u.pick(true), u.pick(false), u.get_age());
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);
			string allowed = "#![allow(unused_parens, dead_code)]";

			Assert.Contains("return self.age;", source, StringComparison.Ordinal, source);

			File.WriteAllText(
				Path.Combine(directory, "getters.rs"),
				$"{allowed}{Environment.NewLine}{source}{Environment.NewLine}{driver}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--edition 2021 -o getters getters.rs",
				directory);
			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(int ran, string printed) = ToolchainHarness.Run(Path.Combine(directory, "getters"), string.Empty, directory);
			Assert.AreEqual(0, ran, printed);
			Assert.AreEqual("ann ann 6 a t 4", printed.Trim());
		});
	}

	/// <summary>
	/// Tests that a string literal compiles where an owned <c>String</c> receives it: returned from
	/// a function answering <c>str</c> or <c>string</c>, and initialising a local declared as one.
	/// </summary>
	[TestMethod]
	public void StringLiteralsReceivedAsOwnedStrings_Compile()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		FunctionDeclaration greet = new("greet") { ReturnType = "str" };
		greet.Body.Add(new ReturnStatement(Literal.Text("hello")));

		FunctionDeclaration named = new("named") { ReturnType = "string" };
		named.Body.Add(new VariableDeclaration("name", "str", Literal.Text("x")));
		named.Body.Add(new VariableDeclaration("guessed", null, Literal.Text("y")) { IsTypeInferred = true });
		named.Body.Add(new ReturnStatement(new VariableReference("name")));

		SourceFile file = new("strings");
		file.Members.Add(greet);
		file.Members.Add(named);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);
			string allowed = "#![allow(dead_code, unused_variables, unused_mut)]";

			File.WriteAllText(
				Path.Combine(directory, "strings.rs"),
				$"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o strings.rlib strings.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that an entry point's locals are typed, so a join of two <c>String</c> locals is a
	/// <c>format!</c> and an <c>i32</c> local added to an <c>i64</c> one is widened, in a plain
	/// <c>main</c> and in the <c>run</c> an exit code is answered from (#338).
	/// </summary>
	/// <param name="returnsExitCode">Whether the entry point answers an exit code.</param>
	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	public void EntryPointLocals_AreTypedAndCompile(bool returnsExitCode)
	{
		EntryPoint entryPoint = new() { ReturnsExitCode = returnsExitCode };
		entryPoint.Body.Add(new VariableDeclaration("name", "string", Literal.Text("World")));
		entryPoint.Body.Add(new VariableDeclaration("bang", "string", Literal.Text("!")));
		entryPoint.Body.Add(new VariableDeclaration("greeting", "string", new BinaryExpression(new VariableReference("name"), BinaryOperator.Add, new VariableReference("bang"))));
		entryPoint.Body.Add(new VariableDeclaration("small", "int", Literal.Number(2)));
		entryPoint.Body.Add(new VariableDeclaration("big", "long", new LiteralExpression<long>(5000000000L)));
		entryPoint.Body.Add(new VariableDeclaration("sum", "long", new BinaryExpression(new VariableReference("big"), BinaryOperator.Add, new VariableReference("small"))));
		if (returnsExitCode)
		{
			entryPoint.Body.Add(new ReturnStatement(new ConditionalExpression(
				new BinaryExpression(
					new BinaryExpression(new VariableReference("greeting"), BinaryOperator.Equal, Literal.Text("World!")),
					BinaryOperator.LogicalAnd,
					new BinaryExpression(new VariableReference("sum"), BinaryOperator.Equal, new LiteralExpression<long>(5000000002L))),
				Literal.Number(0),
				Literal.Number(1))));
		}

		SourceFile file = new("program");
		file.Members.Add(entryPoint);
		string source = new RustGenerator().Generate(file);

		Assert.Contains("format!(\"{}{}\", name, bang)", source, StringComparison.Ordinal, source);
		Assert.Contains("(big + (small as i64))", source, StringComparison.Ordinal, source);

		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string allowed = "#![allow(dead_code, unused_variables, unused_mut, unused_parens)]";
			File.WriteAllText(Path.Combine(directory, "program.rs"), $"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run("rustc", "--edition 2021 -o program program.rs", directory);
			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(exitCode, output) = ToolchainHarness.Run(Path.Combine(directory, "program"), string.Empty, directory);
			Assert.AreEqual(0, exitCode, $"the program did not compute World! and 5000000002:{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that a local marked inferred but with no initialiser is annotated with the type it was
	/// given, which is all there is to infer from, and compiles and runs; and that
	/// <c>Box&lt;dyn Any&gt;</c> is left for a local with neither a type nor an initialiser (#407).
	/// </summary>
	[TestMethod]
	public void InferredLocalsWithoutAnInitialiser_CompileAndRun()
	{
		FunctionDeclaration next = new("next") { ReturnType = "int", Visibility = Visibility.Public };
		next.Body.Add(new VariableDeclaration("untyped") { IsTypeInferred = true });
		next.Body.Add(new VariableDeclaration("x", "int") { IsTypeInferred = true });
		next.Body.Add(new VariableDeclaration("started", "int", Literal.Number(2)) { IsTypeInferred = true });
		next.Body.Add(new AssignmentStatement(new VariableReference("x"), Literal.Number(5)));
		next.Body.Add(new ReturnStatement(new BinaryExpression(new VariableReference("x"), BinaryOperator.Add, new VariableReference("started"))));

		SourceFile file = new("locals");
		file.Members.Add(next);
		string source = new RustGenerator().Generate(file);

		Assert.Contains("let mut x: i32;", source, StringComparison.Ordinal, source);
		Assert.Contains("let mut untyped: Box<dyn std::any::Any>;", source, StringComparison.Ordinal, source);

		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string allowed = "#![allow(dead_code, unused_variables, unused_mut, unused_parens)]";
			string main = "fn main() { std::process::exit(next() - 7); }";

			File.WriteAllText(
				Path.Combine(directory, "locals.rs"),
				$"{allowed}{Environment.NewLine}{source}{Environment.NewLine}{main}{Environment.NewLine}");

			(int exitCode, string output) = ToolchainHarness.Run("rustc", "--edition 2021 -o locals locals.rs", directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(exitCode, output) = ToolchainHarness.Run(Path.Combine(directory, "locals"), string.Empty, directory);

			Assert.AreEqual(0, exitCode, $"next() did not return 7:{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that <c>&lt;</c> and <c>&gt;=</c> between two strings, and between a string and a literal
	/// on either side, compile and order by content: Rust compares a <c>String</c> with a
	/// <c>String</c> or a <c>&amp;str</c> with a <c>&amp;str</c>, but not one with the other (#372).
	/// </summary>
	[TestMethod]
	public void StringOrderingComparisons_CompileAndRun()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = StringOrderingFixture.Build();

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);
			string allowed = "#![allow(dead_code, unused_variables, unused_mut, unused_parens)]";
			string driver = """
				fn main() {
				    let checks = [
				        before(String::from("a"), String::from("b")),
				        !before(String::from("b"), String::from("a")),
				        atLeast(String::from("b"), String::from("a")),
				        early(String::from("a")),
				        !early(String::from("z")),
				        lateOrLater(String::from("m")),
				        literalFirst(String::from("z")),
				        !literalFirst(String::from("a")),
				    ];
				    std::process::exit(if checks.iter().all(|c| *c) { 0 } else { 1 });
				}
				""";

			File.WriteAllText(
				Path.Combine(directory, "ordering.rs"),
				$"{allowed}{Environment.NewLine}#![allow(non_snake_case)]{Environment.NewLine}{source}{Environment.NewLine}{driver}");

			(int exitCode, string output) = ToolchainHarness.Run("rustc", "--edition 2021 -o ordering ordering.rs", directory);
			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(int runExit, string runOutput) = ToolchainHarness.Run(Path.Combine(directory, "ordering"), string.Empty, directory);
			Assert.AreEqual(0, runExit, $"The generated comparisons ordered strings wrongly:{Environment.NewLine}{source}{Environment.NewLine}{runOutput}");
		});
	}

	/// <summary>
	/// Tests that a string literal compiles in every other place an owned <c>String</c> receives one:
	/// a constant, a constructor's initialiser, a struct literal's field, an assignment to a field,
	/// and both branches of a conditional answering one.
	/// </summary>
	/// <remarks>
	/// <c>String::from</c> is not a <c>const fn</c>, so a constant cannot be an owned <c>String</c>
	/// at all: it is a <c>&amp;'static str</c>, and a table of them a slice of those.
	/// </remarks>
	[TestMethod]
	public void StringLiteralsFillingStringFieldsAndConstants_Compile()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ClassDeclaration person = new("Person") { Kind = TypeDeclarationKind.Struct };
		person.Members.Add(new VariableDeclaration("name", "string"));
		person.Members.Add(new FieldDeclaration("nickname", "str") { InitialValue = Literal.Text("none") });
		person.Members.Add(new FieldDeclaration("DEFAULT", "string")
		{
			IsStatic = true,
			IsConstant = true,
			InitialValue = Literal.Text("d"),
		});

		FunctionDeclaration ctor = new("Person") { Kind = FunctionKind.Constructor };
		ctor.Initialisers.Add(new MemberInitialiser("name", Literal.Text("Anon")));
		person.Members.Add(ctor);

		ConstructionExpression built = new(new TypeReference("Person"));
		built.Arguments.Add(new MemberInitialiser("name", Literal.Text("x")));
		built.Arguments.Add(new MemberInitialiser("nickname", Literal.Text("y")));
		FunctionDeclaration make = new("make") { ReturnType = "Person", IsStatic = true };
		make.Body.Add(new ReturnStatement(built));
		person.Members.Add(make);

		FunctionDeclaration rename = new("rename");
		rename.Body.Add(new AssignmentStatement(new VariableReference("self.name"), Literal.Text("y")));
		person.Members.Add(rename);

		FunctionDeclaration pick = new("pick") { ReturnType = "string", IsStatic = true };
		pick.Parameters.Add(new Parameter("c", "bool"));
		pick.Body.Add(new ReturnStatement(new ConditionalExpression(new VariableReference("c"), Literal.Text("a"), Literal.Text("b"))));
		person.Members.Add(pick);

		// A struct built outside its own impl, so the field types come from the declaration rather
		// than from the type whose functions are being written.
		ConstructionExpression stranger = new(new TypeReference("Person"));
		stranger.Arguments.Add(new MemberInitialiser("name", Literal.Text("z")));
		stranger.Arguments.Add(new MemberInitialiser("nickname", Literal.Text("w")));
		FunctionDeclaration meet = new("meet") { ReturnType = "Person" };
		meet.Body.Add(new ReturnStatement(stranger));

		ConstructionExpression names = new();
		names.Arguments.Add(Literal.Text("a"));
		names.Arguments.Add(Literal.Text("b"));

		SourceFile file = new("owned_strings");
		file.Members.Add(person);
		file.Members.Add(meet);
		file.Members.Add(new FieldDeclaration("GREETING", "string") { IsStatic = true, IsConstant = true, InitialValue = Literal.Text("hi") });
		file.Members.Add(new FieldDeclaration("MOTTO", "str") { IsStatic = true, InitialValue = Literal.Text("go") });
		file.Members.Add(new FieldDeclaration("NAMES", new TypeReference("string") { IsArray = true })
		{
			IsStatic = true,
			IsConstant = true,
			InitialValue = names,
		});

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);
			string allowed = "#![allow(unused_parens, dead_code)]";

			File.WriteAllText(
				Path.Combine(directory, "owned_strings.rs"),
				$"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o owned_strings.rlib owned_strings.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that a string constant or static read where an owned <c>String</c> is expected compiles:
	/// returned, passed as an argument, given to a local, assigned and appended (#497).
	/// </summary>
	/// <remarks>
	/// The storage is a <c>&amp;'static str</c>, because <c>String::from</c> is not a <c>const fn</c>,
	/// so each of those reads has to be made into a <c>String</c> the way a literal is.
	/// </remarks>
	[TestMethod]
	public void StringConstantsReadAsOwnedStrings_Compile()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("constant_reads");
		file.Members.Add(new FieldDeclaration("GREETING", "string") { IsStatic = true, IsConstant = true, InitialValue = Literal.Text("hello") });
		file.Members.Add(new FieldDeclaration("LABEL", "str") { IsStatic = true, InitialValue = Literal.Text("label") });
		file.Members.Add(new VariableDeclaration("MOTTO", "string") { IsConstant = true, InitialValue = Literal.Text("go") });

		FunctionDeclaration greeting = new("greeting") { ReturnType = "string", IsStatic = true };
		greeting.Body.Add(new ReturnStatement(new VariableReference("GREETING")));
		file.Members.Add(greeting);

		FunctionDeclaration label = new("label") { ReturnType = "string", IsStatic = true };
		label.Body.Add(new ReturnStatement(new VariableReference("LABEL")));
		file.Members.Add(label);

		FunctionDeclaration shout = new("shout") { ReturnType = "string", IsStatic = true };
		shout.Parameters.Add(new Parameter("s", "string"));
		shout.Body.Add(new ReturnStatement(new VariableReference("s")));
		file.Members.Add(shout);

		FunctionDeclaration loud = new("loud") { ReturnType = "string", IsStatic = true };
		loud.Body.Add(new ReturnStatement(new CallExpression("shout") { Arguments = { new VariableReference("GREETING") } }));
		file.Members.Add(loud);

		FunctionDeclaration joined = new("joined") { ReturnType = "string", IsStatic = true };
		joined.Body.Add(new VariableDeclaration("text", "string") { InitialValue = new VariableReference("GREETING") });
		joined.Body.Add(new AssignmentStatement(new VariableReference("text"), new VariableReference("MOTTO")));
		joined.Body.Add(new AssignmentStatement(new VariableReference("text"), new VariableReference("LABEL")) { Operator = AssignmentOperator.AddAssign });
		joined.Body.Add(new ReturnStatement(new VariableReference("text")));
		file.Members.Add(joined);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);
			string allowed = "#![allow(unused_parens, dead_code)]";

			File.WriteAllText(
				Path.Combine(directory, "constant_reads.rs"),
				$"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o constant_reads.rlib constant_reads.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that bitwise complement and unary plus compile: Rust has neither <c>~</c> nor a unary
	/// <c>+</c>, so both have to be spelled its way.
	/// </summary>
	[TestMethod]
	public void UnaryOperatorsRustSpellsDifferently_Compile()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		FunctionDeclaration complement = new("complement") { ReturnType = "int" };
		complement.Parameters.Add(new Parameter("value", "int"));
		complement.Body.Add(new ReturnStatement(new UnaryExpression(UnaryOperator.BitwiseNot, new VariableReference("value"))));

		FunctionDeclaration identity = new("identity") { ReturnType = "int" };
		identity.Parameters.Add(new Parameter("value", "int"));
		identity.Body.Add(new ReturnStatement(new UnaryExpression(UnaryOperator.Plus, new VariableReference("value"))));

		FunctionDeclaration minusOne = new("minus_one") { ReturnType = "int" };
		minusOne.Body.Add(new ReturnStatement(new UnaryExpression(UnaryOperator.Plus, Literal.Number(-1))));

		SourceFile file = new("unary");
		file.Members.Add(complement);
		file.Members.Add(identity);
		file.Members.Add(minusOne);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);
			string allowed = "#![allow(unused_parens, dead_code)]";

			File.WriteAllText(
				Path.Combine(directory, "unary.rs"),
				$"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o unary.rlib unary.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that a parameter whose field the body assigns, and an operator's <c>self</c> or operand
	/// whose field its body assigns, are bound <c>mut</c> — which Rust asks for to assign through a
	/// field of a value just as it does to assign the whole of it.
	/// </summary>
	[TestMethod]
	public void AssigningAFieldOfAParameterOrSelf_BindsItMut()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ClassDeclaration point = new("Point") { Kind = TypeDeclarationKind.Struct };
		point.Members.Add(new VariableDeclaration("x", "int"));
		point.Members.Add(new VariableDeclaration("y", "int"));

		// self.x += rhs.x; rhs.y = 0; return self;
		FunctionDeclaration plus = new("+") { Kind = FunctionKind.Operator, ReturnType = "Point" };
		plus.Parameters.Add(new Parameter("rhs", "Point"));
		plus.Body.Add(new AssignmentStatement(
			new VariableReference("self.x"), new VariableReference("rhs.x"), AssignmentOperator.AddAssign));
		plus.Body.Add(new AssignmentStatement(new VariableReference("rhs.y"), Literal.Number(0)));
		plus.Body.Add(new ReturnStatement(new VariableReference("self")));
		point.Members.Add(plus);

		// p.x += 1; return p;
		FunctionDeclaration shifted = new("shifted") { ReturnType = "Point" };
		shifted.Parameters.Add(new Parameter("p", "Point"));
		shifted.Body.Add(new AssignmentStatement(
			new VariableReference("p.x"), Literal.Number(1), AssignmentOperator.AddAssign));
		shifted.Body.Add(new ReturnStatement(new VariableReference("p")));

		SourceFile file = new("fields");
		file.Members.Add(point);
		file.Members.Add(shifted);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);
			string allowed = "#![allow(unused_parens, unused_assignments, dead_code)]";

			Assert.Contains("fn add(mut self, mut rhs: Point)", source, StringComparison.Ordinal, source);
			Assert.Contains("mut p: Point", source, StringComparison.Ordinal, source);

			File.WriteAllText(
				Path.Combine(directory, "fields.rs"),
				$"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o fields.rlib fields.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that a by-value parameter, and an operator's <c>self</c>, that the body calls a mutating
	/// method on are bound <c>mut</c>, since the method borrows its receiver <c>&amp;mut</c> (#186).
	/// </summary>
	[TestMethod]
	public void CallingAMutatingMethodOnAParameterOrSelf_BindsItMut()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("calls");
		file.Members.Add(MutablePoint());

		// shift(p: Point) { p.bump(); }
		FunctionDeclaration shift = new("shift");
		shift.Parameters.Add(new Parameter("p", "Point"));
		shift.Body.Add(new ExpressionStatement(new CallExpression(new VariableReference("p"), "bump")));
		file.Members.Add(shift);

		// shifted(p: Point) -> int { return p.bumped(); }, where the call is nested in the return.
		FunctionDeclaration shifted = new("shifted") { ReturnType = "int" };
		shifted.Parameters.Add(new Parameter("p", "Point"));
		shifted.Body.Add(new ReturnStatement(new BinaryExpression(
			new CallExpression(new VariableReference("p"), "bumped"), BinaryOperator.Add, Literal.Number(1))));
		file.Members.Add(shifted);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);

			Assert.Contains("fn add(mut self, rhs: Point)", source, StringComparison.Ordinal, source);
			Assert.Contains("pub fn shift(mut p: Point)", source, StringComparison.Ordinal, source);
			Assert.Contains("pub fn shifted(mut p: Point)", source, StringComparison.Ordinal, source);

			File.WriteAllText(Path.Combine(directory, "calls.rs"), $"#![allow(unused_parens, dead_code)]{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o calls.rlib calls.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that a by-value parameter the body calls only read-only methods on is not bound
	/// <c>mut</c>, since a <c>mut</c> nothing needs is a warning in Rust (#186).
	/// </summary>
	[TestMethod]
	public void CallingOnlyReadOnlyMethodsOnAParameter_BindsNothingMut()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("reads");
		file.Members.Add(MutablePoint());

		// peek(p: Point) -> int { return p.get(); }
		FunctionDeclaration peek = new("peek") { ReturnType = "int" };
		peek.Parameters.Add(new Parameter("p", "Point"));
		peek.Body.Add(new ReturnStatement(new CallExpression(new VariableReference("p"), "get")));
		file.Members.Add(peek);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);

			Assert.Contains("pub fn peek(p: Point)", source, StringComparison.Ordinal, source);

			// unused_mut is denied, so a needless mut anywhere fails the build.
			File.WriteAllText(Path.Combine(directory, "reads.rs"), $"#![allow(unused_parens, dead_code)]{Environment.NewLine}#![deny(unused_mut)]{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o reads.rlib reads.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that a call on a reference parameter, on a pointer parameter, and on another call's
	/// result compile and run (#170).
	/// </summary>
	/// <remarks>
	/// A raw pointer has no methods of its own and is not dereferenced for a call the way a reference
	/// is, so <c>other.length()</c> on a <c>*const Vec2</c> did not compile.
	/// </remarks>
	[TestMethod]
	public void CallsOnAReferenceAPointerAndACallResult_CompileAndRun()
	{
		SourceFile file = ReceiverExemplar.Build(method => method);
		string source = new RustGenerator().Generate(file);

		Assert.Contains("return unsafe { (*other).length() };", source, StringComparison.Ordinal, source);

		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(
				Path.Combine(directory, "receivers.rs"),
				$"{source}{Environment.NewLine}fn main() {{ let v = Vec2 {{ x: 0.0 }}; std::process::exit((through_reference(&v) + through_pointer(&v) + chained(v)) as i32 - 3); }}{Environment.NewLine}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--edition 2021 -o receivers receivers.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(exitCode, output) = ToolchainHarness.Run(Path.Combine(directory, "receivers"), string.Empty, directory);

			Assert.AreEqual(0, exitCode, $"A call did not reach its method:{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// A struct with a mutating method, a read-only one, and an arithmetic operator that calls the
	/// mutating one on <c>self</c>.
	/// </summary>
	private static ClassDeclaration MutablePoint()
	{
		ClassDeclaration point = new("Point") { Kind = TypeDeclarationKind.Struct };
		point.Members.Add(new VariableDeclaration("x", "int"));

		// bump(&mut self) { self.x = 1; }
		FunctionDeclaration bump = new("bump");
		bump.Body.Add(new AssignmentStatement(new VariableReference("self.x"), Literal.Number(1)));
		point.Members.Add(bump);

		// bumped(&mut self) -> int { self.x = 2; return self.x; }
		FunctionDeclaration bumped = new("bumped") { ReturnType = "int" };
		bumped.Body.Add(new AssignmentStatement(new VariableReference("self.x"), Literal.Number(2)));
		bumped.Body.Add(new ReturnStatement(new VariableReference("self.x")));
		point.Members.Add(bumped);

		// get(&self) -> int { return self.x; }
		FunctionDeclaration get = new("get") { ReturnType = "int", IsReadOnly = true };
		get.Body.Add(new ReturnStatement(new VariableReference("self.x")));
		point.Members.Add(get);

		// self + rhs: self.bump(); return self;
		FunctionDeclaration plus = new("+") { Kind = FunctionKind.Operator, ReturnType = "Point" };
		plus.Parameters.Add(new Parameter("rhs", "Point"));
		plus.Body.Add(new ExpressionStatement(new CallExpression(new VariableReference("self"), "bump")));
		plus.Body.Add(new ReturnStatement(new VariableReference("self")));
		point.Members.Add(plus);

		return point;
	}

	/// <summary>
	/// Tests that an operator whose body assigns nothing still takes its operands as they are, since
	/// a <c>mut</c> nothing needs is a warning in Rust.
	/// </summary>
	[TestMethod]
	public void AnOperatorThatAssignsNothing_BindsNothingMut()
	{
		ClassDeclaration point = new("Point") { Kind = TypeDeclarationKind.Struct };
		point.Members.Add(new VariableDeclaration("x", "int"));
		point.Members.Add(CompiledExemplar.Plus());

		string source = new RustGenerator().Generate(point);

		Assert.Contains("fn add(self, rhs: Point)", source, StringComparison.Ordinal, source);
	}

	/// <summary>
	/// Tests that the arguments an entry point is handed are the ones the user typed, without the
	/// program's own path that <c>std::env::args</c> puts first — which is what they are in every
	/// other target.
	/// </summary>
	[TestMethod]
	public void EntryPointArguments_LeaveOutTheProgramPath()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		EntryPoint entryPoint = new() { AcceptsArguments = true, ReturnsExitCode = true };
		entryPoint.Body.Add(new ReturnStatement(new VariableReference("args.len() as i32")));

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string program = OperatingSystem.IsWindows() ? "counting.exe" : "counting";
			File.WriteAllText(Path.Combine(directory, "counting.rs"), new RustGenerator().Generate(entryPoint));

			(int built, string output) = ToolchainHarness.Run(
				"rustc",
				$"--edition 2021 -o {program} counting.rs",
				directory);
			Assert.AreEqual(0, built, $"rustc rejected the generated source:{Environment.NewLine}{output}");

			(int counted, _) = ToolchainHarness.Run(Path.Combine(directory, program), "first second", directory);
			Assert.AreEqual(2, counted, "the entry point was not handed exactly the two arguments typed");
		});
	}

	/// <summary>
	/// Tests that an enumeration's values can be compared, held in a record and read out of
	/// <c>&amp;self</c>, which each need a trait the enumeration has to derive (#255).
	/// </summary>
	[TestMethod]
	public void EnumValuesCompareCopyAndSitInARecord_Compile()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		// same(a, b) -> bool { return a == b; }
		FunctionDeclaration same = new("same") { ReturnType = "bool" };
		same.Parameters.Add(new Parameter("a", "Colour"));
		same.Parameters.Add(new Parameter("b", "Colour"));
		same.Body.Add(new ReturnStatement(
			new BinaryExpression(new VariableReference("a"), BinaryOperator.Equal, new VariableReference("b"))));

		// A record's derive needs every field to implement what it derives.
		ClassDeclaration paint = new("Paint") { Kind = TypeDeclarationKind.Struct, IsRecord = true };
		paint.Members.Add(new VariableDeclaration("colour", "Colour"));

		// colour(&self) -> Colour { return self.colour; }
		FunctionDeclaration colour = new("colour") { ReturnType = "Colour", IsReadOnly = true };
		colour.Body.Add(new ReturnStatement(new VariableReference("self.colour")));
		paint.Members.Add(colour);

		SourceFile file = new("enums");
		file.Members.Add(CompiledExemplar.Colour());
		file.Members.Add(same);
		file.Members.Add(paint);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);
			string allowed = "#![allow(unused_parens, dead_code)]";

			File.WriteAllText(
				Path.Combine(directory, "enums.rs"),
				$"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o enums.rlib enums.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that an enumeration member repeating an earlier member's value compiles and keeps that
	/// value, whether it names the member (<c>Default = Low</c>) or is the implicit successor of one
	/// that does (#388).
	/// </summary>
	/// <remarks>
	/// Rust gives every variant a unique discriminant, so an alias written as a variant was E0081.
	/// </remarks>
	[TestMethod]
	public void EnumMembersRepeatingAValue_CompileAndKeepIt()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		EnumDeclaration level = new("Level") { UnderlyingType = "int" };
		level.Members.Add(new EnumMember("Low"));
		level.Members.Add(new EnumMember("Mid"));
		level.Members.Add(new EnumMember("High"));
		level.Members.Add(new EnumMember("Default") { Value = "Low" });

		EnumDeclaration bits = new("Bits") { UnderlyingType = "int" };
		bits.Members.Add(new EnumMember("A") { Value = "0x10" });
		bits.Members.Add(new EnumMember("B"));
		bits.Members.Add(new EnumMember("C") { Value = "1 << 3" });
		bits.Members.Add(new EnumMember("D"));
		bits.Members.Add(new EnumMember("E") { Value = "A" });
		bits.Members.Add(new EnumMember("F"));
		bits.Members.Add(new EnumMember("G"));

		SourceFile file = new("aliases");
		file.Members.Add(level);
		file.Members.Add(bits);

		string source = new RustGenerator().Generate(file);
		const string checks = """
			const _: () = assert!(Level::Default as i32 == 0);
			const _: () = assert!(Level::High as i32 == 2);
			const _: () = assert!(Bits::B as i32 == 17);
			const _: () = assert!(Bits::D as i32 == 9);
			const _: () = assert!(Bits::E as i32 == 16);
			const _: () = assert!(Bits::F as i32 == 17);
			const _: () = assert!(Bits::G as i32 == 18);

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(
				Path.Combine(directory, "aliases.rs"),
				$"#![allow(unused_parens, dead_code)]{Environment.NewLine}{source}{Environment.NewLine}{checks}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o aliases.rlib aliases.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// A record holding a plain struct, and a record holding another record, both compile: the
	/// derive reaches every struct a record holds.
	/// </summary>
	[TestMethod]
	public void RecordsHoldingStructsAndRecords_Compile()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(RecordsHoldingTypes());
			string allowed = "#![allow(unused_parens, dead_code)]";

			File.WriteAllText(
				Path.Combine(directory, "records.rs"),
				$"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o records.rlib records.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Builds a record holding a plain struct through a list, and a record holding that record.
	/// </summary>
	/// <returns>The file to generate.</returns>
	internal static SourceFile RecordsHoldingTypes()
	{
		ClassDeclaration point = new("Point") { Kind = TypeDeclarationKind.Struct };
		point.Members.Add(new VariableDeclaration("x", "float"));
		point.Members.Add(new VariableDeclaration("y", "float"));

		ClassDeclaration path = new("Path") { Kind = TypeDeclarationKind.Struct, IsRecord = true };
		path.Members.Add(new VariableDeclaration("start", "Point"));
		path.Members.Add(new VariableDeclaration("points", "list<Point>"));

		ClassDeclaration route = new("Route") { Kind = TypeDeclarationKind.Struct, IsRecord = true };
		route.Members.Add(new VariableDeclaration("path", "Path"));
		route.Members.Add(new VariableDeclaration("colour", "Colour"));

		SourceFile file = new("records");
		file.Members.Add(CompiledExemplar.Colour());
		file.Members.Add(point);
		file.Members.Add(path);
		file.Members.Add(route);
		return file;
	}

	/// <summary>
	/// Builds a file holding one of everything the generator has a spelling for.
	/// </summary>
	/// <returns>The file to generate.</returns>
	private static SourceFile Exemplar()
	{
		SourceFile file = new("exemplar");
		file.HeaderComment.Add("Generated by Coder. Do not edit.");

		ClassDeclaration point = CompiledExemplar.Point();
		point.Members.Add(CompiledExemplar.Sum("sum"));
		point.Members.Add(CompiledExemplar.Shift("shift"));
		point.Members.Add(CompiledExemplar.Plus());
		point.Members.Add(CompiledExemplar.Negate());
		point.Members.Add(CompiledExemplar.Times());
		point.Members.Add(CompiledExemplar.ToDouble("value.x as f64"));
		point.Members.Add(CompiledExemplar.Pick("pick", "shift"));

		ClassDeclaration circle = new("Circle") { BaseType = "Point" };
		circle.Documentation.Add("A shape with one radius.");
		circle.Members.Add(new VariableDeclaration("radius", "double"));

		FunctionDeclaration drop = new("Circle") { Kind = FunctionKind.Destructor };
		drop.Body.Add(new VariableDeclaration("going", "bool", new LiteralExpression<bool>(true)));
		circle.Members.Add(drop);

		NamespaceDeclaration geometry = new("geo.shapes");
		geometry.Members.Add(CompiledExemplar.Colour());
		geometry.Members.Add(point);
		geometry.Members.Add(CompiledExemplar.Shape());
		geometry.Members.Add(circle);
		geometry.Members.Add(Describe());
		geometry.Members.Add(DescribesPoint());
		geometry.Members.Add(CompiledExemplar.Widths());
		geometry.Members.Add(CompiledExemplar.OriginAlias());
		geometry.Members.Add(CompiledExemplar.OriginTable());
		geometry.Members.Add(CompiledExemplar.Measure());
		geometry.Members.Add(Boxed());
		geometry.Members.Add(Clamp());
		geometry.Members.Add(new EnumDeclaration("Empty") { UnderlyingType = "int" });
		geometry.Members.Add(new CompileTimeAssertion
		{
			Condition = "std::mem::size_of::<i32>() == 4",
			Message = "an i32 is four bytes",
		});
		geometry.Members.Add(new CompileTimeAssertion
		{
			Condition = "std::mem::size_of::<u8>() == 1",
			Message = "size {N} fits, brace {} here",
		});
		geometry.Members.Add(new CompileTimeAssertion
		{
			Condition = "std::mem::size_of::<u16>() == 2",
			Message = "bell\u0007 {N}\nnext line",
		});

		file.Members.Add(geometry);
		return file;
	}

	/// <summary>
	/// A function whose body assigns to one of its parameters.
	/// </summary>
	/// <returns>The declaration.</returns>
	/// <remarks>
	/// Every other target lets a parameter be reassigned; Rust binds it immutably, and without a
	/// <c>mut</c> on the declaration the assignment is error E0384.
	/// </remarks>
	private static FunctionDeclaration Clamp()
	{
		FunctionDeclaration clamp = new("clamp") { ReturnType = "int" };
		clamp.Parameters.Add(new Parameter("value", "int"));
		clamp.Body.Add(new AssignmentStatement(new VariableReference("value"), new LiteralExpression<int>(0)));
		clamp.Body.Add(new ReturnStatement(new VariableReference("value")));
		return clamp;
	}

	/// <summary>
	/// A type written over one parameter, so its impl block has to carry the parameter too.
	/// </summary>
	/// <returns>The declaration.</returns>
	/// <remarks>
	/// The whole of what makes this worth compiling: a generic struct's inherent impl has to repeat
	/// the parameter and bound it — <c>impl&lt;T: Clone&gt; Boxed&lt;T&gt;</c> — and a generator
	/// that wrote <c>impl Boxed</c> beside a <c>struct Boxed&lt;T&gt;</c> would produce something
	/// that reads correctly and does not build. The bound is load-bearing rather than decoration:
	/// without it the body's call to <c>clone</c> does not resolve.
	/// </remarks>
	private static ClassDeclaration Boxed()
	{
		ClassDeclaration boxed = new("Boxed") { Kind = TypeDeclarationKind.Struct };
		boxed.Documentation.Add("Holds one of whatever it was given.");
		boxed.TypeParameters.Add(TypeParameter.Parse("T : Clone"));
		boxed.Members.Add(new FieldDeclaration("held", "T"));
		boxed.Members.Add(new FieldDeclaration("CAPACITY", "int")
		{
			IsStatic = true,
			IsConstant = true,
			InitialValue = new LiteralExpression<int>(8),
		});

		FunctionDeclaration copy = new("copy") { ReturnType = "T", IsReadOnly = true };
		copy.Body.Add(new ReturnStatement(
			new CallExpression(new VariableReference("self.held"), "clone")));
		boxed.Members.Add(copy);

		// Named through the type, which only compiles if the constant is an associated item of it
		// rather than a field of each instance.
		FunctionDeclaration capacity = new("capacity") { ReturnType = "int", IsReadOnly = true };
		capacity.Body.Add(new ReturnStatement(new VariableReference("Self::CAPACITY")));
		boxed.Members.Add(capacity);

		return boxed;
	}

	/// <summary>
	/// Builds a trait whose constant every implementation has to supply.
	/// </summary>
	/// <returns>The declaration.</returns>
	private static ClassDeclaration Describe()
	{
		ClassDeclaration describe = new("Describe") { Kind = TypeDeclarationKind.Interface };
		describe.Documentation.Add("What a type says about itself.");
		describe.Members.Add(new FieldDeclaration { Name = "NAME", Type = BorrowedString() });
		return describe;
	}

	/// <summary>
	/// Builds the declaration that is for a type rather than of one.
	/// </summary>
	/// <returns>The declaration.</returns>
	private static ClassDeclaration DescribesPoint()
	{
		ClassDeclaration specialisation = new("Describe")
		{
			SpecialisationArguments = { new TypeReference("Point") },
		};

		specialisation.Members.Add(new FieldDeclaration
		{
			Name = "NAME",
			Type = BorrowedString(),
			InitialValue = new LiteralExpression<string>("Point"),
		});

		return specialisation;
	}

	/// <summary>
	/// Tests that a module-level field a function assigns to is a <c>static mut</c> reached through
	/// <c>unsafe</c>, so the program compiles and the writes stick (#296).
	/// </summary>
	[TestMethod]
	public void ModuleFieldWrittenByAFunction_CompilesAndKeepsItsValue()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string program = OperatingSystem.IsWindows() ? "counter.exe" : "counter";
			string source = new RustGenerator().Generate(Counter());
			File.WriteAllText(Path.Combine(directory, "counter.rs"), source);

			(int built, string output) = ToolchainHarness.Run(
				"rustc",
				$"--edition 2021 -o {program} counter.rs",
				directory);
			Assert.AreEqual(0, built, $"rustc rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");

			(int counted, _) = ToolchainHarness.Run(Path.Combine(directory, program), string.Empty, directory);
			Assert.AreEqual(2, counted, source);
		});
	}

	/// <summary>
	/// Tests that string defaults containing <c>/*</c> and <c>*/</c> leave the default-value comment
	/// terminated, because Rust's block comments nest and an unterminated one is error E0758 (#384).
	/// </summary>
	[TestMethod]
	public void DefaultsContainingCommentDelimiters_Compile()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			FunctionDeclaration find = new("find") { ReturnType = "int" };
			find.Parameters.Add(new Parameter("pattern", "string") { IsOptional = true, DefaultValue = new LiteralExpression<string>("src/**/*.rs") });
			find.Parameters.Add(new Parameter("opener", "string") { IsOptional = true, DefaultValue = new LiteralExpression<string>("/*") });
			find.Parameters.Add(new Parameter("closer", "string") { IsOptional = true, DefaultValue = new LiteralExpression<string>("a */ b") });
			find.Body.Add(new ReturnStatement(new LiteralExpression<int>(1)));

			string source = new RustGenerator().Generate(find);
			string allowed = "#![allow(dead_code, unused_variables)]";
			File.WriteAllText(Path.Combine(directory, "find.rs"), $"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o find.rlib find.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");
		});
	}

	/// <summary>
	/// Tests that a trait requirement's parameter does not hide a same-named mutable static from a
	/// function written after it, so the function's assignment is still wrapped in <c>unsafe</c> and
	/// compiles (#397).
	/// </summary>
	[TestMethod]
	public void BodilessParameterNamedLikeAStatic_LeavesLaterAssignmentsUnsafe()
	{
		SourceFile file = new("counter");
		file.Members.Add(new FieldDeclaration("count", new TypeReference("int")) { InitialValue = Literal.Number(0) });

		ClassDeclaration counter = new("ICounter") { Kind = TypeDeclarationKind.Interface };
		FunctionDeclaration reset = new("Reset");
		reset.Parameters.Add(new Parameter("count", "int"));
		counter.Members.Add(reset);
		file.Members.Add(counter);

		FunctionDeclaration increment = new("increment");
		increment.Body.Add(new AssignmentStatement(new VariableReference("count"), Literal.Number(1), AssignmentOperator.AddAssign));
		file.Members.Add(increment);

		string source = new RustGenerator().Generate(file);
		StringAssert.Contains(source, "unsafe {", StringComparison.Ordinal, source);

		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string allowed = "#![allow(dead_code, non_snake_case)]";

			File.WriteAllText(
				Path.Combine(directory, "counter.rs"),
				$"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o counter.rlib counter.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");
		});
	}

	/// <summary>
	/// Gets a string the holder does not own, which is the one Rust asks for wherever it is only read.
	/// </summary>
	/// <returns>The type.</returns>
	private static TypeReference BorrowedString() =>
		new("str") { Indirection = TypeIndirection.Reference, IsReadOnly = true };

	/// <summary>
	/// Builds a file whose function assigns to a module-level field and returns it, and whose entry
	/// point calls it twice, exiting with what the second call returns (#296).
	/// </summary>
	/// <returns>The file to generate; run, it exits with 2.</returns>
	private static SourceFile Counter()
	{
		SourceFile file = new("counter");
		file.Members.Add(new FieldDeclaration("count", new TypeReference("int")) { InitialValue = Literal.Number(0) });

		FunctionDeclaration bump = new("bump") { ReturnType = new TypeReference("int") };
		bump.Body.Add(new AssignmentStatement(new VariableReference("count"), Literal.Number(1), AssignmentOperator.AddAssign));
		bump.Body.Add(new ReturnStatement(new VariableReference("count")));
		file.Members.Add(bump);

		EntryPoint main = new() { ReturnsExitCode = true };
		main.Body.Add(new ExpressionStatement(new CallExpression("bump")));
		main.Body.Add(new ReturnStatement(new CallExpression("bump")));
		file.Members.Add(main);
		return file;
	}

	/// <summary>
	/// Tests that numbers of different widths meeting in an operator, an initialiser, an assignment,
	/// a return and a call argument compile, which Rust only allows once the narrower is converted
	/// (issue #238).
	/// </summary>
	[TestMethod]
	public void MixedNumericWidths_Compile()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(NumericWideningTests.Widening());
			string allowed = "#![allow(unused_parens, dead_code, unused_variables, unused_mut, unused_assignments)]";

			File.WriteAllText(
				Path.Combine(directory, "widening.rs"),
				$"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o widening.rlib widening.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");
		});
	}

	/// <summary>
	/// Tests that a generic struct whose type parameters no field mentions compiles, built through a
	/// constructor and through a struct literal, and that a parameter a field does mention gets no
	/// marker (#387).
	/// </summary>
	[TestMethod]
	public void GenericStructsWithUnusedTypeParameters_CompileAndRun()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		// struct Holder<T> { count: int } with a static method and a constructor setting count.
		ClassDeclaration holder = new("Holder") { Kind = TypeDeclarationKind.Struct };
		holder.TypeParameters.Add(new TypeParameter("T"));
		holder.Members.Add(new FieldDeclaration("count", "int") { Visibility = Visibility.Public });
		FunctionDeclaration size = new("size") { ReturnType = "int", IsStatic = true };
		size.Body.Add(new ReturnStatement(Literal.Number(2)));
		holder.Members.Add(size);
		FunctionDeclaration ctor = new("Holder") { Kind = FunctionKind.Constructor };
		ctor.Parameters.Add(new Parameter("count", "int"));
		ctor.Initialisers.Add(new MemberInitialiser("count", new VariableReference("count")));
		holder.Members.Add(ctor);

		// struct Tagged<T, U> { id: int }, built with a struct literal outside its own impl.
		ClassDeclaration tagged = new("Tagged") { Kind = TypeDeclarationKind.Struct };
		tagged.TypeParameters.Add(new TypeParameter("T"));
		tagged.TypeParameters.Add(new TypeParameter("U"));
		tagged.Members.Add(new FieldDeclaration("id", "int") { Visibility = Visibility.Public });

		ConstructionExpression literal = new(new TypeReference("Tagged"));
		literal.Arguments.Add(new MemberInitialiser("id", Literal.Number(7)));
		FunctionDeclaration tag = new("tag")
		{
			ReturnType = new TypeReference("Tagged") { TypeArguments = { new TypeReference("int"), new TypeReference("bool") } },
		};
		tag.Body.Add(new ReturnStatement(literal));

		// struct Wrapper<T> { value: list<T> } mentions T, so it needs no marker.
		ClassDeclaration wrapper = new("Wrapper") { Kind = TypeDeclarationKind.Struct };
		wrapper.TypeParameters.Add(new TypeParameter("T"));
		wrapper.Members.Add(new FieldDeclaration("value", new TypeReference("list") { TypeArguments = { new TypeReference("T") } }) { Visibility = Visibility.Public });

		SourceFile file = new("phantom");
		file.Members.Add(holder);
		file.Members.Add(tagged);
		file.Members.Add(wrapper);
		file.Members.Add(tag);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);
			Assert.Contains("pub _phantom: std::marker::PhantomData<T>,", source, StringComparison.Ordinal, source);
			Assert.Contains("pub _phantom: std::marker::PhantomData<(T, U)>,", source, StringComparison.Ordinal, source);
			Assert.AreEqual(2, source.Split("pub _phantom:").Length - 1, source);

			const string Driver = """
				fn main() {
				    let h: Holder<String> = Holder::new(3);
				    let t = tag();
				    let w = Wrapper::<i32> { value: vec![1, 2] };
				    let total = h.count + Holder::<u8>::size() + t.id + w.value.len() as i32;
				    if total != 14 {
				        std::process::exit(1);
				    }
				}
				""";

			File.WriteAllText(
				Path.Combine(directory, "phantom.rs"),
				$"#![allow(unused_parens, dead_code)]{Environment.NewLine}{source}{Environment.NewLine}{Driver}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--edition 2021 -o phantom phantom.rs",
				directory);
			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(int ran, string printed) = ToolchainHarness.Run(Path.Combine(directory, "phantom"), string.Empty, directory);
			Assert.AreEqual(0, ran, $"The program computed the wrong total:{Environment.NewLine}{printed}");
		});
	}

	/// <summary>
	/// Tests that an abstract method of a struct is written down rather than declared without a body
	/// in an inherent <c>impl</c>, which rustc rejects, while a trait's abstract and bodiless methods
	/// are still requirements (#413).
	/// </summary>
	[TestMethod]
	public void AbstractMembers_CompileInStructsAndTraits()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ClassDeclaration shape = new("Shape") { Kind = TypeDeclarationKind.Class };
		shape.Members.Add(new FieldDeclaration("sides", new TypeReference("int")));
		shape.Members.Add(new FunctionDeclaration("Area") { ReturnType = "int", IsAbstract = true });

		ClassDeclaration measured = new("Measured") { Kind = TypeDeclarationKind.Interface };
		measured.Members.Add(new FunctionDeclaration("Width") { ReturnType = "int", IsAbstract = true });
		measured.Members.Add(new FunctionDeclaration("Height") { ReturnType = "int" });

		SourceFile file = new("shapes");
		file.Members.Add(shape);
		file.Members.Add(measured);

		string source = new RustGenerator().Generate(file);

		StringAssert.Contains(source, "Area has no body", StringComparison.Ordinal, source);
		StringAssert.Contains(source, "fn Width(&mut self) -> i32;", StringComparison.Ordinal, source);
		StringAssert.Contains(source, "fn Height(&mut self) -> i32;", StringComparison.Ordinal, source);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string allowed = "#![allow(dead_code, non_snake_case)]";

			File.WriteAllText(
				Path.Combine(directory, "shapes.rs"),
				$"{allowed}{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o shapes.rlib shapes.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{output}{Environment.NewLine}{source}");
		});
	}

	/// <summary>
	/// Tests that a string literal reassigned to a <c>String</c> local, or passed to a <c>String</c>
	/// parameter of a function or method, is made into an owned <c>String</c> (#233).
	/// </summary>
	[TestMethod]
	public void StringLiteralsReassignedOrPassedAsString_Compile()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		FunctionDeclaration greet = new("greet");
		greet.Parameters.Add(new Parameter("name", "str"));

		ClassDeclaration greeter = new("Greeter");
		FunctionDeclaration hello = new("hello");
		hello.Parameters.Add(new Parameter("name", "string"));
		hello.Parameters.Add(new Parameter("times", "int"));
		greeter.Members.Add(hello);

		FunctionDeclaration run = new("run");
		run.Parameters.Add(new Parameter("g", "Greeter"));
		run.Parameters.Add(new Parameter("loud", "bool"));
		run.Body.Add(new VariableDeclaration("label", "str", Literal.Text("a")));
		run.Body.Add(new AssignmentStatement(new VariableReference("label"), Literal.Text("b")));
		run.Body.Add(new AssignmentStatement(new VariableReference("label"), new ConditionalExpression(new VariableReference("loud"), Literal.Text("C"), Literal.Text("c"))));
		run.Body.Add(new ExpressionStatement(new CallExpression("greet") { Arguments = { Literal.Text("bob") } }));
		run.Body.Add(new ExpressionStatement(new CallExpression("greet") { Arguments = { new VariableReference("label") } }));
		run.Body.Add(new ExpressionStatement(new CallExpression(new VariableReference("g"), "hello") { Arguments = { Literal.Text("ann"), Literal.Number(2) } }));

		SourceFile file = new("strings");
		file.Members.Add(greet);
		file.Members.Add(greeter);
		file.Members.Add(run);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);
			Assert.Contains("label = String::from(\"b\");", source, StringComparison.Ordinal, source);
			Assert.Contains("greet(String::from(\"bob\"))", source, StringComparison.Ordinal, source);
			Assert.Contains("greet(label)", source, StringComparison.Ordinal, source);

			File.WriteAllText(
				Path.Combine(directory, "strings.rs"),
				$"#![allow(unused_parens, dead_code, unused_variables, unused_assignments, unused_mut)]{Environment.NewLine}{source}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--crate-type lib --edition 2021 -o strings.rlib strings.rs",
				directory);

			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");
		});
	}

	/// <summary>
	/// Tests that a constructor leaving fields unset compiles, for a struct whose fields declare no
	/// value and for a class with one that does, and that the unset fields start at their zero value
	/// and the declared one at its value (#344).
	/// </summary>
	[TestMethod]
	public void ConstructorsLeavingFieldsUnset_CompileAndRun()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		ClassDeclaration point = new("Point") { Kind = TypeDeclarationKind.Struct };
		point.Members.Add(new FieldDeclaration("x", new TypeReference("int")));
		point.Members.Add(new FunctionDeclaration("Point") { Kind = FunctionKind.Constructor });

		ClassDeclaration counter = new("Counter") { Kind = TypeDeclarationKind.Class };
		counter.Members.Add(new FieldDeclaration("count", new TypeReference("int")));
		counter.Members.Add(new FieldDeclaration("step", new TypeReference("int")) { InitialValue = new LiteralExpression<int>(1) });
		counter.Members.Add(new FunctionDeclaration("Counter") { Kind = FunctionKind.Constructor });

		ClassDeclaration empty = new("Empty") { Kind = TypeDeclarationKind.Struct };
		empty.Members.Add(new FunctionDeclaration("Empty") { Kind = FunctionKind.Constructor });

		SourceFile file = new("unset");
		file.Members.Add(point);
		file.Members.Add(counter);
		file.Members.Add(empty);

		string source = new RustGenerator().Generate(file);

		const string Driver = """
			fn main() {
			    let point = Point::new();
			    let counter = Counter::new();
			    let _empty = Empty::new();
			    println!("{} {} {}", point.x, counter.count, counter.step);
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(
				Path.Combine(directory, "unset.rs"),
				$"#![allow(dead_code)]{Environment.NewLine}{source}{Environment.NewLine}{Driver}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--edition 2021 -o unset unset.rs",
				directory);
			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(int ran, string printed) = ToolchainHarness.Run(Path.Combine(directory, "unset"), string.Empty, directory);
			Assert.AreEqual(0, ran, printed);
			Assert.AreEqual("0 0 1", printed.Trim());
		});
	}

	/// <summary>
	/// Tests that a constructor leaving a struct-, enum-, base- or type-parameter-typed field unset
	/// compiles and starts each one at its zero value (#493).
	/// </summary>
	/// <remarks>
	/// <c>Default::default()</c> names the field's type, so it compiles only when that type
	/// implements <c>Default</c>: a struct or an enumeration the document declares has to derive it,
	/// and a type parameter has to be bounded by it.
	/// </remarks>
	[TestMethod]
	public void ConstructorsLeavingDeclaredTypesUnset_CompileAndRun()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		EnumDeclaration mode = new("Mode");
		mode.Members.Add(new EnumMember("Off"));
		mode.Members.Add(new EnumMember("On"));

		ClassDeclaration inner = new("Inner") { Kind = TypeDeclarationKind.Struct };
		inner.Members.Add(new FieldDeclaration("v", new TypeReference("int")));

		ClassDeclaration shape = new("Shape") { Kind = TypeDeclarationKind.Struct };
		shape.Members.Add(new FieldDeclaration("id", new TypeReference("int")));

		ClassDeclaration outer = new("Outer") { Kind = TypeDeclarationKind.Struct, BaseType = new TypeReference("Shape") };
		outer.Members.Add(new FieldDeclaration("inner", new TypeReference("Inner")));
		outer.Members.Add(new FieldDeclaration("mode", new TypeReference("Mode")));
		outer.Members.Add(new FieldDeclaration("n", new TypeReference("int")));
		outer.Members.Add(new FunctionDeclaration("Outer") { Kind = FunctionKind.Constructor });

		ClassDeclaration holder = new("Holder") { Kind = TypeDeclarationKind.Struct };
		holder.TypeParameters.Add(TypeParameter.Parse("T"));
		holder.Members.Add(new FieldDeclaration("value", new TypeReference("T")));
		holder.Members.Add(new FieldDeclaration("count", new TypeReference("int")));
		holder.Members.Add(new FunctionDeclaration("Holder") { Kind = FunctionKind.Constructor });

		SourceFile file = new("unset");
		file.Members.Add(mode);
		file.Members.Add(inner);
		file.Members.Add(shape);
		file.Members.Add(outer);
		file.Members.Add(holder);

		string source = new RustGenerator().Generate(file);

		const string Driver = """
			fn main() {
			    let outer = Outer::new();
			    let holder: Holder<i32> = Holder::new();
			    println!("{} {:?} {} {} {} {}", outer.inner.v, outer.mode, outer.n, outer.base.id, holder.value, holder.count);
			}

			""";

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			File.WriteAllText(
				Path.Combine(directory, "unset.rs"),
				$"#![allow(dead_code)]{Environment.NewLine}{source}{Environment.NewLine}{Driver}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--edition 2021 -o unset unset.rs",
				directory);
			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(int ran, string printed) = ToolchainHarness.Run(Path.Combine(directory, "unset"), string.Empty, directory);
			Assert.AreEqual(0, ran, printed);
			Assert.AreEqual("0 Off 0 0 0 0", printed.Trim());
		});
	}

	/// <summary>
	/// Tests that an inferred local initialised with a string literal is an owned <c>String</c>, so
	/// appending to it and returning it as one compile and run.
	/// </summary>
	/// <remarks>
	/// <c>let mut s = "x";</c> is a <c>&amp;str</c>, on which <c>s += "y"</c> is E0368 and
	/// <c>return s</c> from a function returning <c>String</c> is E0308, although everything else the
	/// generator writes treats the local as the AST's string (#496).
	/// </remarks>
	[TestMethod]
	public void AnInferredStringLocal_IsAnOwnedStringWhenRun()
	{
		if (ToolchainHarness.FindOnPath("--version", "rustc") is null)
		{
			Assert.Inconclusive("No Rust compiler on the path, so nothing was compiled.");
			return;
		}

		SourceFile file = new("joined");
		FunctionDeclaration f = new("f") { ReturnType = "string", IsStatic = true };
		f.Body.Add(new VariableDeclaration("s", null, Literal.Text("x")) { IsTypeInferred = true });
		f.Body.Add(new AssignmentStatement(new VariableReference("s"), Literal.Text("y"), AssignmentOperator.AddAssign));
		f.Body.Add(new ReturnStatement(new VariableReference("s")));
		file.Members.Add(f);

		ToolchainHarness.InTemporaryDirectory(directory =>
		{
			string source = new RustGenerator().Generate(file);
			string allowed = "#![allow(unused_parens, dead_code, non_snake_case)]";

			File.WriteAllText(
				Path.Combine(directory, "joined.rs"),
				$"{allowed}{Environment.NewLine}{source}{Environment.NewLine}fn main() {{ println!(\"{{}}\", f()); }}{Environment.NewLine}");

			(int exitCode, string output) = ToolchainHarness.Run(
				"rustc",
				"--edition 2021 -o joined joined.rs",
				directory);
			Assert.AreEqual(0, exitCode, $"rustc rejected the generated source:{Environment.NewLine}{source}{Environment.NewLine}{output}");

			(int ran, string printed) = ToolchainHarness.Run(Path.Combine(directory, "joined"), string.Empty, directory);
			Assert.AreEqual(0, ran, printed);
			Assert.AreEqual("xy", printed.Trim());
		});
	}
}
