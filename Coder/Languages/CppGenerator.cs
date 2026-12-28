// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Languages;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ktsu.Coder.Ast;
using ktsu.CodeBlocker;

/// <summary>
/// Generates C++ code from AST nodes.
/// </summary>
/// <remarks>
/// The AST's type names are the same language-neutral set the other generators consume (<c>str</c>,
/// <c>int</c>, <c>bool</c>, …), so they are mapped to C++ spellings; anything unrecognised is emitted
/// verbatim on the assumption the caller meant a C++ type. A declaration with no type, or one marked
/// type-inferred, becomes <c>auto</c>.
/// </remarks>
public class CppGenerator : CFamilyGenerator
{
	/// <summary>
	/// Maps the AST's language-neutral type names onto C++ spellings.
	/// </summary>
	/// <summary>
	/// What a declaration that never said what type it is gets.
	/// </summary>
	/// <remarks>
	/// A type is optional on every node that carries one, because a half-built AST is a thing the
	/// editor has to be able to hold. Emitting the most general type there keeps the output compiling
	/// while making it obvious which declaration was never finished.
	/// </remarks>
	private const string UnknownTypeName = "object";

	/// <summary>
	/// How many type declarations enclose what is being written.
	/// </summary>
	/// <remarks>
	/// A depth rather than a flag, so a type declared inside a type leaves the count right when it
	/// closes. What it decides is how a constant or static field spells its storage; see
	/// <see cref="SpellStorage"/>.
	/// </remarks>
	private int insideType;

	private static readonly Dictionary<string, string> TypeMappings = new(StringComparer.OrdinalIgnoreCase)
	{
		{ "str", "std::string" },
		{ "string", "std::string" },
		{ "int", "int" },
		{ "long", "long long" },
		{ "short", "short" },
		{ "ushort", "unsigned short" },
		{ "uint", "unsigned int" },
		{ "ulong", "unsigned long long" },
		{ "byte", "unsigned char" },
		{ "sbyte", "signed char" },
		{ "float", "float" },
		{ "double", "double" },
		{ "decimal", "double" },
		{ "bool", "bool" },
		{ "list", "std::vector" },
		{ "dict", "std::map" },
		{ "void", "void" },
		{ "object", "std::any" }
	};

	/// <summary>
	/// The standard-library types this generator writes that are not literal types.
	/// </summary>
	private static readonly HashSet<string> NonLiteralTypes = new(StringComparer.Ordinal)
	{
		"std::string",
		"std::vector",
		"std::map",
		"std::any",
	};

	/// <summary>
	/// Gets the unique identifier for this language generator.
	/// </summary>
	public override string LanguageId => "cpp";

	/// <summary>
	/// Gets the display name for this language generator.
	/// </summary>
	public override string DisplayName => "C++";

	/// <summary>
	/// Gets the file extension (without the dot) used for this language.
	/// </summary>
	public override string FileExtension => "cpp";

	/// <inheritdoc/>
	/// <remarks>
	/// <c>.hpp</c> rather than <c>.h</c>, so a C++ header is not mistaken for one a C compiler can read.
	/// </remarks>
	public override string HeaderFileExtension => "hpp";

