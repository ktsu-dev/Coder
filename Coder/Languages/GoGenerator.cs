// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Languages;

using System;
using System.Collections.Generic;
using System.Linq;
using ktsu.Coder.Ast;
using ktsu.CodeBlocker;

/// <summary>
/// Generates Go code from AST nodes.
/// </summary>
/// <remarks>
/// Go is the target that answers most of the AST with something it already had rather than with
/// something built for the occasion. A type is a <c>struct</c> and its behaviour is methods declared
/// beside it; an interface is an <c>interface</c>, satisfied by whatever has the methods rather than
/// by saying so; a base type is an <b>embedded field</b>, whose members are promoted, which is as
/// near as Go comes to inheritance and nearer than anything the other targets without it manage.
/// A member that promises not to modify what it is called on takes a value receiver and one that
/// does takes a pointer receiver — the same promise C++ writes as a trailing <c>const</c>, made by
/// the shape of the declaration rather than by a modifier on it.
/// <para>
/// What Go does not have is more interesting than what it does, because in each case it left the
/// feature out rather than not reaching it. There is no operator overloading, so an operator is a
/// method named for what it does — <c>Add</c>, <c>LessThan</c> — taken from the AST's own word for
/// it. There are no constructors, so one is the <c>New<i>Type</i></c> function every Go package
/// writes instead, and it needs no fallback when there is nothing to build from, because every Go
/// type has a zero value and that is what the declaration described. There are no destructors: the
/// convention is a <c>Close</c> the caller defers, which unlike a destructor has to be called.
/// And there is no <c>const</c> beyond numbers, strings and booleans, so a constant table is a
/// <c>var</c> — which is what the language means by constant, rather than a gap in it.
/// </para>
/// <para>
/// A type parameter is the one place Go has the feature and this generator declines it, and the
/// decline reaches the whole declaration rather than its first line. A method on a generic type needs
/// the parameters in three places and spelled two ways, so a generic <i>type</i> is written down —
/// and then so is everything written over it: a member typed for a parameter is typed <c>any</c>, and
/// a mention of the type carries no arguments, because a type declared without parameters takes none.
/// Writing the type down and then spelling <c>Type[T]</c> anyway would be neither decision, only a
/// file that reads correctly and does not build. A parameter on a <i>function</i> is a real one and is
/// written as one.
/// </para>
/// <para>
/// Visibility is the one thing Go says in a way no generator can write: a name is exported when its
/// first letter is a capital, and there is no keyword. Renaming a declaration to match what it asked
/// for would not rename the references to it, which is the rule every generator here keeps, so a
/// name that disagrees with its declared visibility gets a note saying so. Unexported is Go's only
/// other answer and it means package-private, so <see cref="Visibility.Internal"/> is exactly right
/// and <see cref="Visibility.Private"/> and <see cref="Visibility.Protected"/> are as near as there
/// is.
/// </para>
/// <para>
/// The output is what <c>gofmt</c> would write, which is why this generator indents with a tab and
/// lines up the columns of a struct's fields and a constant block. That is not a style anybody here
/// chose: Go has one formatter, everybody runs it, and a generated file it disagrees with is a diff
/// the first time anyone opens it.
/// </para>
/// </remarks>
public class GoGenerator : StandardLanguageGenerator
{
	/// <summary>
	/// What a declaration that never said what type it is gets.
	/// </summary>
	/// <remarks>
	/// A type is optional on every node that carries one, because a half-built AST is a thing the
	/// editor has to be able to hold. Go's most general type is <c>any</c>, which keeps the output
	/// compiling while making it obvious which declaration was never finished.
	/// </remarks>
	private const string UnknownTypeName = "object";

	/// <summary>
	/// The name a method's receiver is bound to.
	/// </summary>
	/// <remarks>
	/// Go style asks for a one- or two-letter abbreviation of the type, and this is not one, for the
	/// reason C names its receiver the same thing: a body is text the generator cannot rewrite, so
	/// whoever wrote the statements had to know what the instance would be called. A name that is
	/// the same whatever the type is, is the only kind they could have known.
	/// </remarks>
	private const string ReceiverName = "self";

	/// <summary>The interface that asks nothing of a type parameter.</summary>
	private const string AnyConstraint = "any";

	/// <summary>
	/// The package a file with an entry point is in.
	/// </summary>
	/// <remarks>
	/// Not a default: Go runs <c>main</c> in a package called <c>main</c> and nowhere else, so a file
	/// holding an entry point is in that package whatever its namespace says.
	/// </remarks>
	private const string MainPackage = "main";

	/// <summary>
	/// The name a destructor is written under.
	/// </summary>
	/// <remarks>
	/// Go has no destructor. <c>Close</c> is the convention for releasing what a value holds — it is
	/// what <c>io.Closer</c> asks for and what <c>defer</c> exists to pair with — and the one thing it
	/// does not share with a destructor is that somebody has to call it.
	/// </remarks>
	private const string CloseName = "Close";

	/// <summary>
	/// What a type declaration with no name is written under.
	/// </summary>
	private const string UnnamedType = "UnnamedType";

	/// <summary>
	/// What a member with no name is written under.
	/// </summary>
	private const string UnnamedMember = "unnamed";

	/// <summary>
	/// The package an entry point reaches for its arguments and its exit code.
	/// </summary>
	private const string RuntimePackage = "\"os\"";

	/// <summary>
	/// The package that spells NaN and the infinities, quoted as an import line.
	/// </summary>
	private const string MathPackage = "\"math\"";

	/// <summary>
	/// The package that converts a join's operand that is not a string into one.
	/// </summary>
	private const string FormatPackage = "\"fmt\"";

	/// <summary>
	/// How Go spells a string.
	/// </summary>
	/// <remarks>
	/// Named because the generator asks three different questions of it: which Go type a name maps
	/// to, whether a type is already a view of what it holds, and whether a conversion is the one the
	/// standard library prints a value with.
	/// </remarks>
	private const string StringTypeName = "string";

	private static readonly Dictionary<string, string> TypeMappings = new(StringComparer.OrdinalIgnoreCase)
	{
		{ "str", StringTypeName },
		{ "string", StringTypeName },
		{ "int", "int" },
		{ "long", "int64" },
		{ "short", "int16" },
		{ "ushort", "uint16" },
		{ "uint", "uint32" },
		{ "ulong", "uint64" },
		{ "byte", "byte" },
		{ "sbyte", "int8" },
		{ "float", "float32" },
		{ "double", "float64" },
		{ "decimal", "float64" },
		{ "char", "rune" },
		{ "bool", "bool" },
		{ "void", "" },
		{ "object", "any" },
	};

	/// <summary>
	/// The name of each operator, for a language that cannot overload one and so must call it
	/// something.
	/// </summary>
	/// <remarks>
	/// The AST's own word for the operator, unchanged: <c>+</c> is <c>Add</c> and <c>&lt;</c> is
	/// <c>LessThan</c>, which is both what the enumeration calls them and how Go names a method. C
	/// reaches the same vocabulary through the same builder and lowercases it, which is the whole of
	/// the difference between naming a thing in the two languages.
	/// </remarks>
	private static readonly Dictionary<string, string> OperatorNames = BuildOperatorNames(word => word);

	/// <summary>
	/// The name of each unary operator, which is not always the name of the binary one sharing its
	/// symbol.
	/// </summary>
	/// <remarks>
	/// Kept apart because <c>-</c> is in both, and a type declaring subtraction and negation would
	/// otherwise declare <c>Subtract</c> twice — which Go refuses, as it should. Which one a
	/// declaration means is decided by whether it takes an operand beside the instance, the same
	/// question Rust asks of the same symbol.
	/// </remarks>
	private static readonly Dictionary<string, string> UnaryOperatorNames = BuildUnaryOperatorNames(word => word);

	/// <summary>
	/// Whether what is being written is a member of an interface.
	/// </summary>
	/// <remarks>
	/// An interface holds signatures, so a member there is written without <c>func</c>, without a
	/// receiver and without a body — and a member with no body is a requirement rather than something
	/// missing.
	/// </remarks>
	private bool insideInterface;

	/// <summary>
	/// How many function bodies are being written, so a local can be told from a package-level variable.
	/// </summary>
	private int bodyDepth;

	/// <summary>
	/// The names the type being written was written <em>down</em> over.
	/// </summary>
	/// <remarks>
	/// A type parameter on a type declaration is written down rather than written, so the file holds
	/// no declaration of the name — which makes every later mention of it a name nothing declares.
	/// These are the names that have to be answered with something the file does hold.
	/// </remarks>
	private HashSet<string> writtenDownParameters = [];

	/// <summary>
	/// The name of the type those parameters were written down from, when there is one.
	/// </summary>
	/// <remarks>
	/// Held beside the names because a type written without parameters is a type that takes none, so
	/// a mention of it carries none either. Knowing which name that is, is the whole of the
	/// difference between <c>Boxed</c> and a generic type the file really does declare.
	/// </remarks>
	private string? writtenDownType;

	/// <summary>
	/// Gets the unique identifier for this language generator.
	/// </summary>
	public override string LanguageId => "go";

	/// <summary>
	/// Gets the display name for this language generator.
	/// </summary>
	public override string DisplayName => "Go";

	/// <summary>
	/// Gets the file extension (without the dot) used for this language.
	/// </summary>
	public override string FileExtension => "go";

	/// <inheritdoc/>
	/// <remarks>
	/// An exported Go name is capitalised, and the invented setter of an exported property has to be exported too or nothing outside the package can call it.
	/// </remarks>
	protected override NamingStyle MemberNaming => NamingStyle.Pascal;

	/// <inheritdoc/>
	/// <remarks>
	/// Only a public property's accessors are exported. The generator invented these names, so
	/// spelling a private, protected or internal property's accessors unexported renames nothing
	/// anything refers to, and leaves no name contradicting its declaration to note (#475). A property
	/// that says nothing about its visibility keeps the exported spelling it always had.
	/// </remarks>
	protected override NamingStyle AccessorNaming(Visibility visibility) =>
		visibility is Visibility.Private or Visibility.Protected or Visibility.Internal ? NamingStyle.Camel : MemberNaming;

	/// <inheritdoc/>
	/// <remarks>
	/// The 25 keywords the Go specification reserves. The predeclared identifiers — <c>nil</c>,
	/// <c>true</c>, <c>len</c>, <c>int</c> and the rest — are names in the universe block that any
	/// declaration may shadow, so they are left alone, and a reference that means them keeps meaning
	/// them. An escaped name has an underscore appended, which is a rename: Go has no way to use a
	/// keyword as a name. Every keyword is lower case, so an exported name is never one, and neither
	/// is a name joined to its type's (<c>HolderMake</c>).
	/// </remarks>
	protected override IReadOnlySet<string> ReservedWords { get; } = new HashSet<string>(StringComparer.Ordinal)
	{
		"break", "case", "chan", "const", "continue", "default", "defer", "else", "fallthrough", "for", "func",
		"go", "goto", "if", "import", "interface", "map", "package", "range", "return", "select", "struct",
		"switch", "type", "var",

		// Not a keyword, but the name every method's receiver is given, so a parameter or local
		// spelled the same would redeclare it (#403).
		ReceiverName,
	};

	/// <inheritdoc/>
	/// <remarks>
	/// <c>self</c> leading a reference is the receiver, unless the body declares a parameter or local
	/// of that name.
	/// </remarks>
	protected override bool IsReceiverWord(string word) => word is ReceiverName;

