// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Languages;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ktsu.Coder.Ast;
using ktsu.CodeBlocker;

/// <summary>
/// Generates JavaScript code from AST nodes.
/// </summary>
/// <remarks>
/// JavaScript is dynamically typed, so the <see cref="Parameter.Type"/> and
/// <see cref="FunctionDeclaration.ReturnType"/> carried by the AST have no place in the output and
/// are deliberately dropped. Equality maps to the strict operators (<c>===</c>, <c>!==</c>) rather
/// than the coercing ones, because the AST's <see cref="BinaryOperator.Equal"/> means value equality
/// in every other generator and <c>==</c> would not.
/// </remarks>
public class JavaScriptGenerator : StandardLanguageGenerator
{
	/// <summary>
	/// The one modifier a class member here can carry, with the space that separates it from what
	/// it modifies, since every use of it is followed by a name.
	/// </summary>
	private const string StaticKeyword = "static ";

	/// <summary>
	/// Gets the words JavaScript will not bind as a name in a class body or a module, which is strict
	/// code: the reserved words, the strict-mode future reserved words, the literals, and the two
	/// names strict code may not bind.
	/// </summary>
	/// <remarks>
	/// A binding — a function, class, parameter, local or top-level name — has no escape here, so it
	/// gets an underscore: <c>delete</c> becomes <c>delete_</c>. A member keeps its name, because
	/// JavaScript reads a keyword after a <c>.</c> and as a method, accessor or field name as written
	/// (<see cref="EscapesMemberNames"/>), and renaming one would change the object's shape for no
	/// reason.
	/// </remarks>
	protected override IReadOnlySet<string> ReservedWords { get; } = new HashSet<string>(StringComparer.Ordinal)
	{
		"arguments", "await", "break", "case", "catch", "class", "const", "continue", "debugger",
		"default", "delete", "do", "else", "enum", "eval", "export", "extends", "false", "finally",
		"for", "function", "if", "implements", "import", "in", "instanceof", "interface", "let",
		"new", "null", "package", "private", "protected", "public", "return", "static", "super",
		"switch", "this", "throw", "true", "try", "typeof", "var", "void", "while", "with", "yield",
	};

	/// <inheritdoc/>
	protected override bool IsReceiverWord(string word) => word is "this" or "super" or "true" or "false" or "null";

	/// <inheritdoc/>
	protected override bool EscapesMemberNames => false;

	/// <summary>
	/// Gets the unique identifier for this language generator.
	/// </summary>
	public override string LanguageId => "javascript";

	/// <summary>
	/// Gets the display name for this language generator.
	/// </summary>
	public override string DisplayName => "JavaScript";

	/// <summary>
	/// Gets the file extension (without the dot) used for this language.
	/// </summary>
	public override string FileExtension => "js";

	/// <inheritdoc/>
	/// <remarks>
	/// JavaScript has the thing itself, in a class body. An automatic property is a public class
	/// field, which is what it is — there is no type to declare and nothing else to say. One with
	/// bodies is <c>get name()</c> and <c>set name(value)</c>, which is the language's own
	/// spelling.
	/// <para>
	/// Visibility is not written. A JavaScript member is private only if its name begins with a
	/// <c>#</c>, which is a rename rather than a modifier, and this generator renames nothing.
	/// </para>
	/// </remarks>
	protected override void GeneratePropertyDeclaration(PropertyDeclaration declaration, CodeBlocker code)
	{
		Ensure.NotNull(declaration);
		Ensure.NotNull(code);

		string name = declaration.Name ?? "value";

		WritePreamble(declaration, code, PreambleSite.Property);

		if (declaration.IsAutomatic)
		{
			code.Write($"{(declaration.IsStatic ? StaticKeyword : string.Empty)}{name}");
			WriteZeroInitialiser(declaration.Type, code);
			EndStatement(code);
			return;
		}

		if (declaration.CanRead)
		{
			code.Write($"{(declaration.IsStatic ? StaticKeyword : string.Empty)}get {name}() ");
			WriteAccessorBody(declaration, isSetter: false, code);
		}

		if (declaration.CanWrite)
		{
			code.Write($"{(declaration.IsStatic ? StaticKeyword : string.Empty)}set {name}(value) ");
			WriteAccessorBody(declaration, isSetter: true, code);
		}
	}