	/// <summary>
	/// Writes the template head a declaration written over types needs.
	/// </summary>
	/// <param name="parameters">The declaration's type parameters.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// Names only, and <c>typename</c> for each: C++ takes non-type parameters as well, and the AST
	/// models only the ones that are types. What each has to be goes in a note beside the
	/// declaration rather than in a <c>requires</c> clause, for the reason
	/// <see cref="LanguageGeneratorBase.WriteUnaskedConstraints"/> gives.
	/// </remarks>
	private static void WriteTemplateHead(IEnumerable<TypeParameter> parameters, CodeBlocker code)
	{
		string[] names = [.. parameters.Select(parameter => $"typename {parameter.Name}")];

		if (names.Length > 0)
		{
			code.WriteLine($"template <{string.Join(", ", names)}>");
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The C++20 keywords and the alternative operator tokens (<c>and</c>, <c>not</c> and the rest),
	/// which the standard reserves just as firmly. An escaped name has an underscore appended, which
	/// is a rename: C++ has no way to use a keyword as a name.
	/// </remarks>
	protected override IReadOnlySet<string> ReservedWords { get; } = new HashSet<string>(StringComparer.Ordinal)
	{
		"alignas", "alignof", "and", "and_eq", "asm", "auto", "bitand", "bitor", "bool", "break", "case",
		"catch", "char", "char8_t", "char16_t", "char32_t", "class", "compl", "concept", "const", "consteval",
		"constexpr", "constinit", "const_cast", "continue", "co_await", "co_return", "co_yield", "decltype",
		"default", "delete", "do", "double", "dynamic_cast", "else", "enum", "explicit", "export", "extern",
		"false", "float", "for", "friend", "goto", "if", "inline", "int", "long", "mutable", "namespace",
		"new", "noexcept", "not", "not_eq", "nullptr", "operator", "or", "or_eq", "private", "protected",
		"public", "register", "reinterpret_cast", "requires", "return", "short", "signed", "sizeof", "static",
		"static_assert", "static_cast", "struct", "switch", "template", "this", "thread_local", "throw", "true",
		"try", "typedef", "typeid", "typename", "union", "unsigned", "using", "virtual", "void", "volatile",
		"wchar_t", "while", "xor", "xor_eq",
	};

	/// <inheritdoc/>
	/// <remarks>
	/// <c>this</c> and the literal words, which a reference written as text means as C++ means them.
	/// </remarks>
	protected override bool IsReceiverWord(string word) => word is "this" or "true" or "false" or "nullptr";

	/// <inheritdoc/>
	/// <remarks>
	/// The standard library spells an invented accessor <c>set_value</c>, and that is the convention a reader of any C++ header already has.
	/// </remarks>
	protected override NamingStyle MemberNaming => NamingStyle.Snake;

	/// <inheritdoc/>
	/// <remarks>
	/// A data member and a member function of one class may not share a name, so a getter that would
	/// take its backing field's name is <c>get_count()</c> instead.
	/// </remarks>
	protected override bool SharesNameWithGetter(AstNode member, PropertyDeclaration declaration) => true;

	/// <inheritdoc/>
	/// <remarks>
	/// Doubled brackets, which is the standard syntax rather than a compiler's own. An attribute
	/// the compiler does not know is ignored with a warning rather than refused, which is what
	/// makes writing a caller's attribute through safe here.
	/// </remarks>
	protected override string? SpellAnnotation(Annotation annotation, PreambleSite site) => $"[[{annotation}]]";
	/// <inheritdoc/>
	/// <remarks>
	/// <c>std::numeric_limits</c> rather than C's macros, because they are constant expressions of type
	/// <c>double</c> rather than <c>float</c>, and need only <c>&lt;limits&gt;</c>.
	/// </remarks>
	protected override string SpellNonFiniteDouble(double value) =>
		double.IsNaN(value) ? "std::numeric_limits<double>::quiet_NaN()"
		: value > 0 ? "std::numeric_limits<double>::infinity()"
		: "-std::numeric_limits<double>::infinity()";

	/// <inheritdoc/>
	/// <remarks>
	/// The <c>float</c> specialisation, so an inferred local holding one is a <c>float</c> rather
	/// than a <c>double</c>.
	/// </remarks>
	protected override string SpellNonFiniteSingle(float value) =>
		float.IsNaN(value) ? "std::numeric_limits<float>::quiet_NaN()"
		: value > 0 ? "std::numeric_limits<float>::infinity()"
		: "-std::numeric_limits<float>::infinity()";

	/// <inheritdoc/>
	/// <remarks>
	/// An arrow when the receiver is known to be a pointer, which a dot cannot reach through (#170). A
	/// reference is reached with a dot like the value it refers to, and a receiver whose type the AST
	/// does not establish is assumed to be a value.
	/// </remarks>
	protected override string SpellMemberAccess(Expression receiver) =>
		StaticType(receiver) is { Indirection: TypeIndirection.Pointer, IsArray: false } ? "->" : ".";

	/// <inheritdoc/>
	protected override IEnumerable<string> RequiredImports(SourceFile file)
	{
		Ensure.NotNull(file);
		if (ContainsNonFiniteLiteral(file))
		{
			yield return LimitsHeader;
		}

		if (ContainsFloatingRemainder(file))
		{
			yield return CMathHeader;
		}

		bool acceptsArguments = SelfAndDescendants(file).OfType<EntryPoint>().Any(entryPoint => entryPoint.AcceptsArguments);
		if (acceptsArguments)
		{
			yield return VectorHeader;
		}

		if (acceptsArguments
			|| SelfAndDescendants(file).Any(node => node is LiteralExpression<string> { Value: { } value } && value.Contains('\0', StringComparison.Ordinal))
			|| ContainsJoinConversion(file, IsConvertedInJoin))
		{
			yield return StringHeader;
		}

		if (SelfAndDescendants(file).OfType<ClassDeclaration>().Any(type => type.Members.OfType<FieldDeclaration>()
			.Any(field => field is { IsStatic: false, IsConstant: false, Type.IsArray: true })))
		{
			yield return VectorHeader;
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <c>"count: " + n</c> adds <c>n</c> to the literal's address in C++, so it compiles and returns
	/// the literal's tail, or reads past its end (#350). A join converts its operand that is not a
	/// string: a number with <c>std::to_string</c>, a <c>char</c> into a one-character
	/// <c>std::string</c>, and a <c>bool</c> into <c>"true"</c> or <c>"false"</c>, the words Go,
	/// JavaScript and Rust print. <c>std::string</c> then has a <c>+</c> with the literal on either
	/// side. An operand of any other type is written as it was.
	/// </remarks>
	protected override void GenerateBinary(BinaryExpression binary, CodeBlocker code)
	{
		Ensure.NotNull(binary);
		Ensure.NotNull(code);

		if (TryWriteConvertedJoin(binary, code, (operand, type) => WriteConvertedForJoin(operand, type, code)))
		{
			return;
		}

		base.GenerateBinary(binary, code);
	}

	/// <summary>
	/// The AST's numeric types, which <c>std::to_string</c> has an overload for.
	/// </summary>
	private static readonly HashSet<string> ToStringTypeNames = new(StringComparer.OrdinalIgnoreCase)
	{
		"int", "long", "short", "byte", "sbyte", "uint", "ulong", "ushort", "float", "double", "decimal",
	};

	/// <summary>
	/// Reports whether a join converts an operand of a type, rather than writing it as it is.
	/// </summary>
	/// <param name="type">The operand's type.</param>
	/// <returns>True for a number, a <c>char</c> or a <c>bool</c>.</returns>
	private static bool IsConvertedInJoin(TypeReference type) =>
		type is { IsArray: false, TypeArguments.Count: 0 }
		&& (ToStringTypeNames.Contains(type.Name)
			|| string.Equals(type.Name, "char", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(type.Name, "bool", StringComparison.OrdinalIgnoreCase));

	/// <summary>
	/// Writes a join's operand that is not a string as a <c>std::string</c>.
	/// </summary>
	/// <param name="operand">The operand.</param>
	/// <param name="type">Its type.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteConvertedForJoin(Expression operand, TypeReference type, CodeBlocker code)
	{
		if (!IsConvertedInJoin(type))
		{
			GenerateInternal(operand, code);
			return;
		}

		if (string.Equals(type.Name, "char", StringComparison.OrdinalIgnoreCase))
		{
			code.Write("std::string(1, ");
			GenerateInternal(operand, code);
			code.Write(")");
			return;
		}

		if (string.Equals(type.Name, "bool", StringComparison.OrdinalIgnoreCase))
		{
			code.Write("std::string(");
			GenerateInternal(operand, code);
			code.Write(" ? \"true\" : \"false\")");
			return;
		}

		code.Write("std::to_string(");
		GenerateInternal(operand, code);
		code.Write(")");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A literal holding a NUL is written as <c>std::string("…", N)</c>, with <c>N</c> its UTF-8 byte
	/// count. <c>string</c> is <c>std::string</c> here, and a bare <c>"a\000b"</c> reaches one through
	/// <c>std::string(const char*)</c>, which stops at the first NUL, so the value would silently become
	/// <c>a</c> (issue #482). The <c>""s</c> literal would also keep the length, but it needs a
	/// <c>using namespace std::string_literals</c> that the AST's imports do not carry. Every other
	/// literal stays a plain one, which converts to <c>std::string</c> and <c>const char*</c> alike.
	/// </remarks>
	protected override string FormatString(string value)
	{
		Ensure.NotNull(value);
		string literal = base.FormatString(value);
		return value.Contains('\0', StringComparison.Ordinal)
			? $"std::string({literal}, {Encoding.UTF8.GetByteCount(value)})"
			: literal;
	}

	/// <summary>
	/// The header that declares <c>std::vector</c>, which an entry point's <c>args</c> is.
	/// </summary>
	private const string VectorHeader = "<vector>";

	/// <summary>
	/// The header that declares <c>std::string</c>, which each of an entry point's <c>args</c> is.
	/// </summary>
	private const string StringHeader = "<string>";

	/// <summary>
	/// The header that declares <c>std::numeric_limits</c>.
	/// </summary>
	private const string LimitsHeader = "<limits>";

	/// <summary>
	/// The header that declares <c>std::fmod</c>.
	/// </summary>
	private const string CMathHeader = "<cmath>";

	/// <inheritdoc/>
	protected override bool SpellsFloatingRemainderAsCall => true;

	/// <inheritdoc/>
	/// <remarks>
	/// <c>std::fmod</c> is overloaded for every pairing of arithmetic types, so one spelling serves
	/// <c>float</c> and <c>double</c> alike and the remainder keeps the operands' type.
	/// </remarks>
	protected override void WriteFloatingRemainder(Expression dividend, Expression divisor, string floatingType, CodeBlocker code)
	{
		Ensure.NotNull(code);
		code.Write("std::fmod(");
		GenerateInternal(dividend, code);
		code.Write(", ");
		GenerateInternal(divisor, code);
		code.Write(")");
	}

	/// <summary>
	/// Decides whether a declaration's <c>virtual</c> or <c>abstract</c> can be written as
	/// <c>virtual</c>, and writes a note saying what was dropped where it cannot.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	/// <returns>True when the declaration is written <c>virtual</c>.</returns>
	/// <remarks>
	/// C++ allows <c>virtual</c> only on a non-static member function that is not a constructor:
	/// a static member cannot be both (it has no object to dispatch on), a constructor runs before
	/// there is a dynamic type to dispatch to, and a function outside a class has nothing to be
	/// overridden by. A destructor keeps it, since a virtual destructor is how a base class is
	/// deleted through a pointer to it.
	/// </remarks>
	private bool WriteVirtualNote(FunctionDeclaration funcDecl, CodeBlocker code, string? enclosingType)
	{
		if (!(funcDecl.IsVirtual || funcDecl.IsAbstract))
		{
			return false;
		}

		string obstacle;
		if (enclosingType is null)
		{
			obstacle = "is not a member of a class";
		}
		else if (funcDecl.Kind == FunctionKind.Constructor)
		{
			obstacle = "is a constructor";
		}
		else if (funcDecl.IsStatic)
		{
			obstacle = "is static";
		}
		else
		{
			return true;
		}

		string modifier = funcDecl.IsAbstract ? "abstract" : "virtual";
		WriteInexpressible(code, $"{modifier}: {funcDecl.Name} {obstacle}, which C++ cannot declare virtual");
		return false;
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A constructor and a destructor are named after the type rather than after themselves, so the
	/// name comes from the class emitter rather than from the declaration. That is what stops the two
	/// desynchronising when the type is renamed — the alternative is holding the type's name twice
	/// and hoping.
	/// <para>
	/// A pure function is written <c>[[nodiscard]]</c>: discarding the result of a call that does
	/// nothing else is always a mistake, and that is the whole of what the standard can say. The
	/// compiler-specific <c>__attribute__((pure))</c> asserts to the optimiser that the call may be
	/// elided or duplicated, which is a stronger promise than the AST is in a position to make.
	/// </para>
	/// </remarks>
	protected override void GenerateFunction(FunctionDeclaration funcDecl, CodeBlocker code, string? enclosingType)
	{
		Ensure.NotNull(funcDecl);
		Ensure.NotNull(code);

		WritePreamble(funcDecl, code, enclosingType is null ? PreambleSite.Function : PreambleSite.Method);
		bool isVirtual = WriteVirtualNote(funcDecl, code, enclosingType);
		WriteUnaskedConstraints(funcDecl.TypeParameters, code);
		WriteTemplateHead(funcDecl.TypeParameters, code);

		// Purity earns [[nodiscard]] on its own: a call that does nothing else and whose result is
		// thrown away did nothing at all. A call that answers nothing has no result to keep, and
		// compilers warn about the attribute there rather than honour it.
		if ((funcDecl.IsPure || funcDecl.MustUseResult) && ReturnsAValue(funcDecl))
		{
			code.Write("[[nodiscard]] ");
		}

		// The order is the one C++ requires and the one it is conventionally written in: what the
		// caller must not ignore, then where the declaration sits, then how it may be called, then
		// when it may be evaluated.
		if (funcDecl.IsFriend)
		{
			code.Write("friend ");
		}

		if (funcDecl.IsExplicit)
		{
			code.Write("explicit ");
		}

		if (funcDecl.IsStatic)
		{
			code.Write("static ");
		}

		if (NeedsInline(funcDecl, enclosingType))
		{
			code.Write("inline ");
		}

		// An abstract declaration is virtual whether or not it was asked to be: there is nothing else
		// `= 0` could mean.
		if (isVirtual)
		{
			code.Write("virtual ");
		}

		if (funcDecl.IsCompileTimeEvaluable)
		{
			code.Write("constexpr ");
		}

		// A constructor, a destructor and a conversion operator have no return type to write. The
		// first two have none at all, and the third's is part of its name.
		if (funcDecl.Kind is FunctionKind.Method or FunctionKind.Operator)
		{
			code.Write($"{MapToCppType(funcDecl.ReturnType ?? new TypeReference("void"))} ");
		}

		code.Write(SpellFunctionName(funcDecl, enclosingType));
		code.Write("(");
		GenerateParameterList(funcDecl.Parameters, code);
		code.Write(")");

		// A static member function has no object to promise not to change, so C++ refuses `const` on
		// one.
		if (funcDecl.IsReadOnly && !funcDecl.IsStatic)
		{
			code.Write(" const");
		}

		if (funcDecl.IsNoThrow)
		{
			code.Write(" noexcept");
		}

		// Where virtual cannot be written, `= 0` has nothing to mean either, so an abstract declaration
		// is declared and left for something else to define.
		if (funcDecl.IsAbstract)
		{
			code.WriteLine(isVirtual ? " = 0;" : ";");
			return;
		}

		switch (funcDecl.Definition)
		{
			case FunctionDefinition.Defaulted:
				code.WriteLine(" = default;");
				return;

			case FunctionDefinition.Deleted:
				code.WriteLine(" = delete;");
				return;

			default:
				break;
		}

		// The line is ended before the scope opens, so C++'s brace lands on its own line.
		code.WriteLine();
		using IDisposable types = OpenStaticTypeScope(funcDecl);
		WriteInitialiserList(funcDecl, code);

		using Scope body = new(code);
		foreach (AstNode statement in funcDecl.Body)
		{
			GenerateInternal(statement, code);
		}
	}

	/// <summary>
	/// Reports whether a function has to say <c>inline</c> to be defined in a header.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="enclosingType">The type it is a member of, or null for a free function.</param>
	/// <returns>True for a free function defined in a header that is not inline already.</returns>
	/// <remarks>
	/// A function defined in a class is inline already, and so are a friend defined there and a
	/// <c>constexpr</c> one; anything else defined in a header is defined again in every translation
	/// unit that includes it, and the program does not link (#423).
	/// </remarks>
	private bool NeedsInline(FunctionDeclaration funcDecl, string? enclosingType) =>
		WritingHeader
		&& enclosingType is null
		&& !funcDecl.IsFriend
		&& !funcDecl.IsCompileTimeEvaluable
		&& !funcDecl.IsAbstract;

	/// <summary>
	/// Writes what the type's members start at, between a constructor's signature and its body.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// Initialising rather than assigning is the only way to start a member that cannot be assigned
	/// at all, and is the difference between building a value and building an empty one and then
	/// overwriting it.
	/// </remarks>
	private void WriteInitialiserList(FunctionDeclaration funcDecl, CodeBlocker code)
	{
		if (funcDecl.Initialisers.Count == 0)
		{
			return;
		}

		code.Indent();
		code.Write(": ");

		for (int index = 0; index < funcDecl.Initialisers.Count; index++)
		{
			if (index > 0)
			{
				code.Write(", ");
			}

			MemberInitialiser initialiser = funcDecl.Initialisers[index];
			code.Write($"{EscapeIdentifier(initialiser.Name ?? string.Empty)}(");

			if (initialiser.Value is not null)
			{
				GenerateInternal(initialiser.Value, code);
			}

			code.Write(")");
		}

		code.WriteLine();
		code.Outdent();
	}

	/// <summary>
	/// Spells the name a declaration is written under.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	/// <returns>The name as C++ writes it.</returns>
	private string SpellFunctionName(FunctionDeclaration funcDecl, string? enclosingType)
	{
		string typeName = enclosingType ?? funcDecl.Name ?? "UnnamedType";

		return funcDecl.Kind switch
		{
			FunctionKind.Constructor => typeName,
			FunctionKind.Destructor => $"~{typeName}",
			FunctionKind.Operator => $"operator{funcDecl.Name}",
			FunctionKind.ConversionOperator =>
				$"operator {MapToCppType(funcDecl.ReturnType ?? new TypeReference("void"))}",
			_ => EscapeIdentifier(funcDecl.Name ?? "unnamedFunction"),
		};
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The members are not indented. A namespace usually wraps a whole file, so indenting for it
	/// would indent everything and buy nothing; the closing brace names what it closes instead, which
	/// is what tells a reader at the bottom of a long file which one just ended.
	/// </remarks>
	protected override void GenerateNamespaceDeclaration(NamespaceDeclaration namespaceDecl, CodeBlocker code)
	{
		Ensure.NotNull(namespaceDecl);
		Ensure.NotNull(code);

		WritePreamble(namespaceDecl, code, PreambleSite.Type);

		string name = string.Join("::", NamespaceDeclaration.Split(namespaceDecl.Name));
		code.WriteLine($"namespace {name}");
		code.WriteLine("{");
		code.NewLine();

		// The same rule the members of a type follow: two of a kind that say nothing about themselves
		// stay together, so a run of assertions about one type reads as one block rather than as a
		// paragraph each.
		AstNode? previous = null;
		foreach (AstNode member in namespaceDecl.Members)
		{
			if (previous is not null && NeedsSeparation(previous, member))
			{
				code.NewLine();
			}

			previous = member;
			GenerateInternal(member, code);
		}

		code.NewLine();
		code.Write("}  ");
		WriteComment(code, "// namespace", name);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Members are grouped under the access label each one asks for, and a member with no visibility
	/// of its own lands under <c>public:</c>. A C++ class defaults to private, so a generated class
	/// with no access specifier at all would compile to something nothing outside it could use.
	/// <para>
	/// <see cref="Visibility.Internal"/> becomes <c>public:</c>: C++ has no assembly to be internal
	/// to, and the nearest thing — a friend declaration — names the code it trusts rather than
	/// describing a scope.
	/// </para>
	/// </remarks>
	protected override void GenerateClassDeclaration(ClassDeclaration classDecl, CodeBlocker code)
	{
		Ensure.NotNull(classDecl);
		Ensure.NotNull(code);

		classDecl = Separated(classDecl);

		WritePreamble(classDecl, code, PreambleSite.Type);

		// A struct's members are public already, so labelling them would be noise. An interface has
		// no keyword in C++ and is a class whose members are all public.
		bool isStruct = classDecl.Kind == TypeDeclarationKind.Struct;

		// An explicit specialisation says up front that what follows declares nothing new: the
		// template it specialises is already declared somewhere, and this fills it in for one set
		// of arguments. The empty list is what distinguishes a full specialisation from a partial
		// one, and the generator only writes full ones -- a partial specialisation would need
		// parameters of its own, which is a different thing and not one the AST models.
		if (classDecl.IsSpecialisation)
		{
			code.WriteLine("template <>");
		}

		WriteTemplateHead(classDecl.TypeParameters, code);

		WriteTypePromises(classDecl, code);

		// Every constraint. A concept is a predicate over a type and can ask anything at all, so
		// there is no shared idea underneath `struct` and `std::floating_point` to translate
		// between -- the same reason CompileTimeAssertion.Condition is text. The standard ones
		// would also need <concepts> included, which the AST does not carry for a declaration
		// generated on its own.
		WriteUnaskedConstraints(classDecl.TypeParameters, code);

		code.Write($"{(isStruct ? "struct" : "class")} {classDecl.Name ?? "UnnamedClass"}");

		if (classDecl.IsSpecialisation)
		{
			IEnumerable<string> arguments = classDecl.SpecialisationArguments.Select(MapToCppType);
			code.Write($"<{string.Join(", ", arguments)}>");
		}

		// C++ does not distinguish a base class from an interface -- an interface is a class whose
		// members are all pure virtual -- so the two lists join into one. What it does distinguish
		// is public from private inheritance, and the default for a class is private, which would
		// make a base nobody outside could use the base through.
		string[] inherited =
		[
			.. classDecl.BaseType is TypeReference baseType ? (string[])[$"public {MapToCppType(baseType)}"] : [],
			.. classDecl.Interfaces.Select(contract => $"public {MapToCppType(contract)}"),
		];

		if (inherited.Length > 0)
		{
			code.Write($" : {string.Join(", ", inherited)}");
		}

		code.WriteLine();

		// A C++ class declaration is a statement, so its closing brace takes a semicolon.
		using ScopeWithTrailingSemicolon body = new(code);

		// Unspecified rather than Public, so the first member of a class always writes its label: an
		// unlabelled C++ class body is private, which is the one thing the label has to rule out.
		Visibility current = isStruct ? Visibility.Public : Visibility.Unspecified;
		bool first = true;
		AstNode? previous = null;

		insideType++;
		try
		{
			foreach (AstNode member in classDecl.Members)
			{
				Visibility access = classDecl.Kind == TypeDeclarationKind.Interface
					? Visibility.Public
					: AccessOf(member);

				// A blank line goes between two members when either says something about itself, when
				// they are different kinds of thing, or where the access changes. A documented member
				// needs air above it or its first comment line butts against the member before it and
				// reads as belonging to that one; the member after a documented one needs the same, or it
				// is swallowed into that block. Two of the same kind that say nothing stay together,
				// which is what keeps a run of aliases, or of defaulted and deleted declarations, reading
				// as one group rather than as four paragraphs.
				if (!first && (NeedsSeparation(previous!, member) || access != current))
				{
					// NewLine rather than WriteLine: a separator carrying the current indent is a line of
					// trailing whitespace, which every formatter strips and every diff then shows.
					code.NewLine();
				}

				first = false;
				previous = member;

				if (access != current)
				{
					// An access label sits at the class's own indentation rather than the members', which
					// is what makes it read as dividing them rather than as one of them.
					code.Outdent();
					code.WriteLine($"{SpellVisibility(access)}:");
					code.Indent();
					current = access;
				}

				switch (member)
				{
					case VariableDeclaration field:
						GenerateField(field, code);
						break;

					case FunctionDeclaration method:
						GenerateFunction(method, code, classDecl.Name);
						break;

					default:
						GenerateInternal(member, code);
						break;
				}
			}
		}
		finally
		{
			insideType--;
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The message goes on its own line. These are long by nature — the predicate says what is false
	/// and the message says why anyone cared — and a compiler quoting the whole declaration back is
	/// easier to read when it is two lines rather than one very wide one.
	/// </remarks>
	protected override void GenerateCompileTimeAssertion(CompileTimeAssertion assertion, CodeBlocker code)
	{
		Ensure.NotNull(assertion);
		Ensure.NotNull(code);

		code.Write($"static_assert({assertion.Condition}");

		if (assertion.Message is not null)
		{
			code.WriteLine(",");
			code.Indent();
			code.Write($"\"{EscapeString(assertion.Message)}\"");
			code.Outdent();
		}

		code.Write(")");
		EndStatement(code);
	}

	/// <inheritdoc/>
	protected override void GenerateUsingAlias(UsingAlias usingAlias, CodeBlocker code)
	{
		Ensure.NotNull(usingAlias);
		Ensure.NotNull(code);

		WritePreamble(usingAlias, code, PreambleSite.Type);
		code.Write($"using {usingAlias.Name} = {MapToCppType(usingAlias.AliasedType ?? new TypeReference(UnknownTypeName))}");
		EndStatement(code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Braced rather than parenthesised. Braces will not narrow a value silently, and a construction
	/// with one argument written with parentheses can be read as a declaration instead — which is a
	/// mistake a generator should never be able to make.
	/// <para>
	/// A construction with no type is the braced list on its own, which is what initialises a
	/// declaration that has already said what its type is — an array of rows most of all, where
	/// naming the array's type again would be wrong rather than merely redundant.
	/// </para>
	/// <para>
	/// An argument that is a <see cref="MemberInitialiser"/> is a designated initialiser, so a row
	/// says which member each value is for instead of depending on the order the members happen to
	/// be declared in. C++20 requires designators to appear in declaration order, which is the
	/// caller's business: the generator writes the order it is given.
	/// </para>
	/// </remarks>
	protected override void GenerateConstructionExpression(ConstructionExpression construction, CodeBlocker code)
	{
		Ensure.NotNull(construction);
		Ensure.NotNull(code);

		if (construction.Type is not null)
		{
			code.Write(MapToCppType(construction.Type));
		}

		WriteBracedList(construction, code, "{}");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Always <c>enum class</c>, never the unscoped form: an unscoped enumeration leaks its members
	/// into the surrounding scope and converts to an integer without being asked, and neither is
	/// something a generated type should do to the code around it.
	/// </remarks>
	protected override void GenerateEnumDeclaration(EnumDeclaration enumDecl, CodeBlocker code)
	{
		Ensure.NotNull(enumDecl);
		Ensure.NotNull(code);

		WritePreamble(enumDecl, code, PreambleSite.Enum);

		code.Write($"enum class {enumDecl.Name ?? "UnnamedEnum"}");

		if (enumDecl.UnderlyingType is TypeReference underlying)
		{
			code.Write($" : {MapToCppType(underlying)}");
		}

		code.WriteLine();

		using ScopeWithTrailingSemicolon body = new(code);
		foreach (EnumMember member in enumDecl.Members)
		{
			code.Write(EscapeIdentifier(member.Name ?? "Unnamed"));

			if (member.Value is not null)
			{
				code.Write($" = {RenameSiblingMembers(enumDecl, member.Value, EscapeIdentifier)}");
			}

			// A trailing comma on the last member too, so adding one after it is a one-line diff.
			code.WriteLine(",");
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A field with no initialiser is written <c>{}</c> rather than left bare. An uninitialised
	/// member holds whatever was in that memory, and a generated type is usually one whose values
	/// come from a file or the wire — so the one place it must be right is the case nobody wrote
	/// anything for.
	/// </remarks>
	protected override void GenerateFieldDeclaration(FieldDeclaration field, CodeBlocker code)
	{
		Ensure.NotNull(field);
		Ensure.NotNull(code);

		WritePreamble(field, code, PreambleSite.Field);

		string storage = SpellStorage(field);
		TypeReference fieldType = HeldArrayType(field) ?? field.Type ?? new TypeReference(UnknownTypeName);
		string fieldName = field.Name ?? string.Empty;

		// A storage that ends in const leaves the type's own const, or a pointer's, to the
		// declarator, so it is said once and of the right thing; see SpellConstantDeclarator.
		if (storage.EndsWith("const ", StringComparison.Ordinal))
		{
			code.Write(storage[..^"const ".Length]);
			code.Write(SpellConstantDeclarator(fieldType, fieldName));
		}
		else
		{
			code.Write(storage);
			code.Write(SpellDeclarator(fieldType, fieldName));
		}

		if (field.InitialValue is not null)
		{
			code.Write(" = ");
			GenerateInternal(field.InitialValue, code);
		}
		else
		{
			code.Write("{}");
		}

		EndStatement(code);
	}

	/// <summary>
	/// Spells an array-typed instance field as a container that holds its elements.
	/// </summary>
	/// <param name="field">The field.</param>
	/// <returns>A <c>std::vector</c> of the element type, or null when the field is not one (#410).</returns>
	/// <remarks>
	/// A data member's brackets need a bound C++ can see, and <see cref="TypeReference.IsArray"/>
	/// carries none, so <c>T name[]</c> inside a type is a flexible array member, which ISO C++ does
	/// not have and no compiler lets an initialiser stand on. A static or constant one is left alone:
	/// it is defined rather than laid out, so its initialiser gives it a bound the way a
	/// namespace-scope table's does.
	/// </remarks>
	private TypeReference? HeldArrayType(FieldDeclaration field)
	{
		if (insideType == 0 || field.IsStatic || field.IsConstant || field.Type is not { IsArray: true } type)
		{
			return null;
		}

		TypeReference element = type.Clone();
		element.IsArray = false;

		return new TypeReference("list") { TypeArguments = { element } };
	}

	/// <summary>
	/// Maps a member's visibility onto the access label C++ would put it under.
	/// </summary>
	/// <param name="member">The member to place.</param>
	/// <returns>The visibility whose label the member belongs beneath.</returns>
	private static Visibility AccessOf(AstNode member) => VisibilityOf(member) switch
	{
		Visibility.Protected => Visibility.Protected,
		Visibility.Private => Visibility.Private,
		_ => Visibility.Public,
	};

	/// <summary>
	/// Emits a variable declaration as a class member.
	/// </summary>
	/// <param name="field">The declaration to emit.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A constant member is emitted as <c>static constexpr</c>. A plain <c>const</c> member is a
	/// per-instance value initialised once per object, which is not what a constant means; the
	/// <c>static constexpr</c> spelling is the one that gives the class a single compile-time value,
	/// and it is available because a constant declared here is initialised from a literal. A type
	/// that is not a literal type is <c>inline static const</c> instead; see <see cref="IsLiteralType"/>.
	/// </remarks>
	private void GenerateField(VariableDeclaration field, CodeBlocker code)
	{
		bool literal = field.IsTypeInferred || field.Type is null || IsLiteralType(field.Type);
		if (field.IsConstant && field.InitialValue is not null && literal)
		{
			code.Write("static constexpr ");
			code.Write(SpellVariableDeclarator(field));
		}
		else if (field.IsConstant)
		{
			if (field.InitialValue is not null)
			{
				code.Write("inline static ");
			}

			code.Write(SpellConstantVariableDeclarator(field));
		}
		else if (field.IsTypeInferred && field.InitialValue is Expression initialValue)
		{
			code.Write(SpellDeclarator(InferredMemberType(field, initialValue, code), field.Name));
		}
		else
		{
			code.Write(SpellVariableDeclarator(field));
		}

		if (field.InitialValue is not null)
		{
			code.Write(" = ");
			GenerateInternal(field.InitialValue, code);
		}

		EndStatement(code);
	}

	/// <summary>
	/// Reads the type a non-static data member that asked for inference is declared with.
	/// </summary>
	/// <param name="field">The member being emitted.</param>
	/// <param name="initialValue">The member's initialiser.</param>
	/// <param name="code">The writer to emit into, for a note where no type can be said.</param>
	/// <returns>The declared type if there is one, else the type the initialiser establishes, else
	/// <c>object</c>, which is <c>std::any</c>.</returns>
	/// <remarks>
	/// A non-static data member cannot be declared with the placeholder <c>auto</c>, whatever its
	/// initialiser, so the type is said for it, as C# does for a field (#432). A <c>static constexpr</c>
	/// member is unaffected, because <c>auto</c> is allowed there.
	/// </remarks>
	private TypeReference InferredMemberType(VariableDeclaration field, Expression initialValue, CodeBlocker code)
	{
		if ((field.Type ?? StaticType(initialValue)) is TypeReference type)
		{
			return type;
		}

		WriteInexpressible(code, $"{field.Name}: C++ infers no type for a non-static data member, and nothing here says one");
		return new TypeReference("object");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The linker looks for <c>main</c> only at file scope; <c>App::main</c> is an ordinary function
	/// nothing calls.
	/// </remarks>
	protected override bool EntryPointsLeaveNamespaces => true;

	/// <inheritdoc/>
	/// <remarks>
	/// C++'s <c>main</c> returns <c>int</c> whether or not the program means to hand back an exit
	/// code, so <see cref="EntryPoint.ReturnsExitCode"/> changes nothing in the signature — a program
	/// that returns nothing exits with zero, which the standard supplies by falling off the end.
	/// <para>
	/// A body that accepts arguments reads them as <c>args</c>, holding what the user typed and not the
	/// program's path, which is what every other target binds (#86). C++ has no such name, so the first
	/// line of <c>main</c> makes one from <c>argv</c>.
	/// </para>
	/// </remarks>
	protected override void GenerateEntryPoint(EntryPoint entryPoint, CodeBlocker code)
	{
		Ensure.NotNull(entryPoint);
		Ensure.NotNull(code);

		code.Write("int main(");

		if (entryPoint.AcceptsArguments)
		{
			code.Write("int argc, char* argv[]");
		}

		// The line is ended before the scope opens, so C++'s brace lands on its own line.
		code.WriteLine(")");

		using IDisposable types = OpenStaticTypeScope(entryPoint);
		using Scope body = new(code);
		if (NamespacesLeftBy(entryPoint) is [_, ..] namespaces)
		{
			// Written at file scope, where the linker looks for it, so the names declared beside it in
			// its namespace are brought back in (#128).
			code.WriteLine($"using namespace {string.Join("::", namespaces)};");
		}

		if (entryPoint.AcceptsArguments)
		{
			code.WriteLine("std::vector<std::string> args(argv + 1, argv + argc);");
		}

		foreach (AstNode statement in entryPoint.Body)
		{
			GenerateInternal(statement, code);
		}
	}

	/// <inheritdoc/>
	protected override void GenerateParameter(Parameter parameter, CodeBlocker code, int position)
	{
		Ensure.NotNull(parameter);
		Ensure.NotNull(code);

		// An empty name means deliberately unnamed, which C++ allows and a deleted copy constructor
		// wants: the parameter exists to make the signature, and naming it would only invite someone
		// to look for where it is used. A null name means nobody said, so one is invented.
		string name = parameter.Name is "" ? string.Empty : parameter.Name ?? $"param{position}";

		code.Write(SpellDeclarator(parameter.Type ?? new TypeReference(UnknownTypeName), name));

		AppendDefaultValue(parameter, code);
	}

	/// <inheritdoc/>
	protected override void GenerateVariableDeclaration(VariableDeclaration varDecl, CodeBlocker code)
	{
		Ensure.NotNull(varDecl);
		Ensure.NotNull(code);
		RegisterStaticType(varDecl);

		code.Write(varDecl.IsConstant ? SpellConstantVariableDeclarator(varDecl) : SpellVariableDeclarator(varDecl));

		if (varDecl.InitialValue is not null)
		{
			code.Write(" = ");
			GenerateInternal(varDecl.InitialValue, code);
		}

		EndStatement(code);
	}

	/// <summary>
	/// Spells a constant declaration up to its name.
	/// </summary>
	/// <param name="varDecl">The declaration being emitted.</param>
	/// <returns>The type and the name, with <c>const</c> said once and of the right thing.</returns>
	/// <remarks>
	/// A declared type goes through <see cref="CFamilyGenerator.SpellConstantDeclarator"/>, which
	/// knows whether the type already says <c>const</c> and where a pointer's goes. An inferred one
	/// has no type text to inspect, so its <c>const</c> stands in front of <c>auto</c>.
	/// </remarks>
	private string SpellConstantVariableDeclarator(VariableDeclaration varDecl) =>
		!InfersType(varDecl) && varDecl.Type is TypeReference declared
			? SpellConstantDeclarator(declared, varDecl.Name)
			: $"const {SpellVariableDeclarator(varDecl)}";

	/// <summary>
	/// Spells a local declaration up to its name.
	/// </summary>
	/// <param name="varDecl">The declaration being emitted.</param>
	/// <returns>The type and the name, with an array's brackets where C++ puts them.</returns>
	/// <remarks>
	/// The type and the name are spelled together rather than one after the other, because an array
	/// separates them: <see cref="CFamilyGenerator.SpellDeclarator"/> is the one place that knows it.
	/// <para>
	/// <c>auto</c> needs an initializer to deduce from, so an inferred declaration without one falls
	/// back to <c>std::any</c>. Neither deduces an array, so neither goes through the declarator. A
	/// string literal is the exception to <c>auto</c>: it would deduce <c>const char*</c>, so the
	/// local is written as the <c>std::string</c> the rest of the generator takes it to be.
	/// </para>
	/// </remarks>
	private string SpellVariableDeclarator(VariableDeclaration varDecl)
	{
		if (!InfersType(varDecl) && varDecl.Type is TypeReference declared)
		{
			return SpellDeclarator(declared, varDecl.Name);
		}

		if (varDecl.InitialValue is Expression initialValue && InferredOwnedString(initialValue) is TypeReference owned)
		{
			return SpellDeclarator(owned, varDecl.Name);
		}

		return $"{(varDecl.InitialValue is not null ? "auto" : "std::any")} {EscapeIdentifier(varDecl.Name)}";
	}

	/// <summary>
	/// What a container named without arguments is a container of.
	/// </summary>
	/// <remarks>
	/// <c>list</c> comes from languages that do not say what is in one, and C++ insists. These are
	/// keyed by the name as written rather than by the mapped one, because that is what the schema
	/// said. A <c>list&lt;int&gt;</c> is a <c>std::vector&lt;int&gt;</c> and never reaches here.
	/// </remarks>
	private static readonly Dictionary<string, string> DefaultTypeArguments = new(StringComparer.OrdinalIgnoreCase)
	{
		{ "list", "<std::any>" },
		{ "dict", "<std::string, std::any>" }
	};

	/// <summary>
	/// Determines whether a call to a declaration answers something a caller could discard.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <returns>True for a constructor, a conversion, and a method or operator that returns other than <c>void</c>.</returns>
	/// <remarks>
	/// A constructor answers the object it builds, which is why C++20 lets it be <c>[[nodiscard]]</c>;
	/// a destructor answers nothing, and a method or operator with no return type is <c>void</c>.
	/// </remarks>
	private static bool ReturnsAValue(FunctionDeclaration funcDecl) => funcDecl.Kind switch
	{
		FunctionKind.Destructor => false,
		FunctionKind.Method or FunctionKind.Operator =>
			funcDecl.ReturnType is TypeReference declared && MapToCppType(declared) != "void",
		_ => true,
	};

	/// <summary>
	/// Spells a type in C++.
	/// </summary>
	/// <param name="type">The type to spell.</param>
	/// <returns>The C++ source for it.</returns>
	/// <remarks>
	/// Only the name is mapped; the shape around it — arguments, <c>const</c>, <c>&amp;</c> and
	/// <c>*</c> — is C++'s own spelling of what the type says, which is what the string form could
	/// not express.
	/// <para>
	/// An array's brackets are not among them, because they belong to the declarator rather than to
	/// the type. Everything that declares a name goes through
	/// <see cref="CFamilyGenerator.SpellDeclarator"/> to get them; the positions that spell a type
	/// with no name to put them after — a return type, a base type, an enumeration's underlying type
	/// — are ones C++ does not let an array stand in at all, so writing them there would produce a
	/// compile error wearing the shape of a feature.
	/// </para>
	/// </remarks>
	private static string MapToCppType(TypeReference type)
	{
		string name = TypeMappings.TryGetValue(type.Name, out string? mapped) ? mapped : type.Name;

		string arguments = SpellTypeArguments(type);

		string indirection = type.Indirection switch
		{
			TypeIndirection.Reference => "&",
			TypeIndirection.Pointer => "*",
			_ => string.Empty,
		};

		return $"{(type.IsReadOnly ? "const " : string.Empty)}{name}{arguments}{indirection}";
	}

	/// <inheritdoc/>
	protected override string SpellType(TypeReference type)
	{
		Ensure.NotNull(type);
		return MapToCppType(type);
	}

	/// <summary>
	/// Spells what a field says about where it lives and when its value is fixed.
	/// </summary>
	/// <param name="field">The field.</param>
	/// <returns>The keywords, with a trailing space, or empty when there are none.</returns>
	/// <remarks>
	/// <c>inline</c> is what makes a namespace-scope constant safe to define in a header, which is
	/// the only place a generated one ever appears; a static data member is already implicitly
	/// inline, so saying it inside a class would be noise at best. <see cref="insideType"/> is what
	/// tells the two apart, and it is a depth rather than a flag so a type nested in a type stays
	/// balanced.
	/// <para>
	/// A constant of a type that is not a literal type is <c>const</c> rather than <c>constexpr</c>;
	/// see <see cref="IsLiteralType"/>.
	/// </para>
	/// </remarks>
	private string SpellStorage(FieldDeclaration field)
	{
		if (field.IsConstant)
		{
			if (field.Type is not null && !IsLiteralType(field.Type))
			{
				return insideType > 0 ? "inline static const " : "inline const ";
			}

			return insideType > 0 ? "static constexpr " : "inline constexpr ";
		}

		// A non-const static data member may only carry an in-class initialiser when it is inline,
		// and every field is written with one, so inside a type the plain keyword never compiles.
		if (field.IsStatic)
		{
			return insideType > 0 ? "inline static " : "static ";
		}

		// A mutable variable at namespace scope has external linkage, so a header defining one
		// defines it again in every translation unit that includes it. C++17's inline variable is
		// one object however many units define it (#423).
		return insideType == 0 && WritingHeader ? "inline " : string.Empty;
	}

	/// <summary>
	/// Reports whether a type can be declared <c>constexpr</c>.
	/// </summary>
	/// <param name="type">The declared type.</param>
	/// <returns>False for a standard-library type that allocates; otherwise true.</returns>
	/// <remarks>
	/// <c>std::string</c> and the containers allocate, and an allocation cannot outlive the constant
	/// evaluation that made it, so a <c>constexpr</c> one does not compile. A short string appears to
	/// work only because it fits libstdc++'s small-string buffer, so whether the output builds would
	/// otherwise depend on the literal's length and the standard library. Before C++20 it is never
	/// valid. A pointer or reference to one is a literal type, and a type this generator does not map
	/// is the caller's, which is assumed to have been written to be one.
	/// </remarks>
	private static bool IsLiteralType(TypeReference type)
	{
		if (type.Indirection != TypeIndirection.None)
		{
			return true;
		}

		string name = TypeMappings.TryGetValue(type.Name, out string? mapped) ? mapped : type.Name;
		return !NonLiteralTypes.Contains(name);
	}

	/// <summary>
	/// Spells a type's argument list, supplying the one a bare container does not name.
	/// </summary>
	/// <param name="type">The type whose arguments to spell.</param>
	/// <returns>The angle-bracketed list, or nothing when the type takes no arguments.</returns>
	private static string SpellTypeArguments(TypeReference type)
	{
		if (type.TypeArguments.Count > 0)
		{
			return $"<{string.Join(", ", type.TypeArguments.Select(MapToCppType))}>";
		}

		return DefaultTypeArguments.TryGetValue(type.Name, out string? fallback) ? fallback : string.Empty;
	}
}