	/// <inheritdoc/>
	/// <remarks>
	/// A static getter is a package-level function, joined to its type's name the way a static or
	/// constant field is, so a getter <c>Limit</c> beside a field <c>limit</c> would be a second
	/// <c>GaugeLimit</c> in the package (#444). A method sits on its receiver, beside the other
	/// methods.
	/// </remarks>
	protected override bool SharesNameWithGetter(AstNode member, PropertyDeclaration declaration)
	{
		Ensure.NotNull(declaration);
		return member switch
		{
			FieldDeclaration field => declaration.IsStatic && IsPackageLevelField(field),
			FunctionDeclaration function => function.IsStatic == declaration.IsStatic,
			_ => false,
		};
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Capitalised, because that is what <see cref="Join"/> does to a member's name on the way out.
	/// </remarks>
	protected override string MemberNameKey(string name) =>
		Join(string.Empty, Ensure.NotNull(name));

	/// <inheritdoc/>
	/// <remarks>
	/// A tab, because <c>gofmt</c> writes a tab. This is the one target where the indentation is not
	/// the generator's to pick.
	/// </remarks>
	protected override string IndentString => "\t";

	/// <inheritdoc/>
	/// <remarks>
	/// Go's documentation is an ordinary comment in the right place: a run of <c>//</c> lines
	/// directly above a declaration, with no blank line between, is that declaration's doc comment
	/// and is what <c>go doc</c> prints. There is no second marker, and writing one would make the
	/// comment stop being documentation.
	/// </remarks>
	protected override string DocumentationPrefix => "//";

	/// <inheritdoc/>
	/// <remarks>
	/// Nothing between a literal's braces and its elements: <c>Point{X: 1}</c>, which is what
	/// <c>gofmt</c> writes.
	/// </remarks>
	protected override string ListPadding => string.Empty;

	/// <inheritdoc/>
	/// <remarks>
	/// The line break alone. Go's grammar wants a semicolon and its lexer inserts one at the end of
	/// the line, so a generator writing one would be writing the character <c>gofmt</c> deletes.
	/// </remarks>
	protected override void EndStatement(CodeBlocker code)
	{
		Ensure.NotNull(code);
		code.WriteLine();
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <c>^</c>. Go spells bitwise complement with the same character as exclusive-or and has no
	/// <c>~</c> outside a type constraint, which is the one operator in the AST's vocabulary it does
	/// not share with the C family.
	/// </remarks>
	protected override string GetUnaryOperatorSpelling(UnaryOperator op) =>
		op == UnaryOperator.BitwiseNot ? "^" : GetUnaryOperator(op);

	/// <inheritdoc/>
	/// <remarks>
	/// Negative zero as well as NaN and the infinities. Go evaluates a constant expression exactly,
	/// and exact arithmetic has no negative zero, so <c>-0.0</c> is positive zero in Go however it is
	/// declared.
	/// </remarks>
	protected override bool IsSpelledByName(double value) => IsCalledFor(value);

	/// <inheritdoc/>
	/// <remarks>
	/// The <c>math</c> package's functions, which <see cref="ImportGroups"/> imports for a file that
	/// holds one. Negative zero is <c>math.Copysign(0, -1)</c>, the one way to reach it that is not
	/// constant arithmetic.
	/// </remarks>
	protected override string SpellNonFiniteDouble(double value) => value switch
	{
		double.NaN => "math.NaN()",
		double.PositiveInfinity => "math.Inf(1)",
		double.NegativeInfinity => "math.Inf(-1)",
		_ => "math.Copysign(0, -1)",
	};

	/// <inheritdoc/>
	protected override bool SpellsFloatingRemainderAsCall => true;

	/// <inheritdoc/>
	/// <remarks>
	/// <c>math.Mod</c> takes and answers <c>float64</c> only, so a remainder taken in <c>float32</c>
	/// converts its operands in and its answer back out. Go converts nothing implicitly, and an
	/// operand already of the type converts to it at no cost.
	/// </remarks>
	protected override void WriteFloatingRemainder(Expression dividend, Expression divisor, string floatingType, CodeBlocker code)
	{
		Ensure.NotNull(code);
		if (floatingType == "double")
		{
			// math.Mod takes float64 alone, and Go converts nothing implicitly, so an int or a
			// float32 operand is widened here as the float32 path below widens both (#376).
			TypeReference float64 = new("double");
			code.Write("math.Mod(");
			GenerateWidenedTo(dividend, float64, code);
			code.Write(", ");
			GenerateWidenedTo(divisor, float64, code);
			code.Write(")");
			return;
		}

		code.Write("float32(math.Mod(float64(");
		GenerateInternal(dividend, code);
		code.Write("), float64(");
		GenerateInternal(divisor, code);
		code.Write(")))");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The same functions converted, because they return <c>float64</c> and Go converts nothing
	/// implicitly: a <c>float32</c> declared with <c>math.NaN()</c> does not compile.
	/// </remarks>
	protected override string SpellNonFiniteSingle(float value) => $"float32({SpellNonFiniteDouble(value)})";

	/// <inheritdoc/>
	/// <remarks>
	/// Nothing: a Go file's imports are written with its package clause, by
	/// <see cref="WriteFileDirectives"/>, because the two are one header and have to appear in that
	/// order before anything else.
	/// </remarks>
	protected override string? SpellImport(string import) => null;

	/// <inheritdoc/>
	/// <remarks>
	/// The package clause and the import block, which is the whole of a Go file's header and is the
	/// one part of it whose order the language fixes.
	/// <para>
	/// Writing the imports here rather than one at a time is what lets the block hold one the file
	/// did not ask for. An entry point that reads its arguments or answers an exit code reaches
	/// <c>os</c>, and Go has no way to name a package without importing it — nor to leave an import
	/// unused, which is an error rather than a warning, so it is added exactly when it is about to be
	/// used. Nothing similar can be done for an import a <em>body</em> needs: a statement is text,
	/// and what it depends on is the file's to declare.
	/// </para>
	/// <para>
	/// A group is sorted and the groups are kept apart, which is what <c>gofmt</c> does to an import
	/// block: it sorts within each run of lines and leaves a blank line where it finds one. The AST
	/// already spells a group boundary as an empty import, so the two agree without being made to.
	/// </para>
	/// </remarks>
	protected override bool WriteFileDirectives(SourceFile file, CodeBlocker code)
	{
		Ensure.NotNull(file);
		Ensure.NotNull(code);

		code.WriteLine($"package {PackageOf(file)}");

		List<List<string>> groups = ImportGroups(file);
		if (groups.Count == 0)
		{
			return true;
		}

		code.NewLine();

		// One import is written on the line, which is what a Go file with one import looks like.
		if (groups is [[string only]])
		{
			code.WriteLine($"import {only}");
			return true;
		}

		code.Write("import ");

		using ParenScope block = new(code);

		bool first = true;
		foreach (List<string> group in groups)
		{
			if (!first)
			{
				code.NewLine();
			}

			first = false;

			foreach (string import in group)
			{
				code.WriteLine(import);
			}
		}

		return true;
	}

	/// <summary>
	/// Gives the package a file declares.
	/// </summary>
	/// <param name="file">The file being emitted.</param>
	/// <returns>The package name.</returns>
	/// <remarks>
	/// A file holding an entry point is <c>main</c>, whatever else it says: that is where Go runs
	/// one. Otherwise the namespace names it, and failing that the file does.
	/// </remarks>
	private static string PackageOf(SourceFile file)
	{
		if (EntryPoints(file.Members).Any())
		{
			return MainPackage;
		}

		foreach (NamespaceDeclaration declared in file.Members.OfType<NamespaceDeclaration>())
		{
			if (NamespaceDeclaration.Split(declared.Name) is [.., string leaf])
			{
				return PackageName(leaf);
			}
		}

		return PackageName(file.Name ?? string.Empty);
	}

	/// <summary>
	/// Folds a name into something Go will accept as a package name.
	/// </summary>
	/// <param name="name">The name to fold.</param>
	/// <returns>The package name.</returns>
	/// <remarks>
	/// Lower case and letters only, which is what Go asks a package to be named — and the one place
	/// here a name is recased, because a package name is not referred to by the declarations in it.
	/// </remarks>
	private static string PackageName(string name)
	{
		string folded = string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();
		return folded.Length == 0 || char.IsDigit(folded[0]) ? MainPackage : folded;
	}

	/// <summary>
	/// Gives the import block's groups, in the order they are written.
	/// </summary>
	/// <param name="file">The file being emitted.</param>
	/// <returns>Each group's import lines, sorted by path, with the empty groups dropped.</returns>
	private List<List<string>> ImportGroups(SourceFile file)
	{
		List<List<string>> groups = [[]];

		foreach (string import in file.Imports)
		{
			// An empty import is a group separator rather than an import of nothing.
			if (import.Length == 0)
			{
				groups.Add([]);
				continue;
			}

			groups[^1].Add(Quoted(import));
		}

		if (EntryPoints(file.Members).Any(entry => entry.AcceptsArguments || entry.ReturnsExitCode)
			&& !groups.Any(group => group.Contains(RuntimePackage)))
		{
			groups[0].Add(RuntimePackage);
		}

		// A join's number is printed with fmt.Sprint, and a rune is converted without it (#350).
		if (ContainsJoinConversion(file, type => !IsRune(type)) && !groups.Any(group => group.Contains(FormatPackage)))
		{
			groups[0].Add(FormatPackage);
		}

		if ((SelfAndDescendants(file).Any(IsCall) || ContainsFloatingRemainder(file)) && !groups.Any(group => group.Contains(MathPackage)))
		{
			groups[0].Add(MathPackage);
		}

		foreach (List<string> group in groups)
		{
			group.Sort((left, right) => string.CompareOrdinal(ImportPath(left), ImportPath(right)));
		}

		return [.. groups.Where(group => group.Count > 0)];
	}

	/// <summary>
	/// Quotes an import path, unless whoever wrote it already spelled the whole item.
	/// </summary>
	/// <param name="import">The import as the file carries it.</param>
	/// <returns>The import line, without the keyword.</returns>
	/// <remarks>
	/// A path is quoted in Go, so text that already carries a quote is the whole item — a renaming
	/// import, <c>f "fmt"</c>, or a blank one — and is written as it stands.
	/// </remarks>
	private static string Quoted(string import) =>
		import.Contains('"', StringComparison.Ordinal) ? import : $"\"{import}\"";

	/// <summary>
	/// Gives the path an import line imports, which is what it sorts by.
	/// </summary>
	/// <param name="import">The import line.</param>
	/// <returns>The path, without its quotes.</returns>
	private static string ImportPath(string import)
	{
		int open = import.IndexOf('"', StringComparison.Ordinal);
		int close = import.LastIndexOf('"');
		return open >= 0 && close > open ? import[(open + 1)..close] : import;
	}

	/// <summary>
	/// Finds every entry point a file declares, wherever its namespaces put them.
	/// </summary>
	/// <param name="members">The declarations to search.</param>
	/// <returns>The entry points.</returns>
	private static IEnumerable<EntryPoint> EntryPoints(IEnumerable<AstNode> members)
	{
		foreach (AstNode member in members)
		{
			if (member is EntryPoint entryPoint)
			{
				yield return entryPoint;
			}
			else if (member is NamespaceDeclaration declared)
			{
				foreach (EntryPoint nested in EntryPoints(declared.Members))
				{
					yield return nested;
				}
			}
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Two of a kind that say nothing about themselves stay together, which keeps a run of type
	/// aliases or of assertions reading as one block rather than as a paragraph each — but only where
	/// each of them is one line. A type or a function is a paragraph in Go whatever precedes it, and
	/// a declaration with a body butted against a one-line one reads as part of it.
	/// </remarks>
	protected override bool NeedsSeparation(AstNode previous, AstNode member) =>
		!GroupsWith(previous, member) || member is ClassDeclaration or EnumDeclaration or FunctionDeclaration or EntryPoint;

	/// <inheritdoc/>
	/// <remarks>
	/// A namespace is a package, and the package clause is part of the file's header — so what is
	/// left here is the members, written where they stand.
	/// <para>
	/// A dotted name is not nested packages. A Go package is named for the one directory holding its
	/// files, so <c>geo.shapes</c> is a file in <c>geo/shapes</c> called <c>shapes</c>, and the rest
	/// of the path is where the file goes rather than anything written in it. That is worth a note,
	/// because it is the one part of the name a generated file cannot carry.
	/// </para>
	/// </remarks>
	protected override void GenerateNamespaceDeclaration(NamespaceDeclaration namespaceDecl, CodeBlocker code)
	{
		Ensure.NotNull(namespaceDecl);
		Ensure.NotNull(code);

		WritePreamble(namespaceDecl, code, PreambleSite.Type);

		IReadOnlyList<string> path = NamespaceDeclaration.Split(namespaceDecl.Name);
		if (path.Count > 1)
		{
			WriteInexpressible(
				code,
				$"{string.Join("/", path)}: a Go package is named for one directory, so the rest of the path is where this file goes");

			// A comment against a declaration is that declaration's documentation in Go, so this one
			// needs air under it or it becomes what the first member says about itself.
			code.NewLine();
		}

		WriteMembers(namespaceDecl.Members, code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A struct for the data, and the behaviour beside it rather than inside it — which is the split
	/// Rust insists on and Go simply does, since a method is declared at package scope with a
	/// receiver and nothing gathers them.
	/// <para>
	/// A static member has no receiver and so nothing to scope its name, which is the one place a
	/// declaration is renamed: the type's name becomes part of it, the way C writes
	/// <c>Point_zero</c>, spelled as Go spells a name. That applies to a static field too, which
	/// becomes a package-level <c>var</c>, because Go has no static data member and a note in place
	/// of the table would lose it.
	/// </para>
	/// <para>
	/// A type written over parameters is written down, and that decision reaches the whole
	/// declaration rather than its first line: while its members are being written, the parameters
	/// are names the file does not hold, so <see cref="writtenDownParameters"/> stands for the
	/// duration and <see cref="SpellTypeName"/> answers them. A type declared inside this one is
	/// written beside it and is not written over these parameters, which is why it is emitted before
	/// the scope opens.
	/// </para>
	/// </remarks>
	protected override void GenerateClassDeclaration(ClassDeclaration classDecl, CodeBlocker code)
	{
		Ensure.NotNull(classDecl);
		Ensure.NotNull(code);

		classDecl = Separated(classDecl);

		string name = classDecl.Name ?? UnnamedType;

		// A type declared inside another is written beside it: Go nests nothing but a function.
		foreach (AstNode nested in classDecl.Members.Where(IsTypeDeclaration))
		{
			GenerateInternal(nested, code);
			code.NewLine();
		}

		HashSet<string> enclosingParameters = writtenDownParameters;
		string? enclosingType = writtenDownType;

		writtenDownParameters = [.. classDecl.TypeParameters.Select(parameter => parameter.Name)];
		writtenDownType = writtenDownParameters.Count > 0 ? name : null;

		try
		{
			GenerateTypeDeclaration(classDecl, name, code);
		}
		finally
		{
			writtenDownParameters = enclosingParameters;
			writtenDownType = enclosingType;
		}
	}

	/// <summary>
	/// Writes a type declaration, with whatever it was written over already written down.
	/// </summary>
	/// <param name="classDecl">The declaration to emit.</param>
	/// <param name="name">The name it is written under.</param>
	/// <param name="code">The writer to emit into.</param>
	private void GenerateTypeDeclaration(ClassDeclaration classDecl, string name, CodeBlocker code)
	{
		if (classDecl.IsSpecialisation)
		{
			WritePreamble(classDecl, code, PreambleSite.Type);
			WriteInexpressible(
				code,
				$"{name} for {string.Join(", ", classDecl.SpecialisationArguments.Select(SpellType))}: "
					+ "Go attaches a method only in the package declaring its type, so there is nowhere to put this");
			return;
		}

		if (classDecl.Kind == TypeDeclarationKind.Interface)
		{
			GenerateInterface(classDecl, name, code);
			return;
		}

		GenerateStruct(classDecl, name, code);
		WriteInterfaceAssertions(classDecl, name, code);

		foreach (FieldDeclaration field in classDecl.Members.OfType<FieldDeclaration>().Where(IsPackageLevelField))
		{
			code.NewLine();
			WriteStorage(Join(name, field.Name ?? UnnamedMember), field, code);
		}

		IReadOnlyList<MemberInitialiser> outerDefaults = _instanceFieldDefaults;
		_instanceFieldDefaults = InstanceDefaults(classDecl);
		try
		{
			foreach (FunctionDeclaration function in classDecl.Members.OfType<FunctionDeclaration>())
			{
				code.NewLine();
				GenerateFunction(function, code, name);
			}
		}
		finally
		{
			_instanceFieldDefaults = outerDefaults;
		}
	}

	/// <summary>
	/// The instance fields of the struct whose functions are being written that say what they
	/// start at, which its constructors set because a Go struct field cannot say so itself.
	/// </summary>
	private IReadOnlyList<MemberInitialiser> _instanceFieldDefaults = [];

	/// <summary>
	/// Reports whether a field belongs to its type rather than to each value of it, and so is
	/// written as package-level storage rather than as a struct member.
	/// </summary>
	/// <param name="field">The field to place.</param>
	/// <returns>True for a static or a constant field.</returns>
	/// <remarks>
	/// A constant belongs to the type in every other target, and a struct member has nowhere to
	/// hold its value, so treating one as an instance field would write it at its zero.
	/// </remarks>
	private static bool IsPackageLevelField(FieldDeclaration field) => field.IsStatic || field.IsConstant;

	/// <summary>
	/// Asserts, at compile time, that a type implements what it said it implements.
	/// </summary>
	/// <param name="classDecl">The declaration to emit the assertions for.</param>
	/// <param name="name">The name the type is written under.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// Go satisfies an interface structurally: a type implements one by having its methods, and
	/// never says so. That leaves a declaration that meant to implement something with nothing in
	/// the file to show for it, and nothing to fail when a method is renamed out from under it.
	/// <para>
	/// <c>var _ Contract = (*Type)(nil)</c> is the language's own answer, and it is a check rather
	/// than a comment: the file stops compiling when the type stops implementing the interface,
	/// which is the same trade the C++ projection of a relationship makes. The pointer form is the
	/// one that always holds -- a method declared on the pointer receiver is not in the value's
	/// method set, and one declared on the value is in both.
	/// </para>
	/// </remarks>
	private void WriteInterfaceAssertions(ClassDeclaration classDecl, string name, CodeBlocker code)
	{
		// Not for a type this generator wrote down rather than wrote. The assertion names the type,
		// and the name of a generic type is not the name of a type -- `(*Mass)(nil)` where the
		// declaration said `Mass[T]` asserts something about nothing. The note above the
		// declaration already says the whole type is approximate; a second wrong line under it
		// would not add to that.
		if (classDecl.Interfaces.Count == 0 || classDecl.TypeParameters.Count > 0)
		{
			return;
		}

		code.NewLine();

		foreach (TypeReference contract in classDecl.Interfaces)
		{
			code.WriteLine($"var _ {SpellType(contract)} = (*{name})(nil)");
		}
	}

	/// <summary>
	/// Writes down what a type declaration is written over, and what became of it.
	/// </summary>
	/// <param name="classDecl">The declaration being emitted.</param>
	/// <param name="name">The name it is written under.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// Go has generics, and a generic type is still written down here. A method on one needs its
	/// parameters in three places and spelled two ways — <c>NewPoint</c> for the constructor's name
	/// but <c>Point[T]</c> for its receiver and for what the constructor answers with — so making a
	/// type generic is a change to how this generator writes a whole type rather than to how it
	/// writes one line. A function of its own has none of that, and is written as a generic one.
	/// <para>
	/// The second line is the half that was missing, and it is what makes the note true of the file
	/// under it. Writing a type down and then referring to it as generic anyway is neither decision:
	/// it is <c>undefined: T</c>, which is why the parameters stop being names here and say so.
	/// </para>
	/// </remarks>
	private void WriteWrittenDownParameters(ClassDeclaration classDecl, string name, CodeBlocker code)
	{
		WriteTypeParametersDown(classDecl.TypeParameters, code);

		if (classDecl.TypeParameters.Count > 0)
		{
			WriteInexpressible(
				code,
				$"each of those is {TypeMappings[UnknownTypeName]} below, and {name} itself takes none");
		}
	}

	/// <summary>
	/// Reports whether a member declares a type rather than data or behaviour.
	/// </summary>
	/// <param name="member">The member to test.</param>
	/// <returns>True when it declares a type.</returns>
	private static bool IsTypeDeclaration(AstNode member) =>
		member is ClassDeclaration or EnumDeclaration or UsingAlias;

	/// <summary>
	/// Writes the data half of a type declaration.
	/// </summary>
	/// <param name="classDecl">The declaration to emit.</param>
	/// <param name="name">The name it is written under.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A base type is an embedded field: a field with a type and no name of its own, whose members
	/// are reached through the outer value as though they were its. That is the nearest thing to
	/// inheritance in the language, and it is near enough to be worth saying which it is — what it
	/// does not give is a derived value standing in for a base one, which interfaces do instead.
	/// <para>
	/// A field's initial value is not written, and that is not a gap: a Go value that names none of
	/// its fields starts every one of them at that type's zero, so what a field starts at is the
	/// language's answer rather than the declaration's.
	/// </para>
	/// </remarks>
	private void GenerateStruct(ClassDeclaration classDecl, string name, CodeBlocker code)
	{
		WritePreamble(classDecl, code, PreambleSite.Type);
		WriteTypePromises(classDecl, code);

		WriteWrittenDownParameters(classDecl, name, code);
		WriteExportNote(name, classDecl.Visibility, code);

		List<AlignedLine> fields = [.. StructFields(classDecl)];

		if (fields.Count == 0)
		{
			code.WriteLine($"type {name} struct{{}}");
			return;
		}

		code.Write($"type {name} struct ");

		using Scope body = new(code);
		WriteAligned(fields, code);
	}

	/// <summary>
	/// Gives the fields a struct declares, in the order they are written.
	/// </summary>
	/// <param name="classDecl">The declaration being emitted.</param>
	/// <returns>One line per field.</returns>
	private IEnumerable<AlignedLine> StructFields(ClassDeclaration classDecl)
	{
		if (classDecl.BaseType is TypeReference baseType)
		{
			yield return new AlignedLine(
				[(CommentPrefix, "the base, embedded: Go promotes an embedded type's members rather than deriving from it")],
				SpellType(baseType),
				string.Empty);
		}

		foreach (AstNode member in classDecl.Members)
		{
			switch (member)
			{
				case VariableDeclaration field:
					yield return Field(field.Name, field.Type, field.Visibility, initialValue: field.InitialValue);
					break;

				case FieldDeclaration field when !IsPackageLevelField(field):
					yield return Field(field.Name, field.Type, field.Visibility, field, field.InitialValue);
					break;

				default:
					break;
			}
		}
	}

	/// <summary>
	/// Builds the line one field of a struct is written on.
	/// </summary>
	/// <param name="name">The field's name.</param>
	/// <param name="type">The field's type.</param>
	/// <param name="visibility">What the declaration said about who may see it.</param>
	/// <param name="declaration">The source declaration, when this is an AST field.</param>
	/// <param name="initialValue">What the declaration says the field starts at, if anything.</param>
	/// <returns>The line.</returns>
	private AlignedLine Field(string? name, TypeReference? type, Visibility visibility, FieldDeclaration? declaration = null, Expression? initialValue = null)
	{
		List<(string Prefix, string Text)> notes = [];

		if (ExportNote(name, visibility) is string note)
		{
			notes.Add((CommentPrefix, note));
		}

		if (initialValue is not null)
		{
			notes.Add((CommentPrefix, $"defaults to {GenerateExpression(initialValue)}: Go has no field initialisers, so only a constructor sets it"));
		}

		return new AlignedLine(notes, EscapeIdentifier(name ?? UnnamedMember), SpellType(type ?? new TypeReference(UnknownTypeName)), declaration);
	}

	/// <summary>
	/// Writes an interface as the interface it is.
	/// </summary>
	/// <param name="classDecl">The declaration to emit.</param>
	/// <param name="name">The name it is written under.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// The one mapping here that needs no explaining, and the one thing Go does that no other target
	/// does at all: an interface is satisfied by any type with the methods, which never has to say so
	/// and need not have been written when the interface was. A base type is an embedded interface,
	/// which requires everything it requires — the same thing Rust spells as a supertrait.
	/// </remarks>
	private void GenerateInterface(ClassDeclaration classDecl, string name, CodeBlocker code)
	{
		WritePreamble(classDecl, code, PreambleSite.Type);
		WriteTypePromises(classDecl, code);
		WriteWrittenDownParameters(classDecl, name, code);
		WriteExportNote(name, classDecl.Visibility, code);

		List<AstNode> members = [.. classDecl.Members.Where(member => member is FunctionDeclaration or FieldDeclaration)];

		// An interface embedded in another is written as its bare name among the members, and means
		// every method of it. A base and an interface are the same thing at this end -- it is the
		// struct below where they part, Go having no inheritance for one and structural
		// satisfaction for the other.
		string[] embedded =
		[
			.. classDecl.BaseType is TypeReference baseType ? (string[])[SpellType(baseType)] : [],
			.. classDecl.Interfaces.Select(SpellType),
		];

		if (embedded.Length == 0 && members.Count == 0)
		{
			code.WriteLine($"type {name} interface{{}}");
			return;
		}

		code.Write($"type {name} interface ");

		using Scope body = new(code);

		foreach (string contract in embedded)
		{
			code.WriteLine(contract);
		}

		// Restored in finally, so a member that throws cannot leave later output on this instance
		// generated as interface members.
		bool enclosingIsInterface = insideInterface;
		insideInterface = true;
		try
		{
			foreach (AstNode member in members)
			{
				if (member is FunctionDeclaration function)
				{
					GenerateFunction(function, code, name);
					continue;
				}

				GenerateInternal(member, code);
			}
		}
		finally
		{
			insideInterface = enclosingIsInterface;
		}
	}

	/// <inheritdoc/>
	protected override void GenerateFunctionDeclaration(FunctionDeclaration funcDecl, CodeBlocker code) =>
		GenerateFunction(funcDecl, code, null);

	/// <summary>
	/// Emits a function, which may have been declared as a member of a type.
	/// </summary>
	/// <param name="funcDecl">The declaration to emit.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	/// <remarks>
	/// A member takes a receiver, and which one it takes is what
	/// <see cref="FunctionDeclaration.IsReadOnly"/> decides: a member that promises not to modify
	/// what it is called on takes the value and one that does takes a pointer to it. Go makes that
	/// promise by the shape of the declaration rather than with a keyword, and it is a real one —
	/// a value receiver is a copy, so a method that took one cannot change the caller's value even
	/// by mistake.
	/// <para>
	/// Nothing is written for <see cref="FunctionDeclaration.IsPure"/>,
	/// <see cref="FunctionDeclaration.MustUseResult"/>,
	/// <see cref="FunctionDeclaration.IsVirtual"/>,
	/// <see cref="FunctionDeclaration.IsCompileTimeEvaluable"/>,
	/// <see cref="FunctionDeclaration.IsNoThrow"/>, <see cref="FunctionDeclaration.IsExplicit"/> or
	/// <see cref="FunctionDeclaration.IsFriend"/>. Go has no attribute for a call worth looking at,
	/// no virtual dispatch outside an interface, no compile-time evaluation, no exceptions, no
	/// converting constructors and no friends — which is a list of things left out rather than of
	/// things missed.
	/// </para>
	/// </remarks>
	private void GenerateFunction(FunctionDeclaration funcDecl, CodeBlocker code, string? enclosingType)
	{
		Ensure.NotNull(funcDecl);
		Ensure.NotNull(code);

		WritePreamble(funcDecl, code, enclosingType is null ? PreambleSite.Function : PreambleSite.Method);

		string name = SpellFunctionName(funcDecl, enclosingType);

		// A deleted declaration exists to make a call illegal, and Go has no way to say that of one
		// member. Writing the signature would do the opposite of what it asks for.
		if (funcDecl.Definition == FunctionDefinition.Deleted)
		{
			WriteInexpressible(code, $"{name} is deleted: Go cannot refuse a call");
			return;
		}

		// A defaulted declaration is one the language supplies. Go supplies it to every type at once,
		// as the zero value, rather than to a type that asks.
		if (funcDecl.Definition == FunctionDefinition.Defaulted)
		{
			WriteInexpressible(code, $"{name} is defaulted: Go gives every type a zero value instead");
			return;
		}

		// A declaration with no definition is a requirement, which only an interface can hold: there
		// is nowhere on a struct for one to be implemented.
		if (!insideInterface && funcDecl.IsAbstract)
		{
			WriteInexpressible(code, $"{name} has no body: only an interface may require one");
			return;
		}

		HashSet<string> enclosingParameters = writtenDownParameters;
		if (WritesTypeParametersDown(funcDecl, enclosingType))
		{
			WriteTypeParametersDown(funcDecl.TypeParameters, code);
			writtenDownParameters = [.. enclosingParameters, .. funcDecl.TypeParameters.Select(parameter => parameter.Name)];
		}

		try
		{
			GenerateFunctionShape(funcDecl, name, code, enclosingType);
		}
		finally
		{
			writtenDownParameters = enclosingParameters;
		}
	}

	/// <summary>
	/// Reports whether a function's type parameters are written down rather than written.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	/// <returns>True for a method or an interface method that has type parameters.</returns>
	/// <remarks>
	/// Go has generic functions and generic types, and no generic methods: <c>func (self *Box)
	/// Get[V any]()</c> is "method must have no type parameters", and an interface method is refused
	/// the same way. Such a method is treated the way a generic type is: the parameters are written
	/// down and every mention of them is <c>any</c> (issue #241). A constructor has a type but no
	/// receiver, because it becomes the free <c>New</c> function, so it keeps its parameters.
	/// </remarks>
	private bool WritesTypeParametersDown(FunctionDeclaration funcDecl, string? enclosingType) =>
		funcDecl.TypeParameters.Count > 0
		&& (insideInterface || (enclosingType is not null && funcDecl.Kind != FunctionKind.Constructor));

	/// <summary>
	/// Emits a function's signature and, outside an interface, its receiver and body.
	/// </summary>
	/// <param name="funcDecl">The declaration to emit.</param>
	/// <param name="name">The name it is written under.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	private void GenerateFunctionShape(FunctionDeclaration funcDecl, string name, CodeBlocker code, string? enclosingType)
	{
		if (insideInterface)
		{
			WriteSignature(funcDecl, name, code, enclosingType);
			code.WriteLine();
			return;
		}

		WriteExportNote(name, funcDecl.Visibility, code);

		code.Write("func ");
		WriteReceiver(funcDecl, enclosingType, code);
		WriteSignature(funcDecl, name, code, enclosingType);

		// The line is left open, so the scope's brace lands on it: Go braces hang, and gofmt will not
		// have them anywhere else.
		code.Write(" ");

		PushStaticTypeScope(funcDecl);
		try
		{
			using Scope body = new(code);

			if (funcDecl.Kind == FunctionKind.Constructor)
			{
				WriteConstructorBody(funcDecl, enclosingType, code);
				return;
			}

			WriteBody(funcDecl.Body, code);
		}
		finally
		{
			PopStaticTypeScope();
		}
	}

	/// <summary>
	/// Writes a function's name, its parameters and what it answers with.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="name">The name it is written under.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	private void WriteSignature(FunctionDeclaration funcDecl, string name, CodeBlocker code, string? enclosingType)
	{
		string typeParameters = WritesTypeParametersDown(funcDecl, enclosingType) ? string.Empty : SpellTypeParameters(funcDecl.TypeParameters);
		code.Write($"{name}{typeParameters}(");
		GenerateParameterList(funcDecl.Parameters, code);
		code.Write(")");

		if (SpellResult(funcDecl, enclosingType) is string result && result.Length > 0)
		{
			code.Write($" {result}");
		}
	}

	/// <summary>
	/// Spells a function's own type parameters, or nothing when it has none.
	/// </summary>
	/// <param name="parameters">The function's type parameters.</param>
	/// <returns>Something like <c>[T Ordered]</c>, or an empty string.</returns>
	/// <remarks>
	/// A Go type parameter is constrained by an interface, and every one of them is constrained by
	/// something: <c>any</c> is the interface that asks for nothing, and is what a parameter with
	/// no requirement gets. Several requirements become an interface written in place, which is
	/// Go's own way of combining them.
	/// <para>
	/// Only <see cref="TypeConstraintKind.Implements"/> maps, and it maps exactly. The other three
	/// are not things Go says about a type parameter at all, so they are written down beside the
	/// declaration instead.
	/// </para>
	/// </remarks>
	private string SpellTypeParameters(IEnumerable<TypeParameter> parameters)
	{
		string[] declared = [.. parameters.Select(SpellOneTypeParameter)];

		return declared.Length == 0 ? string.Empty : $"[{string.Join(", ", declared)}]";
	}

	private string SpellOneTypeParameter(TypeParameter parameter)
	{
		string[] required =
		[
			.. parameter.Constraints
				.Where(constraint => constraint.Kind == TypeConstraintKind.Implements)
				.Select(constraint => SpellType(constraint.Type ?? new TypeReference(AnyConstraint))),
		];

		string constraint = required.Length switch
		{
			0 => AnyConstraint,
			1 => required[0],
			_ => $"interface{{ {string.Join("; ", required)} }}",
		};

		return $"{parameter.Name} {constraint}";
	}

	/// <summary>
	/// Spells what a function answers with, or nothing when it answers nothing.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	/// <returns>The result type, or an empty string.</returns>
	/// <remarks>
	/// A constructor answers the type it builds, which the declaration does not carry — it is named
	/// after the type rather than typed by it, the same as everywhere else in the AST.
	/// </remarks>
	private string SpellResult(FunctionDeclaration funcDecl, string? enclosingType) =>
		funcDecl.Kind == FunctionKind.Constructor && enclosingType is not null
			? enclosingType
			: SpellType(funcDecl.ReturnType ?? new TypeReference("void"));

	/// <summary>
	/// Writes the instance a method is called on, when it is called on one.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	/// <param name="code">The writer to emit into.</param>
	private static void WriteReceiver(FunctionDeclaration funcDecl, string? enclosingType, CodeBlocker code)
	{
		if (!TakesReceiver(funcDecl, enclosingType))
		{
			return;
		}

		code.Write($"({ReceiverName} {(funcDecl.IsReadOnly ? string.Empty : "*")}{enclosingType}) ");
	}

	/// <summary>
	/// Reports whether a declaration is called on an instance.
	/// </summary>
	/// <param name="funcDecl">The declaration to test.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	/// <returns>True when it takes a receiver.</returns>
	/// <remarks>
	/// A friend is declared beside the type rather than as a member of it and names every operand
	/// itself, so it is a function of the type's name rather than a method on it.
	/// </remarks>
	private static bool TakesReceiver(FunctionDeclaration funcDecl, string? enclosingType) =>
		enclosingType is not null && !funcDecl.IsStatic && !funcDecl.IsFriend && funcDecl.Kind != FunctionKind.Constructor;

	/// <summary>
	/// Spells the name a declaration is written under.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	/// <returns>The name as Go writes it.</returns>
	/// <remarks>
	/// A constructor is <c>New<i>Type</i></c>, which is a convention rather than a keyword — Go has
	/// no constructors, and a function answering the type is what every package writes instead.
	/// <para>
	/// A member with no receiver has nothing to scope its name, so the type's name becomes part of
	/// it. That is a rename, which this generator otherwise refuses to do, and it is forced: there is
	/// no <c>Point.zero</c> in Go for a reference to have named in the first place.
	/// </para>
	/// </remarks>
	private string SpellFunctionName(FunctionDeclaration funcDecl, string? enclosingType)
	{
		string bare = funcDecl.Kind switch
		{
			FunctionKind.Constructor => $"New{enclosingType ?? UnnamedType}",
			FunctionKind.Destructor => CloseName,
			FunctionKind.Operator => OperatorName(funcDecl),
			FunctionKind.ConversionOperator => ConversionName(funcDecl.ReturnType),
			_ => funcDecl.Name ?? UnnamedMember,
		};

		return funcDecl.Kind != FunctionKind.Constructor
			&& enclosingType is not null
			&& !TakesReceiver(funcDecl, enclosingType)
			? Join(enclosingType, bare)
			: EscapeIdentifier(bare);
	}

	/// <summary>
	/// Names an operator, which Go cannot overload and so must call something.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <returns>The method name.</returns>
	/// <remarks>
	/// A declaration with no operand beside the instance is the unary reading of its symbol, which is
	/// the only thing that tells <c>-a</c> from <c>a - b</c>. A friend names its first operand itself,
	/// so for one the unary reading is a single declared parameter.
	/// </remarks>
	private static string OperatorName(FunctionDeclaration funcDecl)
	{
		string symbol = funcDecl.Name ?? string.Empty;

		if (funcDecl.Parameters.Count == (funcDecl.IsFriend ? 1 : 0) && UnaryOperatorNames.TryGetValue(symbol, out string? unary))
		{
			return unary;
		}

		return OperatorNames.TryGetValue(symbol, out string? word) ? word : $"Operator{Identifier(symbol)}";
	}

	/// <summary>
	/// Names a conversion, which Go cannot declare and so writes as a method.
	/// </summary>
	/// <param name="target">The type being converted to.</param>
	/// <returns>The method name.</returns>
	/// <remarks>
	/// A conversion to a string is <c>String</c>, which is not a naming convention but the method
	/// <c>fmt.Stringer</c> asks for: a type that has it is printed with it by everything in the
	/// standard library that prints anything. Every other conversion is <c>To<i>Type</i></c>, which
	/// is only a name.
	/// </remarks>
	private string ConversionName(TypeReference? target)
	{
		string spelled = SpellType(target ?? new TypeReference(UnknownTypeName));
		return string.Equals(spelled, StringTypeName, StringComparison.Ordinal)
			? "String"
			: $"To{Identifier(spelled)}";
	}

	/// <summary>
	/// Joins a type's name to a member's, as Go joins the words of a name.
	/// </summary>
	/// <param name="type">The type's name.</param>
	/// <param name="name">The member's name.</param>
	/// <returns>The joined name.</returns>
	private static string Join(string type, string name) =>
		name.Length == 0 ? type : $"{type}{char.ToUpperInvariant(name[0])}{name[1..]}";

	/// <summary>
	/// Keeps what Go will accept in an identifier, and capitalises what is left.
	/// </summary>
	/// <param name="text">The text to fold.</param>
	/// <returns>The text as a word of a name.</returns>
	private static string Identifier(string text)
	{
		string kept = string.Concat(text.Where(character => char.IsLetterOrDigit(character) || character == '_'));
		return kept.Length == 0 ? string.Empty : $"{char.ToUpperInvariant(kept[0])}{kept[1..]}";
	}

	/// <summary>
	/// Writes what a constructor builds.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="enclosingType">The type being built.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A Go value is built by a composite literal naming the fields it does not want the zero of, so
	/// the initialiser list is the whole of the constructor rather than a preamble to it. An
	/// initialiser list with nothing in it needs no fallback: the literal with no fields is the zero
	/// value, which every Go type has and which is exactly what a constructor with nothing to build
	/// from was asking for.
	/// </remarks>
	private void WriteConstructorBody(FunctionDeclaration funcDecl, string? enclosingType, CodeBlocker code)
	{
		WriteBody(funcDecl.Body, code);

		ConstructionExpression value = new(new TypeReference(enclosingType ?? UnnamedType));
		foreach (MemberInitialiser initialiser in funcDecl.Initialisers)
		{
			value.Arguments.Add(initialiser);
		}

		// A field the declaration gave a starting value, and this constructor did not set, starts
		// at that value rather than at its zero, as it would in every other target.
		foreach (MemberInitialiser field in _instanceFieldDefaults
			.Where(field => !funcDecl.Initialisers.Any(initialiser => initialiser.Name == field.Name)))
		{
			value.Arguments.Add(new MemberInitialiser(string.IsNullOrEmpty(field.Name) ? UnnamedMember : field.Name, (Expression)field.Value!.DeepClone()));
		}

		code.Write("return ");
		GenerateConstructionExpression(value, code);
		EndStatement(code);
	}

	/// <summary>
	/// Writes a function's statements.
	/// </summary>
	/// <param name="statements">The statements to write.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteBody(IEnumerable<AstNode> statements, CodeBlocker code)
	{
		bodyDepth++;
		try
		{
			foreach (AstNode statement in statements)
			{
				GenerateInternal(statement, code);
			}
		}
		finally
		{
			bodyDepth--;
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A parameter's default value is written beside it as a comment. Go has no default arguments,
	/// so the caller has to pass one — and the value the declaration chose is exactly what they need
	/// in order to pass the same thing.
	/// </remarks>
	protected override void GenerateParameter(Parameter parameter, CodeBlocker code, int position)
	{
		Ensure.NotNull(parameter);
		Ensure.NotNull(code);

		code.Write($"{EscapeIdentifier(parameter.Name ?? $"param{position}")} ");
		code.Write(SpellType(parameter.Type ?? new TypeReference(UnknownTypeName)));

		AppendDefaultValueComment(parameter, code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <c>:=</c> where the declaration says its type is to be inferred and gives a value to infer it
	/// from, and <c>var</c> otherwise. A <c>var</c> with no value is not an omission: Go starts it at
	/// its type's zero, which is the whole of what the declaration said.
	/// <para>
	/// <see cref="VariableDeclaration.IsConstant"/> is a <c>const</c> only where Go can hold one.
	/// A Go constant is a number, a string or a boolean the compiler worked out — never a struct, a
	/// slice or anything built while running — so a declaration that starts at one of those is a
	/// <c>var</c> with a note, rather than a <c>const</c> the compiler refuses.
	/// </para>
	/// <para>
	/// A local is followed by <c>_ = name</c>, the same as the entry point's <c>args</c>: Go refuses a
	/// local nothing reads, and a body is free to declare one it never reads or only assigns to. The
	/// line is written after every local rather than only the unread ones, because whether a later
	/// statement reads the name is not something the generator can tell from the text it writes.
	/// A package-level declaration gets none, since Go allows an unread one there and refuses a
	/// statement outside a function.
	/// </para>
	/// </remarks>
	protected override void GenerateVariableDeclaration(VariableDeclaration varDecl, CodeBlocker code)
	{
		Ensure.NotNull(varDecl);
		Ensure.NotNull(code);

		WriteVariableDeclaration(varDecl, code);

		if (bodyDepth > 0)
		{
			code.WriteLine($"_ = {EscapeIdentifier(varDecl.Name)}");
		}
	}

	/// <summary>
	/// Writes a variable declaration itself, without what keeps Go from refusing it as unread.
	/// </summary>
	/// <param name="varDecl">The declaration to emit.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteVariableDeclaration(VariableDeclaration varDecl, CodeBlocker code)
	{
		RegisterStaticType(varDecl);

		// A typeless list has no type of its own for `:=` to infer, so a declaration it initialises
		// keeps the one it was given (#447).
		bool inferred = InfersType(varDecl) || varDecl.Type is null;

		// With no type at all there is nothing to say for it, and `:=` cannot infer one from a list.
		if (inferred && varDecl.Type is null && IsTypelessList(varDecl.InitialValue))
		{
			WriteInexpressible(code, $"{varDecl.Name}: Go infers no type for a list without one, and nothing here says one");
			inferred = false;
		}

		// `:=` gives an untyped constant Go's default type, so a long or a float would come out an
		// `int` or a `float64` — and Go never converts between those implicitly. Such a declaration
		// says its width instead, the same as one that was given a type.
		TypeReference? width = inferred && varDecl.InitialValue is not null ? InferredLiteralWidth(varDecl.InitialValue) : null;
		if (width is not null)
		{
			inferred = false;
		}

		TypeReference type = width ?? varDecl.Type ?? new TypeReference(UnknownTypeName);

		// A declaration that says its type is the third statement a conditional can be lowered into,
		// and the only one that knows what the branches are: `var x T` first, then the choice
		// assigning to it. Without this the expression form would have to name a type nobody gave it.
		if (!inferred && varDecl.InitialValue is ConditionalExpression chosen)
		{
			code.Write($"var {EscapeIdentifier(varDecl.Name)} {SpellType(type)}");
			EndStatement(code);

			WriteConditionalBranch(chosen, code, bothArms: true, branch =>
			{
				code.Write($"{EscapeIdentifier(varDecl.Name)} = ");
				GenerateInternal(branch, code);
				EndStatement(code);
			});

			return;
		}

		// The short form declares a variable, so it is not open to a constant — which is the one
		// reason the decision has to be made before the keyword is written rather than with it. It is
		// a statement, too, so a package-level variable takes `var x = v` instead.
		if (!IsModuleVariable(varDecl) && inferred && varDecl.InitialValue is not null && !IsConstant(varDecl.IsConstant, varDecl.InitialValue))
		{
			code.Write($"{EscapeIdentifier(varDecl.Name)} := ");
			GenerateInternal(varDecl.InitialValue, code);
			EndStatement(code);
			return;
		}

		WriteStorageKeyword(varDecl.Name, varDecl.IsConstant, varDecl.InitialValue, code);
		code.Write(EscapeIdentifier(varDecl.Name));

		if (!inferred || varDecl.InitialValue is null)
		{
			code.Write($" {SpellType(type)}");
		}

		if (varDecl.InitialValue is not null)
		{
			code.Write(" = ");
			WriteInitialValue(type, varDecl.InitialValue, code);
		}

		EndStatement(code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A package-level <c>var</c> or <c>const</c>. A field of a struct never reaches here: the struct
	/// writes its own, so that their columns line up.
	/// </remarks>
	protected override void GenerateFieldDeclaration(FieldDeclaration field, CodeBlocker code)
	{
		Ensure.NotNull(field);
		Ensure.NotNull(code);

		if (insideInterface)
		{
			WritePreamble(field, code, PreambleSite.Field);
			WriteInexpressible(code, $"{field.Name}: a Go interface holds methods, so a constant belongs to what implements it");
			return;
		}

		WriteStorage(EscapeIdentifier(field.Name ?? UnnamedMember), field, code);
	}

	/// <summary>
	/// Writes a field as the package-level declaration Go holds one in.
	/// </summary>
	/// <param name="name">The name it is written under.</param>
	/// <param name="field">The declaration to emit.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteStorage(string name, FieldDeclaration field, CodeBlocker code)
	{
		WritePreamble(field, code, PreambleSite.Field);
		WriteExportNote(name, field.Visibility, code);

		TypeReference type = field.Type ?? new TypeReference(UnknownTypeName);

		WriteStorageKeyword(name, field.IsConstant, field.InitialValue, code);
		code.Write($"{name} {SpellType(type)}");

		if (field.InitialValue is not null)
		{
			code.Write(" = ");
			WriteInitialValue(type, field.InitialValue, code);
		}

		EndStatement(code);
	}

	/// <summary>
	/// Writes <c>const</c> or <c>var</c>, saying so first where the declaration asked for the one Go
	/// cannot give.
	/// </summary>
	/// <param name="name">The name being declared.</param>
	/// <param name="wanted">Whether the declaration says its value never changes.</param>
	/// <param name="value">What it starts at.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteStorageKeyword(string? name, bool wanted, AstNode? value, CodeBlocker code)
	{
		bool constant = IsConstant(wanted, value);

		if (wanted && !constant)
		{
			WriteInexpressible(code, $"{name} is constant: a Go const is a number, a string or a bool, so this is a var");
		}

		code.Write(constant ? "const " : "var ");
	}

	/// <summary>
	/// Reports whether a declaration is written as a <c>const</c>.
	/// </summary>
	/// <param name="wanted">Whether the declaration says its value never changes.</param>
	/// <param name="value">What it starts at.</param>
	/// <returns>True when Go will hold it as a constant.</returns>
	/// <remarks>
	/// NaN, the infinities and negative zero are the numbers that are not: Go has no constant spelling
	/// for them, and <c>math.NaN()</c>, <c>math.Inf(1)</c> and <c>math.Copysign(0, -1)</c> are calls,
	/// which a <c>const</c> cannot hold.
	/// </remarks>
	private static bool IsConstant(bool wanted, AstNode? value) =>
		wanted && IsCompileTimeValue(value) && !IsCall(value);

	/// <summary>
	/// Reports whether a value is a floating-point literal Go can only write as a <c>math</c> call.
	/// </summary>
	/// <param name="value">The value to test.</param>
	/// <returns>True when it is.</returns>
	private static bool IsCall(AstNode? value) => value switch
	{
		LiteralExpression<double> literal => IsCalledFor(literal.Value),
		LiteralExpression<float> literal => IsCalledFor(literal.Value),
		_ => false,
	};

	/// <summary>
	/// Reports whether Go can only write a floating-point value as a <c>math</c> call.
	/// </summary>
	/// <param name="value">The value, widened to a double when it is a float.</param>
	/// <returns>True when it is NaN, an infinity or negative zero.</returns>
	private static bool IsCalledFor(double value) =>
		!double.IsFinite(value) || IsNegativeZero(value);

	/// <summary>
	/// Reports whether a value is negative zero.
	/// </summary>
	/// <param name="value">The value to test.</param>
	/// <returns>True when its bits are negative zero's.</returns>
	/// <remarks>
	/// Compared by bits, because <c>-0.0 == 0.0</c> is true and the sign is the whole point.
	/// </remarks>
	private static bool IsNegativeZero(double value) =>
		BitConverter.DoubleToInt64Bits(value) == BitConverter.DoubleToInt64Bits(double.NegativeZero);

	/// <summary>
	/// Writes what a declaration starts at, giving a bare list the declaration's own type.
	/// </summary>
	/// <param name="declared">The declared type.</param>
	/// <param name="value">The value to write.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// This is the one place Go asks for the opposite of what C does. A composite literal carries its
	/// type, and the only place an untyped one is allowed is inside another — so a list standing as
	/// an initialiser is given the type the declaration already said, where C had to take one away.
	/// </remarks>
	private void WriteInitialValue(TypeReference declared, AstNode value, CodeBlocker code)
	{
		if (value is ConstructionExpression { Type: null })
		{
			code.Write(SpellType(declared));
		}

		GenerateWidenedTo(value, declared, code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Go converts no number to another on its own, so <c>a + b</c> on an <c>int64</c> and an
	/// <c>int</c>, or a <c>float64</c> initialised from an <c>int</c>, does not compile (#238).
	/// </remarks>
	protected override bool WidensNumbersExplicitly => true;

	/// <inheritdoc/>
	/// <remarks>
	/// A conversion, <c>float64(b)</c>. A number literal is left as it is: Go's literals are untyped
	/// constants, which take the type they meet.
	/// </remarks>
	protected override void WriteWidened(Expression value, TypeReference wider, CodeBlocker code)
	{
		Ensure.NotNull(value);
		Ensure.NotNull(wider);
		Ensure.NotNull(code);

		if (value is LiteralExpression<int> or LiteralExpression<long> or LiteralExpression<float> or LiteralExpression<double>)
		{
			GenerateInternal(value, code);
			return;
		}

		code.Write($"{SpellType(wider)}(");
		GenerateInternal(value, code);
		code.Write(")");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A named type and a block of constants, which is what Go has in place of an enumeration. The
	/// constants are at package scope, so each is prefixed with the type's name the way C's are and
	/// for the same reason: two enumerations with a <c>None</c> each would otherwise be one
	/// redeclaration.
	/// <para>
	/// A member with no value of its own is <c>iota</c> while nothing has interrupted the count, and
	/// the one before it plus one once something has. That is not a flourish: Go continues a
	/// <c>const</c> block by repeating the previous line's expression, which is right while the
	/// expression mentions <c>iota</c> and gives every later member the same value once one has said
	/// a number. Naming the previous constant says what C says — that an unvalued member is the one
	/// before it plus one — in the one way that stays true.
	/// </para>
	/// </remarks>
	protected override void GenerateEnumDeclaration(EnumDeclaration enumDecl, CodeBlocker code)
	{
		Ensure.NotNull(enumDecl);
		Ensure.NotNull(code);

		string name = enumDecl.Name ?? UnnamedType;

		WritePreamble(enumDecl, code, PreambleSite.Enum);
		WriteExportNote(name, enumDecl.Visibility, code);
		code.WriteLine($"type {name} {SpellType(enumDecl.UnderlyingType ?? new TypeReference("int"))}");

		if (enumDecl.Members.Count == 0)
		{
			return;
		}

		code.NewLine();
		code.Write("const ");

		using ParenScope block = new(code);
		WriteAligned([.. EnumMembers(enumDecl, name)], code);
	}

	/// <summary>
	/// Gives the constants an enumeration declares, in the order they are written.
	/// </summary>
	/// <param name="enumDecl">The declaration being emitted.</param>
	/// <param name="name">The type's name.</param>
	/// <returns>One line per member.</returns>
	private static IEnumerable<AlignedLine> EnumMembers(EnumDeclaration enumDecl, string name)
	{
		string? previous = null;
		bool counting = true;

		foreach (EnumMember member in enumDecl.Members)
		{
			string constant = Prefixed(name, member.Name ?? UnnamedMember);
			string value;

			if (member.Value is not null)
			{
				value = $"{name} = {RenameSiblingMembers(enumDecl, member.Value, sibling => Prefixed(name, sibling))}";
				counting = false;
			}
			else if (previous is null)
			{
				value = $"{name} = iota";
			}
			else
			{
				// While iota is still counting, saying nothing is what continues it.
				value = counting ? string.Empty : $"{name} = {previous} + 1";
			}

			yield return new AlignedLine([], constant, value);
			previous = constant;
		}
	}

	/// <summary>
	/// Gives a constant the enumeration's name, unless it already carries it.
	/// </summary>
	/// <param name="name">The enumeration's name.</param>
	/// <param name="member">The member's name.</param>
	/// <returns>The constant's name.</returns>
	/// <remarks>
	/// The one thing already prefixed is a member somebody prefixed by hand, and prefixing it again
	/// would give them a <c>ColourColourRed</c> for having anticipated this.
	/// </remarks>
	private static string Prefixed(string name, string member) =>
		member.StartsWith(name, StringComparison.Ordinal) ? member : Join(name, member);

	/// <inheritdoc/>
	/// <remarks>
	/// A type alias, which is what <c>=</c> makes it: <c>type Origin = Point</c> is a second name for
	/// one type, where <c>type Origin Point</c> would be a second type with the same shape.
	/// </remarks>
	protected override void GenerateUsingAlias(UsingAlias usingAlias, CodeBlocker code)
	{
		Ensure.NotNull(usingAlias);
		Ensure.NotNull(code);

		WritePreamble(usingAlias, code, PreambleSite.Type);
		WriteExportNote(usingAlias.Name, usingAlias.Visibility, code);
		code.Write($"type {usingAlias.Name} = {SpellType(usingAlias.AliasedType ?? new TypeReference(UnknownTypeName))}");
		EndStatement(code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Go has no <c>static_assert</c>, and it has something that works as one. The keys of a map
	/// literal must be distinct, and a key that is a constant is checked while compiling — so a
	/// literal holding <c>false</c> and the condition holds two keys when the condition is true and
	/// the same key twice when it is false, which is a compile error naming the duplicate.
	/// <para>
	/// It needs no import, no build tag and no generics, and it fails at the line that made the
	/// promise. What it does need is a condition Go can evaluate while compiling, which is what a
	/// compile-time assertion means everywhere.
	/// </para>
	/// </remarks>
	protected override void GenerateCompileTimeAssertion(CompileTimeAssertion assertion, CodeBlocker code)
	{
		Ensure.NotNull(assertion);
		Ensure.NotNull(code);

		if (assertion.Message is string message)
		{
			WriteComment(code, CommentPrefix, message);
		}

		WriteComment(code, CommentPrefix, "A false condition repeats the false key, which Go refuses to compile.");
		code.Write($"var _ = map[bool]struct{{}}{{false: {{}}, {assertion.Condition ?? "false"}: {{}}}}");
		EndStatement(code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Go is the one target here with no conditional expression at all. The C family has <c>?:</c>,
	/// Python spells the same thing with its operands reordered, and Rust makes <c>if</c> an
	/// expression — Go's <c>if</c> is a statement and yields nothing, so there is nothing to spell
	/// this as in the place it stands.
	/// <para>
	/// So it is lowered to the statement around it, which is what anybody writing Go by hand does:
	/// <c>if cond { return a }</c> followed by <c>return b</c>. That is exact rather than merely
	/// close — only the branch taken is evaluated, the same as a ternary — and, unlike every
	/// expression form Go has, it needs nobody to name the branches' type.
	/// </para>
	/// </remarks>
	protected override void GenerateReturnStatement(ReturnStatement returnStmt, CodeBlocker code)
	{
		Ensure.NotNull(returnStmt);
		Ensure.NotNull(code);

		if (returnStmt.Expression is not ConditionalExpression conditional)
		{
			base.GenerateReturnStatement(returnStmt, code);
			return;
		}

		// One arm: a return leaves the statement, so the second branch is what follows rather than
		// what an else holds.
		WriteConditionalBranch(conditional, code, bothArms: false, branch =>
		{
			code.Write("return ");
			GenerateInternal(branch, code);
			EndStatement(code);
		});
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The same lowering <see cref="GenerateReturnStatement"/> does, in the other statement that can
	/// hold a choice between two values. Here it needs both arms, since falling through would leave
	/// the target holding what it held before rather than the other branch.
	/// <para>
	/// <c>&amp;=</c>, <c>|=</c> and <c>^=</c> on booleans are written <c>x = x &amp;&amp; y</c> and the
	/// like through <see cref="GenerateBinary"/>, since Go has no boolean compound assignment.
	/// </para>
	/// </remarks>
	protected override void GenerateAssignmentStatement(AssignmentStatement assignment, CodeBlocker code)
	{
		Ensure.NotNull(assignment);
		Ensure.NotNull(code);

		if (BitwiseOperatorOf(assignment.Operator) is BinaryOperator bitwise
			&& assignment.Value is not ConditionalExpression
			&& IsBooleanBitwise(bitwise, assignment.Target, assignment.Value))
		{
			GenerateInternal(assignment.Target, code);
			code.Write($" {GetAssignmentOperator(AssignmentOperator.Assign)} ");
			GenerateBinary(new BinaryExpression(assignment.Target, bitwise, assignment.Value), code);
			EndStatement(code);
			return;
		}

		if (assignment.Value is not ConditionalExpression conditional)
		{
			base.GenerateAssignmentStatement(assignment, code);
			return;
		}

		WriteConditionalBranch(conditional, code, bothArms: true, branch =>
		{
			GenerateInternal(assignment.Target, code);
			code.Write($" {GetAssignmentOperator(assignment.Operator)} ");
			GenerateInternal(branch, code);
			EndStatement(code);
		});
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Go defines <c>&amp;</c>, <c>|</c> and <c>^</c> on integers only, so on two booleans they fail to
	/// build with "operator ^ not defined on a (variable of type bool)" (#268). <c>^</c> is written
	/// <c>!=</c>. <c>&amp;</c> and <c>|</c> are written <c>&amp;&amp;</c> and <c>||</c>, which agree
	/// with them except that they skip the right side, so when that side holds a call they are written
	/// as a function literal applied to both, which evaluates each side once and in order.
	/// </remarks>
	protected override void GenerateBinary(BinaryExpression binary, CodeBlocker code)
	{
		Ensure.NotNull(binary);
		Ensure.NotNull(code);

		if (TryWriteConvertedJoin(binary, code, (operand, type) =>
		{
			code.Write(IsRune(type) ? "string(" : "fmt.Sprint(");
			GenerateInternal(operand, code);
			code.Write(")");
		}))
		{
			return;
		}

		if (!IsBooleanBitwise(binary.Operator, binary.Left, binary.Right))
		{
			base.GenerateBinary(binary, code);
			return;
		}

		if (BooleanBitwiseSpelling(binary) is string spelling)
		{
			GenerateBinaryExpression(binary, code, spelling);
			return;
		}

		string logical = binary.Operator == BinaryOperator.BitwiseAnd ? "&&" : "||";
		code.Write($"func(l, r bool) bool {{ return l {logical} r }}(");
		GenerateInternal(binary.Left, code);
		code.Write(", ");
		GenerateInternal(binary.Right, code);
		code.Write(")");
	}

	/// <summary>
	/// Reports whether a type is the AST's <c>char</c>, which Go spells <c>rune</c>.
	/// </summary>
	/// <param name="type">The type to test.</param>
	/// <returns>True for a plain <c>char</c>.</returns>
	/// <remarks>
	/// <c>fmt.Sprint</c> prints a rune as its number, so a join converts one with <c>string(…)</c>,
	/// which gives the character.
	/// </remarks>
	private static bool IsRune(TypeReference type) =>
		type is { IsArray: false } && string.Equals(type.Name, "char", StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// Spells a bitwise operator on two booleans as the Go operator that means the same.
	/// </summary>
	/// <param name="binary">The expression, whose operands are both known to be <c>bool</c>.</param>
	/// <returns>
	/// <c>!=</c> for <c>^</c>; <c>&amp;&amp;</c> or <c>||</c> for <c>&amp;</c> or <c>|</c> when the right
	/// side holds no call, so skipping it changes nothing; otherwise null.
	/// </returns>
	private static string? BooleanBitwiseSpelling(BinaryExpression binary) => binary.Operator switch
	{
		BinaryOperator.BitwiseXor => "!=",
		_ when SelfAndDescendants(binary.Right).OfType<CallExpression>().Any() => null,
		BinaryOperator.BitwiseAnd => "&&",
		_ => "||",
	};

	private void WriteConditionalBranch(
		ConditionalExpression conditional,
		CodeBlocker code,
		bool bothArms,
		Action<AstNode> writeLeaf)
	{
		WriteChoice(conditional, code, bothArms, branch =>
		{
			if (branch is ConditionalExpression nested)
			{
				WriteConditionalBranch(nested, code, bothArms, writeLeaf);
			}
			else
			{
				writeLeaf(branch);
			}
		});
	}

	/// <summary>
	/// Writes a conditional as the <c>if</c> Go has in place of it.
	/// </summary>
	/// <param name="conditional">The expression being lowered.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="bothArms">
	/// Whether the second branch needs an <c>else</c> to hold it, or is simply what comes next —
	/// which it is when the first branch left the statement.
	/// </param>
	/// <param name="writeArm">How to write one branch once it has been chosen.</param>
	/// <remarks>
	/// The braces are written out rather than opened as a scope because of Go's semicolon insertion:
	/// a line break between <c>}</c> and <c>else</c> ends the statement, so the two have to share a
	/// line and nothing that writes a closing brace on its own can be used.
	/// </remarks>
	private void WriteChoice(
		ConditionalExpression conditional,
		CodeBlocker code,
		bool bothArms,
		Action<AstNode> writeArm)
	{
		code.Write("if ");
		WriteCondition(conditional.Condition, code);
		code.WriteLine(" {");

		code.Indent();
		writeArm(conditional.WhenTrue);
		code.Outdent();

		if (!bothArms)
		{
			code.WriteLine("}");
			writeArm(conditional.WhenFalse);
			return;
		}

		code.WriteLine("} else {");
		code.Indent();
		writeArm(conditional.WhenFalse);
		code.Outdent();
		code.WriteLine("}");
	}

	/// <summary>
	/// Writes the expression an <c>if</c> tests, without the parentheses every other position keeps.
	/// </summary>
	/// <param name="condition">The expression to write.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// The AST carries no operator precedence, so an operator applied to operands is parenthesised
	/// wherever it stands — and <c>gofmt</c> removes exactly those parentheses from the clause of an
	/// <c>if</c>, a <c>for</c> or a <c>switch</c> and nowhere else. This is the one place this
	/// generator writes such a clause, so it is the one place the parentheses are left off.
	/// <para>
	/// Only the outermost pair: <c>gofmt</c> takes no view on the ones inside, which are what make
	/// the expression unambiguous in the first place.
	/// </para>
	/// <para>
	/// Taking that pair off exposes the operands to the clause, and a struct literal is the one operand
	/// that cannot stand there: Go reads <c>Point{</c> in the header of an <c>if</c> as the start of
	/// the block, so <c>if p == Point{1, 2} {</c> is a syntax error. The language's own answer is to
	/// parenthesise the literal, which <c>gofmt</c> keeps, so <see cref="WriteConditionOperand"/> does.
	/// </para>
	/// </remarks>
	private void WriteCondition(AstNode condition, CodeBlocker code)
	{
		switch (condition)
		{
			case BinaryExpression binary when !IsBooleanBitwise(binary.Operator, binary.Left, binary.Right):
				// The operands meet at the wider of their types, as GenerateBinary widens them
				// everywhere else (#395). A shift's count is not such an operand, and a logical
				// operator's operands are booleans.
				TypeReference? common = binary.Operator is BinaryOperator.LeftShift or BinaryOperator.RightShift
					or BinaryOperator.LogicalAnd or BinaryOperator.LogicalOr
					? null
					: Promoted(StaticType(binary.Left), StaticType(binary.Right));
				WriteWidenedConditionOperand(binary.Left, common, code);
				code.Write($" {GetOperatorSpelling(binary.Operator)} ");
				WriteWidenedConditionOperand(binary.Right, common, code);
				return;

			case BinaryExpression binary when BooleanBitwiseSpelling(binary) is string spelling:
				WriteConditionOperand(binary.Left, code);
				code.Write($" {spelling} ");
				WriteConditionOperand(binary.Right, code);
				return;

			case UnaryExpression unary:
				code.Write(GetUnaryOperatorSpelling(unary.Operator));
				WriteConditionOperand(unary.Operand, code);
				return;

			default:
				WriteConditionOperand(condition, code);
				return;
		}
	}

	/// <summary>
	/// Writes one operand of a comparison an <c>if</c> tests, converted to the type it meets the other
	/// operand at when it is the narrower number.
	/// </summary>
	/// <param name="operand">The operand to write.</param>
	/// <param name="common">The type the two operands meet at, or null where they are not widened.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A struct literal is never a number, so it is never converted, and is left to
	/// <see cref="WriteConditionOperand"/>, which parenthesises it.
	/// </remarks>
	private void WriteWidenedConditionOperand(AstNode operand, TypeReference? common, CodeBlocker code)
	{
		if (common is not null && !StartsWithCompositeLiteral(operand))
		{
			GenerateWidenedTo(operand, common, code);
			return;
		}

		WriteConditionOperand(operand, code);
	}

	/// <summary>
	/// Writes one operand of the expression an <c>if</c> tests, parenthesising a struct literal so the
	/// clause does not end at its opening brace.
	/// </summary>
	/// <param name="operand">The operand to write.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A struct literal stands in the clause just as much when it is the receiver of a call, so
	/// <c>if Point{1, 2}.Len() &gt; 0 {</c> ends the clause at the same brace (issue #185). A call
	/// whose receiver chain starts at one is therefore written here rather than by the shared call
	/// emitter, with the receiver going back through this method: <c>(Point{1, 2}).Len()</c>.
	/// </remarks>
	private void WriteConditionOperand(AstNode operand, CodeBlocker code)
	{
		switch (operand)
		{
			case ConstructionExpression construction when IsCompositeLiteral(construction):
				code.Write("(");
				GenerateInternal(operand, code);
				code.Write(")");
				return;

			case CallExpression { Receiver: not null } call when StartsWithCompositeLiteral(call.Receiver):
				WriteConditionOperand(call.Receiver, code);
				code.Write($".{SpellCallee(call.Callee)}(");
				GenerateArgumentList(call.Arguments, code);
				code.Write(")");
				return;

			default:
				GenerateInternal(operand, code);
				return;
		}
	}

	/// <summary>
	/// Whether an expression is a struct literal, or a chain of calls whose first receiver is one.
	/// </summary>
	/// <param name="expression">The expression to inspect.</param>
	/// <returns><see langword="true"/> if the expression's text would begin with a struct literal.</returns>
	private static bool StartsWithCompositeLiteral(AstNode expression) => expression switch
	{
		ConstructionExpression construction => IsCompositeLiteral(construction),
		CallExpression { Receiver: not null } call => StartsWithCompositeLiteral(call.Receiver),
		_ => false,
	};

	/// <inheritdoc/>
	/// <remarks>
	/// Where the statement around it could not take the lowering — nested inside another expression,
	/// or passed as an argument — what is left is a function literal called where it stands, which is
	/// the only expression Go has that can choose. It has to name what it answers with and the AST
	/// may not say, so the type is the conditional's own expected type if it has one, and otherwise is
	/// read off its branches — the wider of the two when both are numbers, since <c>1</c> fits a
	/// <c>float64</c> and <c>2.5</c> does not fit an <c>int</c> — and is <c>any</c> when neither says,
	/// which is what this generator writes wherever a type was never given.
	/// </remarks>
	protected override void GenerateConditionalExpression(ConditionalExpression conditional, CodeBlocker code)
	{
		Ensure.NotNull(conditional);
		Ensure.NotNull(code);

		TypeReference? branchType = StaticType(conditional);
		code.WriteLine($"func() {(branchType is null ? TypeMappings[UnknownTypeName] : SpellType(branchType))} {{");
		code.Indent();
		if (branchType is null)
		{
			WriteInexpressible(code, "conditional expression has no known type; using any");
		}

		WriteConditionalBranch(conditional, code, bothArms: false, branch =>
		{
			code.Write("return ");
			GenerateInternal(branch, code);
			EndStatement(code);
		});

		code.Outdent();
		code.Write("}()");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Three shapes, and which one is written depends on what the expression is rather than on where
	/// it stands: a construction naming its members is a composite literal, one with no type at all
	/// is a composite literal whose type the declaration around it supplies, and one naming a type
	/// and handing it exactly one value is a call — which in Go is a conversion, since that is what
	/// <c>int64(n)</c> is.
	/// <para>
	/// The argument count is what parts the last two, and it has to be: a conversion takes one
	/// operand and nothing else, so <c>Wrapper(1, 2)</c> is not a longer conversion but a compile
	/// error — <c>too many arguments in conversion to Wrapper</c>. A type handed two values
	/// positionally is the other kind of composite literal, the one that lists a struct's fields in
	/// declaration order, so anything but one argument is written in braces.
	/// </para>
	/// </remarks>
	protected override void GenerateConstructionExpression(ConstructionExpression construction, CodeBlocker code)
	{
		Ensure.NotNull(construction);
		Ensure.NotNull(code);

		if (construction.Type is null)
		{
			WriteElementList(construction, code, "{", "}", "{}");
			return;
		}

		string type = SpellType(construction.Type);

		if (IsCompositeLiteral(construction))
		{
			code.Write(type);
			WriteElementList(construction, code, "{", "}", "{}");
			return;
		}

		code.Write($"{type}(");
		GenerateInternal(construction.Arguments[0], code);
		code.Write(")");
	}

	/// <summary>
	/// Reports whether <see cref="GenerateConstructionExpression"/> writes a construction as a
	/// composite literal in braces rather than as a conversion in parentheses.
	/// </summary>
	/// <param name="construction">The construction to classify.</param>
	/// <returns>True when it is written with braces.</returns>
	private static bool IsCompositeLiteral(ConstructionExpression construction) =>
		construction.Type is null
		|| construction.Arguments.Count != 1
		|| construction.Arguments.Any(argument => argument is MemberInitialiser);

	/// <inheritdoc/>
	/// <remarks>
	/// Go's <c>main</c> takes no arguments and returns nothing, so a program that wants either
	/// reaches for <c>os</c>: the arguments are <c>os.Args</c>, and an exit code is handed to
	/// <c>os.Exit</c>.
	/// <para>
	/// The arguments are <c>os.Args[1:]</c> rather than <c>os.Args</c>, because Go puts the
	/// program's own path first and every other target here hands the body only what the user
	/// typed. A body reading <c>args[0]</c> means the first of those in all of them. A <c>main</c>
	/// that binds them also writes <c>_ = args</c>, since Go refuses a local nothing reads and a
	/// body is free to ignore its arguments.
	/// </para>
	/// <para>
	/// A program that returns an exit code is written as a <c>run</c> answering one and a
	/// <c>main</c> exiting with what it answered — the same shape Python's <c>__main__</c> guard
	/// takes here, and for the same reason: it is what keeps the body's own <c>return</c> meaning
	/// what it says. It is also what Go's own documentation recommends, because <c>os.Exit</c> runs
	/// no deferred call and a <c>run</c> is the place to put them.
	/// </para>
	/// </remarks>
	protected override void GenerateEntryPoint(EntryPoint entryPoint, CodeBlocker code)
	{
		Ensure.NotNull(entryPoint);
		Ensure.NotNull(code);

		string parameters = entryPoint.AcceptsArguments ? "args []string" : string.Empty;
		string arguments = entryPoint.AcceptsArguments ? "os.Args[1:]" : string.Empty;

		// Opened over both shapes, so the body's locals are typed whether it lands in main or in run.
		using IDisposable types = OpenStaticTypeScope(entryPoint);

		if (entryPoint.ReturnsExitCode)
		{
			// A user's own run would be declared twice, so the helper takes another name then (#299).
			string run = UnclaimedName("run", "runMain");
			code.Write($"func {run}({parameters}) int ");

			using (Scope helper = new(code))
			{
				WriteBody(entryPoint.Body, code);
			}

			code.NewLine();
			code.Write("func main() ");

			using Scope main = new(code);
			code.WriteLine($"os.Exit({run}({arguments}))");
			return;
		}

		code.Write("func main() ");

		using Scope body = new(code);

		if (entryPoint.AcceptsArguments)
		{
			code.WriteLine($"args := {arguments}");
			code.WriteLine("_ = args");
		}

		WriteBody(entryPoint.Body, code);
	}

	/// <summary>
	/// Writes the note a declaration earns when its name disagrees with the visibility it asked for.
	/// </summary>
	/// <param name="name">The name being declared.</param>
	/// <param name="visibility">What the declaration said about who may see it.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteExportNote(string? name, Visibility visibility, CodeBlocker code)
	{
		if (ExportNote(name, visibility) is string note)
		{
			WriteInexpressible(code, note);
		}
	}

	/// <summary>
	/// Says what a declaration asked for, where Go's only way of saying it is the name it was given.
	/// </summary>
	/// <param name="name">The name being declared.</param>
	/// <param name="visibility">What the declaration said about who may see it.</param>
	/// <returns>The note, or null when the name already says it.</returns>
	/// <remarks>
	/// Go exports a name whose first letter is a capital and nothing else, so a declaration's
	/// visibility is not something a generator can write beside it — only something it can rename it
	/// into. Renaming would leave every reference to the old name behind, which is why this says so
	/// instead, and why it says nothing at all where the name and the declaration already agree.
	/// </remarks>
	private static string? ExportNote(string? name, Visibility visibility)
	{
		if (visibility == Visibility.Unspecified || string.IsNullOrEmpty(name) || !char.IsLetter(name[0]))
		{
			return null;
		}

		bool exported = char.IsUpper(name[0]);
		if (exported == (visibility == Visibility.Public))
		{
			return null;
		}

		string said = exported ? "exported" : "unexported";
		return $"{name} is {visibility.ToString().ToLowerInvariant()}: in Go that is the case of the first letter, so the name says {said} instead";
	}

	/// <summary>
	/// One line of a block whose columns line up, and the comments belonging above it.
	/// </summary>
	/// <param name="Notes">What is written above the line.</param>
	/// <param name="Name">The first column.</param>
	/// <param name="Rest">The second column, or nothing where the line has only one.</param>
	/// <param name="Declaration">The source field, when this line represents an AST field.</param>
	private sealed record AlignedLine(
		IReadOnlyList<(string Prefix, string Text)> Notes,
		string Name,
		string Rest,
		FieldDeclaration? Declaration = null);

	/// <summary>
	/// Writes a block of lines with their second columns lined up.
	/// </summary>
	/// <param name="lines">The lines to write.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// What <c>gofmt</c> does to a struct's fields and to a constant block, reproduced rather than
	/// left for it to do: a generated file nobody has run the formatter over should already be what
	/// the formatter would write.
	/// <para>
	/// The rule is <c>gofmt</c>'s own, including its edges. The columns line up only within a run of
	/// lines with nothing between them: a comment written above a line — its documentation, its
	/// annotations or a note of the generator's — ends the run before it, and a line with one column
	/// — an embedded field — ends the run before it and starts a new one after it, taking no part in
	/// either width.
	/// </para>
	/// </remarks>
	private void WriteAligned(IReadOnlyList<AlignedLine> lines, CodeBlocker code)
	{
		int[] widths = AlignedWidths(lines);

		for (int i = 0; i < lines.Count; i++)
		{
			AlignedLine line = lines[i];

			if (line.Declaration is FieldDeclaration declaration)
			{
				WritePreamble(declaration, code, PreambleSite.Field);
			}

			foreach ((string prefix, string text) in line.Notes)
			{
				WriteComment(code, prefix, text);
			}

			code.WriteLine(line.Rest.Length == 0 ? line.Name : $"{line.Name.PadRight(widths[i])} {line.Rest}");
		}
	}

	/// <summary>
	/// Works out the width each line's first column is padded to.
	/// </summary>
	/// <param name="lines">The lines of the block.</param>
	/// <returns>One width per line: the longest first column in the run of lines it belongs to.</returns>
	private static int[] AlignedWidths(IReadOnlyList<AlignedLine> lines)
	{
		int[] widths = new int[lines.Count];
		int start = 0;

		for (int i = 0; i <= lines.Count; i++)
		{
			bool endsRun = i == lines.Count
				|| lines[i].Rest.Length == 0
				|| lines[i].Notes.Count > 0
				|| (lines[i].Declaration is FieldDeclaration declaration && HasPreamble(declaration))
				|| (i > 0 && lines[i - 1].Rest.Length == 0);

			if (!endsRun)
			{
				continue;
			}

			int width = 0;
			for (int j = start; j < i; j++)
			{
				if (lines[j].Rest.Length > 0)
				{
					width = Math.Max(width, lines[j].Name.Length);
				}
			}

			for (int j = start; j < i; j++)
			{
				widths[j] = width;
			}

			start = i;
		}

		return widths;
	}

	/// <summary>
	/// Writes an expression to a string, for the places a comment has to quote one.
	/// </summary>
	/// <param name="expression">The expression to write.</param>
	/// <returns>Its Go source.</returns>
	private string GenerateExpression(Expression expression)
	{
		using CodeBlocker inline = CodeBlocker.Create(IndentString);
		GenerateInternal(expression, inline);
		return inline.ToString().TrimEnd('\r', '\n');
	}

	/// <summary>
	/// Spells a type in Go.
	/// </summary>
	/// <param name="type">The type to spell.</param>
	/// <returns>The Go source for it.</returns>
	/// <remarks>
	/// Go has one indirection and it is the pointer: there are no references, and nothing a type can
	/// be that answers <see cref="TypeReference.IsReadOnly"/>. What is left of
	/// <see cref="TypeIndirection.Reference"/> is "reached rather than copied", which is what a
	/// pointer is — except where the type is already a view of something else. A string, a slice and
	/// a map each hold a pointer already, so a pointer to one is a pointer to a pointer and nobody
	/// means that.
	/// <para>
	/// An interface is a view too, and the costliest one to miss: it already holds a pointer to
	/// whatever implements it, and the method set of a pointer to an interface is empty, so a
	/// parameter spelled <c>*Shape</c> compiles and then cannot be called through (#298). A type
	/// naming an interface declared in the file therefore drops its indirection whichever one it
	/// asked for.
	/// </para>
	/// </remarks>
	private string SpellType(TypeReference type)
	{
		string core = SpellCoreType(type);

		if (!type.IsArray && NamesInterface(type))
		{
			return core;
		}

		return type.Indirection switch
		{
			TypeIndirection.Pointer => $"*{core}",
			TypeIndirection.Reference => IsView(core) ? core : $"*{core}",
			_ => core,
		};
	}

	/// <summary>
	/// Reports whether a type names an interface declared in what is being generated.
	/// </summary>
	/// <param name="type">The type to look up.</param>
	/// <returns>True when the name is an interface's.</returns>
	private bool NamesInterface(TypeReference type) =>
		GenerationRoot is not null && SelfAndDescendants(GenerationRoot)
			.OfType<ClassDeclaration>()
			.Any(declared => declared.Kind == TypeDeclarationKind.Interface && declared.Name == type.Name);

	/// <summary>
	/// Reports whether a type is already a view of what it holds.
	/// </summary>
	/// <param name="spelled">The type as Go spells it.</param>
	/// <returns>True when a pointer to it would be a pointer to a pointer.</returns>
	private static bool IsView(string spelled) =>
		string.Equals(spelled, StringTypeName, StringComparison.Ordinal)
			|| spelled.StartsWith("[]", StringComparison.Ordinal)
			|| spelled.StartsWith("map[", StringComparison.Ordinal);

	/// <summary>
	/// Spells a type without saying how it is reached.
	/// </summary>
	/// <param name="type">The type to spell.</param>
	/// <returns>The value form.</returns>
	private string SpellCoreType(TypeReference type)
	{
		string core = SpellTypeName(type);
		return type.IsArray ? $"[]{core}" : core;
	}

	/// <summary>
	/// Spells a type's name and its arguments.
	/// </summary>
	/// <param name="type">The type whose name to spell.</param>
	/// <returns>The name as Go writes it.</returns>
	/// <remarks>
	/// <c>list</c> and <c>dict</c> are the two names the AST has that Go spells out of its own
	/// grammar rather than from a package: a sequence is a slice and a mapping is a map, and neither
	/// is a type anybody imported. A container named without arguments is a container of the most
	/// general thing there is, which is what the caller left unsaid.
	/// <para>
	/// A type with arguments is written with square brackets, which is where Go put its generics and
	/// the one place its spelling of a familiar thing surprises a reader of the others.
	/// </para>
	/// <para>
	/// The exception is the type this generator wrote <em>down</em>, and it is the whole of what
	/// writing one down costs. A parameter of a type declaration names nothing in the file, so what
	/// was written over it is written as the most general type there is; and a type declared without
	/// parameters takes none, so a mention of it carries none. Spelling either the way the
	/// declaration did would produce a file that reads correctly and does not build —
	/// <c>undefined: T</c>, and <c>Boxed is not a generic type</c>. A type parameter on a
	/// <em>function</em> is a real one and reaches none of this.
	/// </para>
	/// </remarks>
	private string SpellTypeName(TypeReference type)
	{
		string unknown = TypeMappings[UnknownTypeName];

		if (string.Equals(type.Name, "list", StringComparison.OrdinalIgnoreCase))
		{
			return $"[]{(type.TypeArguments.Count == 1 ? SpellType(type.TypeArguments[0]) : unknown)}";
		}

		if (string.Equals(type.Name, "dict", StringComparison.OrdinalIgnoreCase))
		{
			return type.TypeArguments.Count == 2
				? $"map[{SpellType(type.TypeArguments[0])}]{SpellType(type.TypeArguments[1])}"
				: $"map[{StringTypeName}]{unknown}";
		}

		if (writtenDownParameters.Contains(type.Name))
		{
			return unknown;
		}

		string name = TypeMappings.TryGetValue(type.Name, out string? mapped) ? mapped : type.Name;

		return type.TypeArguments.Count == 0 || string.Equals(name, writtenDownType, StringComparison.Ordinal)
			? name
			: $"{name}[{string.Join(", ", type.TypeArguments.Select(SpellType))}]";
	}
}