	/// <summary>
	/// Writes an accessor's statements, in a brace scope that hangs off the line it is on.
	/// </summary>
	/// <param name="declaration">The property the accessor belongs to.</param>
	/// <param name="isSetter">True to write the setter's body; false to write the getter's.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteAccessorBody(PropertyDeclaration declaration, bool isSetter, CodeBlocker code)
	{
		using IDisposable types = OpenStaticTypeScope(declaration, isSetter);
		using Scope statements = new(code);

		foreach (AstNode statement in isSetter ? declaration.SetterBody : declaration.GetterBody)
		{
			GenerateInternal(statement, code);
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// JavaScript's documentation convention is a <c>/** */</c> block, which is a shape the shared
	/// emitter's line-at-a-time form cannot write. A <c>//</c> comment carries the same lines to the
	/// same reader without pretending to be JSDoc, which a tool would then read and find no tags in.
	/// </remarks>
	protected override string DocumentationPrefix => "//";

	/// <summary>
	/// The largest integer a JavaScript number holds exactly, <c>Number.MAX_SAFE_INTEGER</c>.
	/// </summary>
	private const long MaxSafeInteger = 9007199254740991;

	/// <inheritdoc/>
	/// <remarks>
	/// A number is a double, which rounds any integer past <see cref="MaxSafeInteger"/>:
	/// <c>9007199254740993</c> reads back as <c>9007199254740992</c>. Such a value is written as a BigInt
	/// literal instead, which keeps it exact, and mixing it with number arithmetic throws a
	/// <c>TypeError</c> rather than computing with a different value. A value in the safe range, or
	/// ±2^53 itself, which a double holds exactly, stays a plain number (#424).
	/// </remarks>
	protected override string FormatLong(long value) =>
		IsBigIntLong(value) ? $"{base.FormatLong(value)}n" : base.FormatLong(value);

	/// <summary>
	/// Reads whether a <c>long</c> literal is written as a BigInt.
	/// </summary>
	private static bool IsBigIntLong(long value) => value is > MaxSafeInteger + 1 or < -(MaxSafeInteger + 1);

	/// <summary>
	/// Reads whether an expression is a <c>long</c> literal written as a BigInt.
	/// </summary>
	private static bool IsBigIntLiteral(Expression expression) =>
		expression is LiteralExpression<long> literal && IsBigIntLong(literal.Value);

	/// <summary>
	/// How far <see cref="MayBeBigInt(Expression, int)"/> follows names to their initialisers, so a
	/// name initialised from itself, or a cycle of them, ends.
	/// </summary>
	private const int BigIntSearchDepth = 8;

	/// <summary>
	/// Reads whether an expression may evaluate to a BigInt in the generated JavaScript.
	/// </summary>
	/// <param name="expression">The expression to inspect.</param>
	/// <returns>True for a BigInt literal, its negation, a name initialised with one, or a call that returns a <c>long</c>.</returns>
	/// <remarks>
	/// A BigInt reaches a comparison as a literal, which #424 handled, or through a name or a call,
	/// which it did not (#481): <c>const LIMIT = 1152921504606846976n;</c> compared as <c>x === LIMIT</c>
	/// is always false. A name is followed to every declaration of it, because the generator does
	/// not resolve scopes; a declaration that is not the one meant only costs a <c>BigInt(...)</c>
	/// that changes nothing, since <c>BigInt</c> of an integral number is exact. A call returning a
	/// <c>long</c> may return either kind, depending on the value.
	/// </remarks>
	private bool MayBeBigInt(Expression expression) => MayBeBigInt(expression, 0);

	private bool MayBeBigInt(Expression expression, int depth) => depth < BigIntSearchDepth && expression switch
	{
		LiteralExpression<long> literal => IsBigIntLong(literal.Value),
		UnaryExpression { Operator: UnaryOperator.Negate } unary => MayBeBigInt(unary.Operand, depth + 1),
		VariableReference reference => InitialValuesOf(reference.Name).Any(value => MayBeBigInt(value, depth + 1)),
		CallExpression call => StaticType(call) is { IsArray: false, Indirection: TypeIndirection.None, TypeArguments.Count: 0, Name: "long" or "ulong" },
		_ => false,
	};

	/// <summary>
	/// Reads the initialisers of every variable or field in the tree being generated with a name.
	/// </summary>
	private IEnumerable<Expression> InitialValuesOf(string name)
	{
		if (GenerationRoot is not AstNode root)
		{
			yield break;
		}

		foreach (AstNode node in SelfAndDescendants(root))
		{
			Expression? value = node switch
			{
				VariableDeclaration variable when variable.Name == name => variable.InitialValue,
				FieldDeclaration field when field.Name == name => field.InitialValue,
				_ => null,
			};

			if (value is not null)
			{
				yield return value;
			}
		}
	}

	/// <summary>
	/// Writes <c>==</c> or <c>!=</c> where either operand may hold a BigInt.
	/// </summary>
	/// <param name="binary">The comparison.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <returns>False when neither operand may hold a BigInt, or both are BigInt literals, and nothing was written.</returns>
	/// <remarks>
	/// <c>===</c> between a BigInt and a number is always <c>false</c>, whatever their values, so
	/// <c>x == 9007199254740993</c> would never hold and <c>!=</c> always would (#424), and the same went
	/// for a constant, a local or a call holding such a value (#481). Each operand that is not a
	/// BigInt literal is converted with <c>BigInt(...)</c>, which is exact for any integral number and
	/// leaves a BigInt as it is, so the comparison is of values. Against a floating operand the
	/// comparison is the one every other target makes, of doubles: a literal is written as the digits
	/// a number reads them as, and any other operand that may hold a BigInt is converted with
	/// <c>Number(...)</c>. <c>&lt;</c>, <c>&gt;</c>, <c>&lt;=</c> and <c>&gt;=</c> already compare a
	/// BigInt and a number by value.
	/// </remarks>
	private bool TryWriteBigIntEquality(BinaryExpression binary, CodeBlocker code)
	{
		if (binary.Operator is not (BinaryOperator.Equal or BinaryOperator.NotEqual)
			|| !(MayBeBigInt(binary.Left) || MayBeBigInt(binary.Right))
			|| (IsBigIntLiteral(binary.Left) && IsBigIntLiteral(binary.Right)))
		{
			return false;
		}

		bool floating = IsFloating(binary.Left) || IsFloating(binary.Right);

		void WriteOperand(Expression operand)
		{
			if (IsBigIntLiteral(operand))
			{
				if (floating)
				{
					code.Write(base.FormatLong(((LiteralExpression<long>)operand).Value));
				}
				else
				{
					GenerateInternal(operand, code);
				}

				return;
			}

			if (floating && !MayBeBigInt(operand))
			{
				GenerateInternal(operand, code);
				return;
			}

			code.Write(floating ? "Number(" : "BigInt(");
			GenerateInternal(operand, code);
			code.Write(")");
		}

		code.Write("(");
		WriteOperand(binary.Left);
		code.Write($" {GetOperatorSpelling(binary.Operator)} ");
		WriteOperand(binary.Right);
		code.Write(")");
		return true;
	}

	private bool IsFloating(Expression expression) =>
		StaticType(expression) is { IsArray: false, Indirection: TypeIndirection.None, TypeArguments.Count: 0, Name: "float" or "double" };

	/// <inheritdoc/>
	protected override string? SpellImport(string import)
	{
		Ensure.NotNull(import);
		return import.StartsWith("import ", StringComparison.Ordinal) ? import : $"import \"{import}\";";
	}

	/// <summary>
	/// Emits an enumeration declared inside a class, as a static member of it.
	/// </summary>
	/// <param name="enumDecl">The declaration to emit.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A class body is not a block: <c>const</c> is a syntax error inside one, so the namespace-scope
	/// spelling cannot simply be nested. A static field is the same object reachable by the same
	/// name, which is what nesting was for.
	/// </remarks>
	private void GenerateNestedEnum(EnumDeclaration enumDecl, CodeBlocker code)
	{
		WritePreamble(enumDecl, code, PreambleSite.Enum);
		code.WriteLine($"static {enumDecl.Name ?? "UnnamedEnum"} = Object.freeze({{");

		using (IndentScope members = new(code))
		{
			WriteEnumMembers(enumDecl, code);
		}

		code.WriteLine("});");
	}

	/// <summary>
	/// Writes an enumeration's members as the properties of an object literal.
	/// </summary>
	/// <param name="enumDecl">The declaration whose members to write.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// An object literal cannot read its own properties while it is being built, so a value naming a
	/// member before it is given that member's value instead, which is what the reference meant.
	/// </remarks>
	private static void WriteEnumMembers(EnumDeclaration enumDecl, CodeBlocker code)
	{
		Dictionary<string, string> written = new(StringComparer.Ordinal);

		foreach ((EnumMember member, string value) in enumDecl.Members.Zip(EnumMemberValues(enumDecl)))
		{
			string resolved = RenameSiblingMembers(
				enumDecl,
				value,
				sibling => written.TryGetValue(sibling, out string? earlier) ? earlier : null);

			code.WriteLine($"{member.Name ?? "UNNAMED"}: {resolved},");

			if (member.Name is not null)
			{
				// A negative number is parenthesised too, so negating it is not `--1` (#396).
				written.TryAdd(
					member.Name,
					long.TryParse(resolved, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? resolved : $"({resolved})");
			}
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// JavaScript has nothing that is checked before the program runs, so what was asserted is written as
	/// a comment. Dropping it would leave a file that looks like one still making the guarantee.
	/// </remarks>
	protected override void GenerateCompileTimeAssertion(CompileTimeAssertion assertion, CodeBlocker code)
	{
		Ensure.NotNull(assertion);
		Ensure.NotNull(code);

		WriteInexpressible(code, $"asserted at build time: {assertion.Condition}");
	}

	/// <summary>
	/// Emits an alias declared inside a class, as a static member of it.
	/// </summary>
	/// <param name="usingAlias">The alias to emit.</param>
	/// <param name="code">The writer to emit into.</param>
	private void GenerateNestedAlias(UsingAlias usingAlias, CodeBlocker code)
	{
		WritePreamble(usingAlias, code, PreambleSite.Type);
		code.Write($"static {usingAlias.Name} = {AliasedValue(usingAlias.AliasedType)}");
		EndStatement(code);
	}

	/// <summary>
	/// The constructor JavaScript has in place of each of the AST's built-in type names.
	/// </summary>
	/// <remarks>
	/// Nothing in JavaScript is called <c>int</c> or <c>double</c>, and an alias is evaluated as the
	/// module loads, so binding one of these names verbatim is a <c>ReferenceError</c> that takes the
	/// whole module with it. Every integer is a <c>Number</c> here, as it is everywhere else in the
	/// output: the generator only reaches for BigInt inside an operation, never as a value's type.
	/// </remarks>
	private static readonly Dictionary<string, string> BuiltInAliasValues = new(StringComparer.Ordinal)
	{
		{ "int", "Number" },
		{ "long", "Number" },
		{ "short", "Number" },
		{ "ushort", "Number" },
		{ "byte", "Number" },
		{ "sbyte", "Number" },
		{ "uint", "Number" },
		{ "ulong", "Number" },
		{ "float", "Number" },
		{ "double", "Number" },
		{ "decimal", "Number" },
		{ "bool", "Boolean" },
		{ "string", "String" },
		{ "str", "String" },
		{ "char", "String" },
		{ "list", "Array" },
		{ "dict", "Map" },
		{ "object", "Object" },
	};

	/// <summary>
	/// Spells what an alias binds its name to.
	/// </summary>
	/// <param name="aliased">The type the alias names, if any.</param>
	/// <returns>A built-in type's JavaScript constructor, an array's <c>Array</c>, or the name itself.</returns>
	private string AliasedValue(TypeReference? aliased) => aliased switch
	{
		null => "Object",
		{ IsArray: true } => "Array",
		_ => BuiltInAliasValues.TryGetValue(aliased.Name, out string? value) ? value : EscapeReference(aliased.Name),
	};

	/// <inheritdoc/>
	/// <remarks>
	/// JavaScript has no types to alias. The name is bound to whatever the alias named, which is a
	/// constructor often enough to be worth writing rather than dropping. A built-in type's name is
	/// not one, so it is bound to the constructor JavaScript has in its place.
	/// </remarks>
	protected override void GenerateUsingAlias(UsingAlias usingAlias, CodeBlocker code)
	{
		Ensure.NotNull(usingAlias);
		Ensure.NotNull(code);

		WritePreamble(usingAlias, code, PreambleSite.Type);
		code.Write($"const {EscapeIdentifier(usingAlias.Name ?? string.Empty)} = {AliasedValue(usingAlias.AliasedType)}");
		EndStatement(code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// JavaScript has nothing that names the member an argument is for, so arguments that do become
	/// an object literal — passed to the constructor when a type is named, on their own when one is
	/// not. That is the options-object convention rather than a translation of the C++ form, and it
	/// is the only shape in this language where the names survive at all.
	/// </remarks>
	protected override void GenerateConstructionExpression(ConstructionExpression construction, CodeBlocker code)
	{
		Ensure.NotNull(construction);
		Ensure.NotNull(code);

		bool named = construction.Arguments.Any(argument => argument is MemberInitialiser);

		if (construction.Type is null)
		{
			WriteLiteral(construction, code, named);
			return;
		}

		code.Write($"new {EscapeReference(construction.Type.Name)}(");

		if (named)
		{
			WriteLiteral(construction, code, true);
			code.Write(")");
			return;
		}

		for (int index = 0; index < construction.Arguments.Count; index++)
		{
			if (index > 0)
			{
				code.Write(", ");
			}

			GenerateInternal(construction.Arguments[index], code);
		}

		code.Write(")");
	}

	/// <summary>
	/// Writes a construction's arguments as an object or array literal.
	/// </summary>
	/// <param name="construction">The expression whose arguments to write.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="named">Whether the arguments name the members they are for.</param>
	private void WriteLiteral(ConstructionExpression construction, CodeBlocker code, bool named)
	{
		code.Write(named ? "{ " : "[");

		IReadOnlyList<AstNode> elements = WrittenElements(construction);

		for (int index = 0; index < elements.Count; index++)
		{
			if (index > 0)
			{
				code.Write(", ");
			}

			if (elements[index] is MemberInitialiser member)
			{
				code.Write($"{member.Name}: ");
				GenerateInternal(member.Value!, code);
				continue;
			}

			GenerateInternal(elements[index], code);
		}

		code.Write(named ? " }" : "]");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// JavaScript has no enumeration. A frozen object is the convention: the members are reachable by
	/// name, and freezing is what stops one being reassigned somewhere far from here. A member with
	/// no value of its own is numbered from its position.
	/// </remarks>
	protected override void GenerateEnumDeclaration(EnumDeclaration enumDecl, CodeBlocker code)
	{
		Ensure.NotNull(enumDecl);
		Ensure.NotNull(code);

		WritePreamble(enumDecl, code, PreambleSite.Enum);
		code.WriteLine($"const {EscapeIdentifier(enumDecl.Name ?? "UnnamedEnum")} = Object.freeze({{");

		using (IndentScope members = new(code))
		{
			WriteEnumMembers(enumDecl, code);
		}

		code.WriteLine("});");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A field outside a class, in a file or a namespace, is a module-level binding, so it is declared
	/// the way a local is. A bare assignment would be to an undeclared name, which throws in an ES
	/// module and creates a global in a script. <c>const</c> needs an initializer, so an uninitialized
	/// constant is declared with <c>let</c>. Fields inside a class go through
	/// <see cref="GenerateClassField"/> instead.
	/// </remarks>
	protected override void GenerateFieldDeclaration(FieldDeclaration field, CodeBlocker code)
	{
		Ensure.NotNull(field);
		Ensure.NotNull(code);

		WriteField(field, field.IsConstant && field.InitialValue is not null ? "const " : "let ", isBinding: true, code);
	}

	/// <summary>
	/// Emits a field declaration as a class field.
	/// </summary>
	/// <param name="field">The declaration to emit.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// JavaScript writes a class field without a type, since it has none to write. A field with no
	/// initialiser is still declared: the property then exists on every instance, which is what makes
	/// the shape of an object predictable rather than growing as it is assigned to. It starts at its
	/// type's zero where the type has one, as it does in every typed target, rather than at
	/// <c>undefined</c>, which makes <c>count + 1</c> <c>NaN</c> (#345). A static field, and
	/// a constant one, which is static whether or not it says so, is written <c>static</c>, so the
	/// class holds one value rather than each instance holding its own.
	/// </remarks>
	private void GenerateClassField(FieldDeclaration field, CodeBlocker code) =>
		WriteField(field, field.IsStatic || field.IsConstant ? StaticKeyword : string.Empty, isBinding: false, code);

	/// <summary>
	/// Writes a field declaration after the keyword its scope calls for.
	/// </summary>
	/// <param name="field">The declaration to emit.</param>
	/// <param name="keyword">The keyword, with its trailing space, or empty for none.</param>
	/// <param name="isBinding">True when the field is a top-level name, which a keyword cannot be; false for a class field, which keeps its name.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteField(FieldDeclaration field, string keyword, bool isBinding, CodeBlocker code)
	{
		WritePreamble(field, code, PreambleSite.Field);
		code.Write(keyword);
		string name = field.Name ?? "unnamed";
		code.Write(isBinding ? EscapeIdentifier(name) : name);

		if (field.InitialValue is not null)
		{
			code.Write(" = ");
			GenerateInternal(field.InitialValue, code);
		}
		else
		{
			WriteZeroInitialiser(field.Type, code);
		}

		EndStatement(code);
	}

	/// <summary>
	/// Writes <c> = </c> and a type's zero, where the type has one.
	/// </summary>
	/// <param name="type">The declared type, or null where none is declared.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// An enumeration declared in the document starts at its member whose value is 0, as it does in
	/// every typed target (#449). A type with no obvious zero is left uninitialised, so it reads as
	/// <c>undefined</c>, which is JavaScript's own value for a property nothing has set.
	/// </remarks>
	private void WriteZeroInitialiser(TypeReference? type, CodeBlocker code)
	{
		if (ZeroValue(type) is Expression zero)
		{
			code.Write(" = ");
			GenerateInternal(zero, code);
		}
		else if (type is { Name: string enumName } && EnumZeroMember(type) is EnumMember { Name: string member })
		{
			code.Write($" = {enumName}.{member}");
		}
	}

	/// <inheritdoc/>
	protected override void GenerateFunctionDeclaration(FunctionDeclaration funcDecl, CodeBlocker code)
	{
		Ensure.NotNull(funcDecl);
		Ensure.NotNull(code);

		using IDisposable types = OpenStaticTypeScope(funcDecl);
		WritePreamble(funcDecl, code, PreambleSite.Function);

		// JavaScript has no generics, so what a function is written over is written down.
		WriteTypeParametersDown(funcDecl.TypeParameters, code);

		code.Write($"function {EscapeIdentifier(funcDecl.Name ?? "unnamedFunction")}(");
		GenerateParameterList(funcDecl.Parameters, code);

		// The line is left open, so the scope's brace lands on it: JavaScript braces hang.
		code.Write(") ");

		using Scope body = new(code);
		foreach (AstNode statement in funcDecl.Body)
		{
			GenerateInternal(statement, code);
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A function inside a class body is written as a method — <c>name(args) { }</c> — because
	/// JavaScript's <c>function</c> keyword is a syntax error there. That is why the members are
	/// emitted here rather than through <see cref="StandardLanguageGenerator.GenerateClassMembers"/>.
	/// <para>
	/// No visibility is spelled, private included. JavaScript's <c>#</c> is a part of the name rather
	/// than a modifier in front of it, so writing it renames the declaration, and nothing renames the
	/// references: a <see cref="VariableReference"/> is emitted verbatim by the shared path, leaving
	/// a body that names an identifier the class no longer declares. That is the reason
	/// <see cref="PythonGenerator"/> drops its leading underscore and <see cref="GoGenerator"/> notes
	/// the case of a name rather than changing it, and it is the same reason here.
	/// </para>
	/// </remarks>
	protected override void GenerateClassDeclaration(ClassDeclaration classDecl, CodeBlocker code)
	{
		Ensure.NotNull(classDecl);
		Ensure.NotNull(code);

		WriteClassHeading(classDecl, code, string.Empty);

		// The line is left open, so the scope's brace lands on it: JavaScript braces hang.
		code.Write(" ");

		using Scope body = new(code);
		WriteClassMembers(classDecl, code);
	}

	/// <summary>
	/// Emits a class declared inside another, as a static member of it.
	/// </summary>
	/// <param name="classDecl">The declaration to emit.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A class body holds only methods and fields, so a class declaration there is a syntax error.
	/// A static field holding a class expression is the same class reachable by the same name, which
	/// is the shape <see cref="GenerateNestedEnum"/> already gives an enumeration.
	/// </remarks>
	private void GenerateNestedClass(ClassDeclaration classDecl, CodeBlocker code)
	{
		WriteClassHeading(classDecl, code, $"static {classDecl.Name ?? "UnnamedClass"} = ");
		code.WriteLine(" {");

		using (IndentScope members = new(code))
		{
			WriteClassMembers(classDecl, code);
		}

		code.WriteLine("};");
	}

	/// <summary>
	/// Writes what comes before a class's body: what it promised, and the <c>class</c> line itself,
	/// left open.
	/// </summary>
	/// <param name="classDecl">The declaration whose heading to write.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="binding">What goes in front of the <c>class</c> keyword on its line.</param>
	private void WriteClassHeading(ClassDeclaration classDecl, CodeBlocker code, string binding)
	{
		// C++ can attach a declaration to a type it does not own, by specialising a template on it.
		// Nothing here can, so the fact is written down rather than lost: what follows is an
		// ordinary declaration, and the comment says which type it was the declaration for.
		if (classDecl.IsSpecialisation)
		{
			WriteInexpressible(code, $"specialised for {string.Join(", ", classDecl.SpecialisationArguments)}");
		}

		WritePreamble(classDecl, code, PreambleSite.Type);
		WriteTypePromises(classDecl, code);
		WriteTypeParametersDown(classDecl.TypeParameters, code);

		// JavaScript extends one thing and has no interfaces at all, so anything the declaration
		// implements is written down rather than lost: a duck-typed object is expected to have the
		// members, and nothing in the file would otherwise say which ones.
		if (classDecl.Interfaces.Count > 0)
		{
			WriteInexpressible(code, $"implements {string.Join(", ", classDecl.Interfaces.Select(contract => contract.Name))}");
		}

		// The class's own name is a binding even where a static field holds it, so it escapes; the
		// field in front of it, a member, keeps the name as declared.
		code.Write($"{binding}class {EscapeIdentifier(classDecl.Name ?? "UnnamedClass")}");

		if (classDecl.BaseType is TypeReference baseType)
		{
			code.Write($" extends {EscapeReference(baseType.Name)}");
		}
	}

	/// <summary>
	/// Writes a class's members, each in the shape a class body accepts.
	/// </summary>
	/// <param name="classDecl">The declaration whose members to write.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteClassMembers(ClassDeclaration classDecl, CodeBlocker code)
	{
		foreach (AstNode member in classDecl.Members)
		{
			switch (member)
			{
				case FunctionDeclaration method:
					GenerateMethod(method, classDecl.BaseType, code);
					break;

				case EnumDeclaration nested:
					GenerateNestedEnum(nested, code);
					break;

				case ClassDeclaration nested:
					GenerateNestedClass(nested, code);
					break;

				// `const` is a statement keyword and a syntax error in a class body, so an alias is a
				// static field bound to the same thing the namespace-scope spelling binds it to.
				case UsingAlias alias:
					GenerateNestedAlias(alias, code);
					break;

				case FieldDeclaration classField:
					GenerateClassField(classField, code);
					break;

				// A field is not a variable: `let` is a statement keyword and a syntax error in a
				// class body, so the declaration is emitted as the name and its initializer alone.
				case VariableDeclaration field:
					GenerateField(field, code);
					break;

				default:
					GenerateInternal(member, code);
					break;
			}
		}
	}

	/// <summary>
	/// Emits a variable declaration as a class field.
	/// </summary>
	/// <param name="field">The declaration to emit as a field.</param>
	/// <param name="code">The writer to emit into.</param>
	private void GenerateField(VariableDeclaration field, CodeBlocker code)
	{
		// `static` is how a class holds one value rather than one per instance, which is what a
		// constant member means. JavaScript has no `const` for a field: the keyword declares a
		// binding in a scope, and a class body is not one.
		if (field.IsConstant)
		{
			code.Write(StaticKeyword);
		}

		code.Write(field.Name);

		if (field.InitialValue is not null)
		{
			code.Write(" = ");
			GenerateInternal(field.InitialValue, code);
		}

		EndStatement(code);
	}

	/// <summary>
	/// Emits a function as a class method, which drops the <c>function</c> keyword.
	/// </summary>
	/// <param name="method">The function to emit as a method.</param>
	/// <param name="baseType">The class the method's class extends, if any.</param>
	/// <param name="code">The writer to emit into.</param>
	private void GenerateMethod(FunctionDeclaration method, TypeReference? baseType, CodeBlocker code)
	{
		using IDisposable types = OpenStaticTypeScope(method);
		WritePreamble(method, code, PreambleSite.Method);
		WriteTypeParametersDown(method.TypeParameters, code);

		if (method.Definition != FunctionDefinition.Provided)
		{
			string state = method.Definition == FunctionDefinition.Defaulted ? "supplied by the language" : "deleted";
			WriteInexpressible(code, $"{method.Name} is {state}, which JavaScript has no way to say.");
			return;
		}

		if (method.Kind is FunctionKind.Destructor or FunctionKind.Operator or FunctionKind.ConversionOperator)
		{
			WriteInexpressible(code, $"{method.Name} has no JavaScript spelling.");
			return;
		}

		if (method.IsStatic)
		{
			code.Write(StaticKeyword);
		}

		code.Write(method.Kind == FunctionKind.Constructor
			? "constructor"
			: method.Name ?? "unnamedMethod");

		code.Write("(");
		GenerateParameterList(method.Parameters, code);
		code.Write(") ");

		using Scope body = new(code);

		// A method a subclass has to supply is one whose body refuses. JavaScript has no declaration
		// without a definition, so the definition is where that is said.
		if (method.IsAbstract)
		{
			code.WriteLine($"throw new Error(\"{method.Name} must be implemented\");");
			return;
		}

		MemberInitialiser? baseInitialiser = method.Kind == FunctionKind.Constructor && baseType is not null
			? WriteSuperCall(method, baseType, code)
			: null;

		WriteInitialiserAssignments(method, baseInitialiser, code);

		foreach (AstNode statement in method.Body)
		{
			GenerateInternal(statement, code);
		}
	}

	/// <summary>
	/// Writes a method's member initialisers as assignments to <c>this</c>.
	/// </summary>
	/// <param name="method">The method whose initialisers to write.</param>
	/// <param name="baseInitialiser">The initialiser already passed to <c>super</c>, which is skipped.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// JavaScript assigns where C++ initialises, before the body's own statements and in the order
	/// declared, which is what the initialiser means where there is no initialiser list.
	/// <para>
	/// One with no value value-initialises the member, as C++'s <c>x()</c> does. JavaScript has no
	/// type to take a default from, so the member is created holding <c>undefined</c>.
	/// </para>
	/// </remarks>
	private void WriteInitialiserAssignments(FunctionDeclaration method, MemberInitialiser? baseInitialiser, CodeBlocker code)
	{
		foreach (MemberInitialiser initialiser in method.Initialisers.Where(initialiser => !ReferenceEquals(initialiser, baseInitialiser)))
		{
			code.Write($"this.{initialiser.Name} = ");

			if (initialiser.Value is not null)
			{
				GenerateInternal(initialiser.Value, code);
			}
			else
			{
				code.Write("undefined");
			}

			EndStatement(code);
		}
	}

	/// <summary>
	/// Emits the base constructor call a derived class's constructor has to make.
	/// </summary>
	/// <param name="constructor">The constructor being emitted.</param>
	/// <param name="baseType">The class it extends.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <returns>The initialiser that supplied the call's argument, or null when the call passes none.</returns>
	/// <remarks>
	/// A derived constructor that touches <c>this</c>, or returns at all, without calling <c>super</c>
	/// throws, so the call comes first. C++ and C# call the base's default constructor implicitly, and
	/// a call with no arguments is the same thing. An initialiser named after the base is the C++
	/// <c>: Base(args)</c> idiom, so its value is passed to the base rather than assigned to a member.
	/// </remarks>
	private MemberInitialiser? WriteSuperCall(FunctionDeclaration constructor, TypeReference baseType, CodeBlocker code)
	{
		MemberInitialiser? baseInitialiser = constructor.Initialisers
			.FirstOrDefault(initialiser => string.Equals(initialiser.Name, baseType.Name, StringComparison.Ordinal));

		code.Write("super(");

		if (baseInitialiser?.Value is not null)
		{
			GenerateInternal(baseInitialiser.Value, code);
		}

		code.Write(")");
		EndStatement(code);
		return baseInitialiser;
	}

	/// <inheritdoc/>
	protected override void GenerateParameter(Parameter parameter, CodeBlocker code, int position)
	{
		Ensure.NotNull(parameter);
		Ensure.NotNull(code);

		code.Write(EscapeIdentifier(parameter.Name ?? $"param{position}"));
		AppendDefaultValue(parameter, code);
	}

	/// <inheritdoc/>
	protected override void GenerateVariableDeclaration(VariableDeclaration varDecl, CodeBlocker code)
	{
		Ensure.NotNull(varDecl);
		Ensure.NotNull(code);
		RegisterStaticType(varDecl);

		// `const` needs an initializer, so an uninitialized constant has to be declared with `let`.
		string keyword = varDecl.IsConstant && varDecl.InitialValue is not null ? "const" : "let";
		code.Write($"{keyword} {EscapeIdentifier(varDecl.Name)}");

		if (varDecl.InitialValue is not null)
		{
			code.Write(" = ");
			GenerateInternal(varDecl.InitialValue, code);
		}

		EndStatement(code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// JavaScript has no entry point of its own — a module runs top to bottom — so the function is
	/// emitted along with the call that runs it. The arguments and the exit code are Node's
	/// (<c>process.argv</c>, <c>process.exit</c>); a browser has neither, and there is nothing more
	/// portable to reach for.
	/// </remarks>
	protected override void GenerateEntryPoint(EntryPoint entryPoint, CodeBlocker code)
	{
		Ensure.NotNull(entryPoint);
		Ensure.NotNull(code);

		code.Write("function main(");

		if (entryPoint.AcceptsArguments)
		{
			code.Write("args");
		}

		// The line is left open, so the scope's brace lands on it: JavaScript braces hang.
		code.Write(") ");

		using (IDisposable types = OpenStaticTypeScope(entryPoint))
		using (Scope body = new(code))
		{
			foreach (AstNode statement in entryPoint.Body)
			{
				GenerateInternal(statement, code);
			}
		}

		code.WriteLine();

		// The call is what makes the file a program rather than a definition of one.
		string arguments = entryPoint.AcceptsArguments ? "process.argv.slice(2)" : string.Empty;
		code.WriteLine(entryPoint.ReturnsExitCode
			? $"process.exit(main({arguments}));"
			: $"main({arguments});");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The AST means integer <see cref="BinaryOperator.Divide"/> the way the C family does, truncating
	/// toward zero, so <c>-7 / 2</c> is <c>-3</c>. JavaScript has one number type and its <c>/</c> is
	/// true division, giving <c>-3.5</c>, so when both operands are known to be integers the quotient
	/// is truncated with <c>Math.trunc</c> — not <c>Math.floor</c>, which would give <c>-4</c>.
	/// JavaScript's <c>%</c> already takes the sign of the dividend, the same as the C family's.
	/// <para>
	/// <c>&amp;</c>, <c>|</c> and <c>^</c> on two booleans coerce them to numbers and give <c>0</c> or
	/// <c>1</c>, so <c>===</c> against <c>true</c> fails (#268). <c>^</c> is written <c>!==</c>, and
	/// <c>&amp;</c> and <c>|</c> are wrapped in <c>Boolean(...)</c>; both still evaluate each side.
	/// </para>
	/// <para>
	/// The bitwise and shift operators convert both operands to a signed 32-bit integer, so on a
	/// <c>long</c> or <c>ulong</c> they drop every bit above the 32nd and on a <c>uint</c> they give a
	/// negative number for anything above 2^31 (#256). See <see cref="WriteWideBitwise"/>.
	/// </para>
	/// </remarks>
	protected override void GenerateBinary(BinaryExpression binary, CodeBlocker code)
	{
		Ensure.NotNull(binary);
		Ensure.NotNull(code);

		if (IsBooleanBitwise(binary.Operator, binary.Left, binary.Right))
		{
			if (binary.Operator == BinaryOperator.BitwiseXor)
			{
				GenerateBinaryExpression(binary, code, "!==");
				return;
			}

			code.Write("Boolean(");
			GenerateBinaryExpression(binary, code, GetOperatorSpelling(binary.Operator));
			code.Write(")");
			return;
		}

		if (IntegerWidthOf(binary) is IntegerWidth width)
		{
			WriteWideBitwise(binary, width, code);
			return;
		}

		if (WrappedArithmeticWidth(binary) is IntegerWidth arithmeticWidth)
		{
			WriteWrappedArithmetic(binary, arithmeticWidth, code);
			return;
		}

		if (TryWriteBigIntEquality(binary, code))
		{
			return;
		}

		if (binary.Operator != BinaryOperator.Divide || !IsIntegerArithmetic(binary))
		{
			base.GenerateBinary(binary, code);
			return;
		}

		code.Write("Math.trunc(");
		GenerateBinaryExpression(binary, code, "/");
		code.Write(")");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <c>x /= y</c> is true division, the same as <c>/</c>, so on integers it gives <c>2.5</c> for
	/// <c>5 /= 2</c> where the C family gives <c>2</c>. When both sides are known to be integers the
	/// assignment is written out as <c>x = Math.trunc(x / y)</c> through <see cref="GenerateBinary"/>.
	/// <c>&amp;=</c>, <c>|=</c> and <c>^=</c> on booleans are written out the same way, so the target
	/// is left holding a boolean rather than a number, and the bitwise and shift assignments on a
	/// <c>long</c>, <c>ulong</c> or <c>uint</c> so they keep every bit. <c>+=</c>, <c>-=</c> and
	/// <c>*=</c> on an unsigned or 8- or 16-bit integer are written out so they wrap (#479). <c>%=</c> already matches the C
	/// family, and every other compound assignment is left as it is.
	/// </remarks>
	protected override void GenerateAssignmentStatement(AssignmentStatement assignment, CodeBlocker code)
	{
		Ensure.NotNull(assignment);
		Ensure.NotNull(code);

		BinaryOperator? spelledOut = assignment.Operator switch
		{
			AssignmentOperator.DivideAssign => BinaryOperator.Divide,
			AssignmentOperator.LeftShiftAssign => BinaryOperator.LeftShift,
			AssignmentOperator.RightShiftAssign => BinaryOperator.RightShift,
			_ => BitwiseOperatorOf(assignment.Operator),
		};
		BinaryExpression? binary = spelledOut is BinaryOperator op
			? new(assignment.Target, op, assignment.Value)
			: null;
		binary ??= assignment.Operator switch
		{
			AssignmentOperator.AddAssign => new(assignment.Target, BinaryOperator.Add, assignment.Value),
			AssignmentOperator.SubtractAssign => new(assignment.Target, BinaryOperator.Subtract, assignment.Value),
			AssignmentOperator.MultiplyAssign => new(assignment.Target, BinaryOperator.Multiply, assignment.Value),
			_ => null,
		};
		bool writtenOut = binary is not null && binary.Operator switch
		{
			BinaryOperator.Divide => IsIntegerArithmetic(binary),
			BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply => WrappedArithmeticWidth(binary) is not null,
			_ => IsBooleanBitwise(binary.Operator, binary.Left, binary.Right) || IntegerWidthOf(binary) is not null,
		};
		if (binary is null || !writtenOut)
		{
			base.GenerateAssignmentStatement(assignment, code);
			return;
		}

		GenerateInternal(assignment.Target, code);
		code.Write(" = ");
		GenerateBinary(binary, code);
		EndStatement(code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <para>
	/// <c>~</c> converts its operand to a signed 32-bit integer, the same as the binary bitwise
	/// operators, so on a <c>long</c>, <c>ulong</c> or <c>uint</c> it is written out the way they are.
	/// </para>
	/// <para>
	/// <c>-</c> on a <c>uint</c> or <c>ulong</c> wraps in the C family, so <c>-5</c> is 4294967291, where
	/// JavaScript's numbers go negative (#373). It is read back unsigned at the operand's width. On a
	/// signed integer it is left as it is.
	/// </para>
	/// <para>
	/// On a <c>byte</c> or <c>ushort</c> both are masked back to the operand's width, where
	/// JavaScript would give a negative number (#479). On an <c>sbyte</c> or <c>short</c> the result
	/// is already in range.
	/// </para>
	/// </remarks>
	protected override void GenerateUnary(UnaryExpression unary, CodeBlocker code)
	{
		Ensure.NotNull(unary);
		Ensure.NotNull(code);

		if (unary.Operator == UnaryOperator.Negate)
		{
			switch (IntegerWidthOf(StaticType(unary.Operand)))
			{
				case IntegerWidth.Unsigned32:
					code.Write("(");
					base.GenerateUnary(unary, code);
					code.Write(" >>> 0)");
					return;
				case IntegerWidth.Unsigned64:
					code.Write("Number(BigInt.asUintN(64, -BigInt(");
					GenerateInternal(unary.Operand, code);
					code.Write(")))");
					return;
				case IntegerWidth narrow when IsNarrow(narrow) && IsUnsigned(narrow):
					WriteNarrowed(narrow, code, () => base.GenerateUnary(unary, code));
					return;
				default:
					base.GenerateUnary(unary, code);
					return;
			}
		}

		IntegerWidth? width = unary.Operator == UnaryOperator.BitwiseNot ? IntegerWidthOf(StaticType(unary.Operand)) : null;
		switch (width)
		{
			case IntegerWidth.Unsigned32:
				code.Write("(");
				base.GenerateUnary(unary, code);
				code.Write(" >>> 0)");
				return;
			case IntegerWidth.Signed64 or IntegerWidth.Unsigned64:
				code.Write($"Number(BigInt.{(width == IntegerWidth.Signed64 ? "asIntN" : "asUintN")}(64, ~BigInt(");
				GenerateInternal(unary.Operand, code);
				code.Write(")))");
				return;
			case IntegerWidth narrow when IsNarrow(narrow) && IsUnsigned(narrow):
				WriteNarrowed(narrow, code, () => base.GenerateUnary(unary, code));
				return;
			default:
				base.GenerateUnary(unary, code);
				return;
		}
	}

	/// <summary>
	/// The integer types whose bitwise operators JavaScript's 32-bit signed conversion gets wrong.
	/// </summary>
	/// <remarks>
	/// The members are in order of width, so the wider of two is the greater. The 8- and 16-bit ones
	/// fit JavaScript's 32-bit conversion, and need wrapping only where a result can leave their range.
	/// </remarks>
	private enum IntegerWidth
	{
		/// <summary><c>sbyte</c>.</summary>
		Signed8,

		/// <summary><c>byte</c>.</summary>
		Unsigned8,

		/// <summary><c>short</c>.</summary>
		Signed16,

		/// <summary><c>ushort</c>.</summary>
		Unsigned16,

		/// <summary><c>uint</c>.</summary>
		Unsigned32,

		/// <summary><c>long</c>.</summary>
		Signed64,

		/// <summary><c>ulong</c>.</summary>
		Unsigned64,
	}

	/// <summary>
	/// Reads which width a bitwise or shift operator is applied at, when JavaScript's own would differ.
	/// </summary>
	/// <param name="binary">The expression to inspect.</param>
	/// <returns>The width, or null for any other operator or for operands of no wider known type.</returns>
	/// <remarks>
	/// A shift takes the width of its left operand alone, since the count does not widen the value.
	/// Otherwise the widest operand decides, <c>ulong</c> over <c>long</c> over <c>uint</c>, which is
	/// the C family's conversion of the narrower one to the wider.
	/// </remarks>
	private IntegerWidth? IntegerWidthOf(BinaryExpression binary)
	{
		if (binary.Operator is BinaryOperator.LeftShift)
		{
			// A left shift is the one bitwise operator that can carry an 8- or 16-bit value out of
			// its range, so it is the one that has to be narrowed back (#479).
			return IntegerWidthOf(StaticType(binary.Left));
		}

		if (binary.Operator is BinaryOperator.RightShift)
		{
			return Wide(IntegerWidthOf(StaticType(binary.Left)));
		}

		if (binary.Operator is not (BinaryOperator.BitwiseAnd or BinaryOperator.BitwiseOr or BinaryOperator.BitwiseXor))
		{
			return null;
		}

		IntegerWidth? left = IntegerWidthOf(StaticType(binary.Left));
		IntegerWidth? right = IntegerWidthOf(StaticType(binary.Right));
		return Wide(left is null ? right : right is null ? left : (IntegerWidth)Math.Max((int)left, (int)right));
	}

	private static IntegerWidth? Wide(IntegerWidth? width) => width is IntegerWidth known && IsNarrow(known) ? null : width;

	private static bool IsNarrow(IntegerWidth width) => width < IntegerWidth.Unsigned32;

	private static bool IsUnsigned(IntegerWidth width) =>
		width is IntegerWidth.Unsigned8 or IntegerWidth.Unsigned16 or IntegerWidth.Unsigned32 or IntegerWidth.Unsigned64;

	/// <summary>
	/// Reads the width an addition, subtraction or multiplication wraps at, when it wraps at all.
	/// </summary>
	/// <param name="binary">The expression to inspect.</param>
	/// <returns>
	/// The width of the expression's type when it is unsigned or narrower than 32 bits, and null for
	/// any other operator or type.
	/// </returns>
	/// <remarks>
	/// Unsigned arithmetic wraps in every C-family target, and an 8- or 16-bit result is narrowed back
	/// to its type, where JavaScript's numbers just grow (#479). Signed <c>int</c> and <c>long</c>
	/// overflow is undefined behaviour in C and C++, so there is no single answer to reproduce and
	/// they are left as JavaScript computes them.
	/// </remarks>
	private IntegerWidth? WrappedArithmeticWidth(BinaryExpression binary) =>
		binary.Operator is BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply
			&& IntegerWidthOf(StaticType(binary)) is IntegerWidth width
			&& width != IntegerWidth.Signed64
			? width
			: null;

	/// <summary>
	/// Writes an addition, subtraction or multiplication wrapped to the width it is applied at.
	/// </summary>
	/// <param name="binary">The expression to emit.</param>
	/// <param name="width">The width it wraps at.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// An 8- or 16-bit result is exact as a number and is narrowed with a mask or a sign-extending
	/// shift pair. A <c>uint</c> sum or difference is exact too and is read back unsigned with
	/// <c>&gt;&gt;&gt; 0</c>; a <c>uint</c> product can pass 2^53, so it is <c>Math.imul</c>, which
	/// multiplies modulo 2^32. A <c>ulong</c> is done in BigInt, the way its bitwise operators are.
	/// </remarks>
	private void WriteWrappedArithmetic(BinaryExpression binary, IntegerWidth width, CodeBlocker code)
	{
		if (IsNarrow(width))
		{
			WriteNarrowed(width, code, () => base.GenerateBinary(binary, code));
			return;
		}

		if (width == IntegerWidth.Unsigned32)
		{
			code.Write("(");
			if (binary.Operator == BinaryOperator.Multiply)
			{
				code.Write("Math.imul(");
				GenerateInternal(binary.Left, code);
				code.Write(", ");
				GenerateInternal(binary.Right, code);
				code.Write(")");
			}
			else
			{
				GenerateBinaryExpression(binary, code, GetOperatorSpelling(binary.Operator));
			}

			code.Write(" >>> 0)");
			return;
		}

		WriteWideBitwise(binary, width, code);
	}

	/// <summary>
	/// Writes a value narrowed to an 8- or 16-bit width, the way the C family converts it back.
	/// </summary>
	/// <param name="width">The narrow width.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="value">Writes the value, which is read once and fits in 32 bits.</param>
	private static void WriteNarrowed(IntegerWidth width, CodeBlocker code, Action value)
	{
		int bits = width is IntegerWidth.Signed8 or IntegerWidth.Unsigned8 ? 8 : 16;
		code.Write("((");
		value();
		code.Write(IsUnsigned(width) ? $") & 0x{new string('F', bits / 4)})" : $") << {32 - bits} >> {32 - bits})");
	}

	private static IntegerWidth? IntegerWidthOf(TypeReference? type) =>
		type is { IsArray: false, Indirection: TypeIndirection.None, TypeArguments.Count: 0 }
			? type.Name switch
			{
				"sbyte" => IntegerWidth.Signed8,
				"byte" => IntegerWidth.Unsigned8,
				"short" => IntegerWidth.Signed16,
				"ushort" => IntegerWidth.Unsigned16,
				"uint" => IntegerWidth.Unsigned32,
				"long" => IntegerWidth.Signed64,
				"ulong" => IntegerWidth.Unsigned64,
				_ => null,
			}
			: null;

	/// <summary>
	/// Writes a bitwise or shift operator so it keeps the bits of the width it is applied at.
	/// </summary>
	/// <param name="binary">The expression to emit.</param>
	/// <param name="width">The width it is applied at.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A <c>uint</c> result is read back as unsigned with <c>&gt;&gt;&gt; 0</c>, and its right shift is
	/// <c>&gt;&gt;&gt;</c>, which shifts in zeros rather than copies of a sign bit it does not have. A
	/// 64-bit operation is done in BigInt, wrapped to 64 bits with <c>BigInt.asIntN</c> or
	/// <c>BigInt.asUintN</c> and converted back to a number, which every other <c>long</c> in the output
	/// already is; a result past 2^53 is rounded by that conversion, as it is anywhere else.
	/// </remarks>
	private void WriteWideBitwise(BinaryExpression binary, IntegerWidth width, CodeBlocker code)
	{
		if (IsNarrow(width))
		{
			WriteNarrowed(width, code, () => GenerateBinaryExpression(binary, code, GetOperatorSpelling(binary.Operator)));
			return;
		}

		if (width == IntegerWidth.Unsigned32)
		{
			if (binary.Operator == BinaryOperator.RightShift)
			{
				GenerateBinaryExpression(binary, code, ">>>");
				return;
			}

			code.Write("(");
			GenerateBinaryExpression(binary, code, GetOperatorSpelling(binary.Operator));
			code.Write(" >>> 0)");
			return;
		}

		code.Write($"Number(BigInt.{(width == IntegerWidth.Signed64 ? "asIntN" : "asUintN")}(64, BigInt(");
		GenerateInternal(binary.Left, code);
		code.Write($") {GetOperatorSpelling(binary.Operator)} BigInt(");
		GenerateInternal(binary.Right, code);
		code.Write(")))");
	}

	/// <summary>
	/// Maps a binary operator to its JavaScript spelling.
	/// </summary>
	/// <param name="op">The operator to map.</param>
	/// <returns>The operator's source spelling.</returns>
	/// <remarks>
	/// Only equality differs from the C-family set: the AST's <see cref="BinaryOperator.Equal"/>
	/// means value equality, which is <c>===</c> in JavaScript. <c>==</c> coerces and would not.
	/// </remarks>
	protected override string GetOperatorSpelling(BinaryOperator op) => op switch
	{
		BinaryOperator.Equal => "===",
		BinaryOperator.NotEqual => "!==",
		_ => GetBinaryOperator(op)
	};
}
