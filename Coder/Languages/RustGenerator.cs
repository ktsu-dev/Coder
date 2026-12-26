// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Languages;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ktsu.Coder.Ast;
using ktsu.CodeBlocker;

/// <summary>
/// Generates Rust code from AST nodes.
/// </summary>
/// <remarks>
/// Rust is the first target that separates what a type *is* from what it *does* and means it: data
/// goes in a <c>struct</c>, behaviour in an <c>impl</c> block, and a set of members an implementation
/// supplies is a <c>trait</c>. That is the same split C forced, and the opposite of the reason — C
/// had no member functions, while Rust has them and keeps them somewhere else on purpose.
/// <para>
/// It is also the first target with a real answer to most of what the AST says and the others had to
/// approximate. An enumeration's variants are scoped by their enumeration, so nothing needs
/// prefixing; a fixed underlying type is <c>#[repr]</c>; a compile-time assertion is
/// <c>const _: () = assert!(…)</c>; a pure function is <c>#[must_use]</c>; a destructor is
/// <c>impl Drop</c>; an operator is the <c>std::ops</c> trait for it; a conversion is
/// <c>impl From</c>. What is left over is inheritance, which Rust does not have.
/// </para>
/// <para>
/// The AST's type names are the same language-neutral set the other generators consume (<c>str</c>,
/// <c>int</c>, <c>bool</c>, …), so they are mapped to Rust spellings; anything unrecognised is
/// emitted verbatim on the assumption the caller meant a Rust type. Names are written as they are
/// given rather than recased, for the reason every generator here leaves names alone: renaming a
/// declaration would not rename the references to it.
/// </para>
/// </remarks>
public class RustGenerator : StandardLanguageGenerator
{
	/// <summary>
	/// What a declaration that never said what type it is gets.
	/// </summary>
	/// <remarks>
	/// A type is optional on every node that carries one, because a half-built AST is a thing the
	/// editor has to be able to hold. Rust's most general type is a boxed <c>Any</c>, which keeps the
	/// output compiling while making it obvious which declaration was never finished.
	/// </remarks>
	private const string UnknownTypeName = "object";

	/// <summary>
	/// The name a derived struct holds its base in.
	/// </summary>
	/// <remarks>
	/// Rust has no inheritance, and the nearest thing a struct can do is hold one. The member is
	/// named for what it is rather than for the type, so it is the same word whatever it derives
	/// from and renaming the base does not rename the member.
	/// </remarks>
	private const string BaseMemberName = "base";

	/// <summary>
	/// The receiver, as a body names it and as an operator's signature binds it.
	/// </summary>
	private const string SelfName = "self";

	/// <summary>
	/// What a record derives, and what every struct a record holds derives with it.
	/// </summary>
	private const string RecordDerive = "#[derive(Clone, Debug, PartialEq)]";

	private static readonly Dictionary<string, string> TypeMappings = new(StringComparer.OrdinalIgnoreCase)
	{
		{ "str", "String" },
		{ "string", "String" },
		{ "int", "i32" },
		{ "long", "i64" },
		{ "short", "i16" },
		{ "ushort", "u16" },
		{ "uint", "u32" },
		{ "ulong", "u64" },
		{ "byte", "u8" },
		{ "sbyte", "i8" },
		{ "float", "f32" },
		{ "double", "f64" },
		{ "decimal", "f64" },
		{ "bool", "bool" },
		{ "void", "()" },
		{ "object", "Box<dyn std::any::Any>" }
	};

	/// <summary>
	/// The owned types whose borrowed form is a different type rather than a reference to them.
	/// </summary>
	/// <remarks>
	/// <c>&amp;String</c> and <c>&amp;Vec&lt;T&gt;</c> are the two types Rust asks you not to write:
	/// a borrow of a string is a <c>&amp;str</c> and a borrow of a sequence is a <c>&amp;[T]</c>,
	/// which every caller of the owned form can also produce. Keyed by the owned spelling, since
	/// that is what the mapping has already produced by the time a borrow is being written.
	/// </remarks>
	private static readonly Dictionary<string, string> BorrowedForms = new(StringComparer.Ordinal)
	{
		{ "String", "str" }
	};

	/// <summary>
	/// What the function being written answers, so a return can say it in the type Rust expects.
	/// </summary>
	/// <remarks>
	/// Null outside a function, and for one that answers nothing.
	/// </remarks>
	private TypeReference? returnType;

	/// <summary>
	/// How many type declarations enclose what is being written.
	/// </summary>
	/// <remarks>
	/// A depth rather than a flag, so a type declared inside a type leaves the count right when it
	/// closes. It decides what a field is: inside a struct it is a member, and at module scope it is
	/// a <c>const</c> or a <c>static</c>, which Rust spells differently and requires a value for.
	/// </remarks>
	private int insideType;

	/// <summary>
	/// Whether what is being written is a member of a trait declaration.
	/// </summary>
	/// <remarks>
	/// A member with no body is a requirement rather than a mistake, which is the whole point of
	/// declaring it there.
	/// </remarks>
	private bool insideTrait;

	/// <summary>
	/// Whether what is being written is a member of a trait implementation.
	/// </summary>
	private bool insideTraitImplementation;

	/// <summary>
	/// The bounded parameter list every <c>impl</c> block for the type being written needs.
	/// </summary>
	/// <remarks>
	/// Held rather than passed because the four places that open an <c>impl</c> — the inherent
	/// block, an operator, a conversion and <c>Drop</c> — are reached by three different routes
	/// from the type that owns them, and every one of them has to say the same thing. A generic
	/// type whose <c>impl</c> block forgot the parameter does not compile, which makes this the one
	/// piece of state here that is load-bearing rather than a convenience.
	/// </remarks>
	private string implBounds = string.Empty;

	/// <summary>
	/// The parameters of the function being written that its body assigns to.
	/// </summary>
	/// <remarks>
	/// Held rather than passed because a parameter is written through the shared parameter list,
	/// which knows nothing of the body. Rust binds a parameter immutably, so one the body assigns to
	/// has to be declared <c>mut</c>, and one it does not must not be, or rustc warns that the
	/// <c>mut</c> is unused.
	/// </remarks>
	private IReadOnlySet<string> reassignedParameters = new HashSet<string>(StringComparer.Ordinal);

	/// <summary>
	/// The parameters and locals the function being written has bound so far.
	/// </summary>
	/// <remarks>
	/// A local or parameter named like a mutable static shadows it, and is reached without
	/// <c>unsafe</c>. Cleared once each body has been written.
	/// </remarks>
	private readonly HashSet<string> boundLocals = new(StringComparer.Ordinal);

	/// <summary>
	/// The root <see cref="writtenStatics"/> was worked out for.
	/// </summary>
	private AstNode? writtenStaticsRoot;

	/// <summary>
	/// The module-level fields something in the document assigns to, which Rust declares
	/// <c>static mut</c>.
	/// </summary>
	private HashSet<string> writtenStatics = new(StringComparer.Ordinal);

	/// <summary>
	/// The root <see cref="clonedTypes"/> was worked out for.
	/// </summary>
	private AstNode? clonedTypesRoot;

	/// <summary>
	/// The structs a by-value read of a field of <c>self</c> clones somewhere in the document, which
	/// derive <c>Clone</c> for it.
	/// </summary>
	private HashSet<string> clonedTypes = new(StringComparer.Ordinal);

	/// <summary>
	/// Whether the code being written is already inside an <c>unsafe</c> block.
	/// </summary>
	private bool insideUnsafe;

	/// <summary>
	/// Spells type parameters where they are being declared, bounds and all.
	/// </summary>
	/// <param name="parameters">The declaration's type parameters.</param>
	/// <returns>Something like <c>&lt;T: INumber&lt;T&gt;&gt;</c>, or an empty string.</returns>
	/// <remarks>
	/// A trait bound is exactly what <see cref="TypeConstraintKind.Implements"/> means, and
	/// <c>Default</c> is exactly what <see cref="TypeConstraintKind.Constructible"/> means. The
	/// other two have no bound at all: every Rust type is a value, and whether one is referenced
	/// is a property of the binding rather than of the type.
	/// </remarks>
	private string SpellParameterDeclarations(IEnumerable<TypeParameter> parameters)
	{
		string[] declared = [.. parameters.Select(SpellOneParameter)];

		return declared.Length == 0 ? string.Empty : $"<{string.Join(", ", declared)}>";
	}

	private string SpellOneParameter(TypeParameter parameter)
	{
		string[] bounds =
		[
			.. parameter.Constraints
				.Select(SpellBound)
				.Where(bound => bound.Length > 0),
		];

		return bounds.Length == 0 ? parameter.Name : $"{parameter.Name}: {string.Join(" + ", bounds)}";
	}

	private string SpellBound(TypeConstraint constraint) => constraint.Kind switch
	{
		TypeConstraintKind.Implements => SpellTypeName(constraint.Type ?? new TypeReference(UnknownTypeName)),
		TypeConstraintKind.Constructible => "Default",
		_ => string.Empty,
	};

	/// <summary>
	/// Spells type parameters where they are being used, names only.
	/// </summary>
	/// <param name="parameters">The declaration's type parameters.</param>
	/// <returns>Something like <c>&lt;T&gt;</c>, or an empty string.</returns>
	/// <remarks>
	/// The bounds belong to the declaration and are a repetition anywhere else, which Rust warns
	/// about: <c>impl&lt;T: Bound&gt; Mass&lt;T&gt;</c> declares the parameter once and then names
	/// it.
	/// </remarks>
	private static string SpellParameterArguments(IEnumerable<TypeParameter> parameters)
	{
		string[] names = [.. parameters.Select(parameter => parameter.Name)];

		return names.Length == 0 ? string.Empty : $"<{string.Join(", ", names)}>";
	}

	/// <summary>
	/// Whether a member should say nothing about who may see it.
	/// </summary>
	/// <remarks>
	/// An associated item is exactly as visible as the trait it belongs to, and Rust rejects a
	/// visibility on one rather than ignoring it — which makes this the difference between a file
	/// that compiles and one that does not, not a matter of style.
	/// </remarks>
	private bool IsAssociatedItem => insideTrait || insideTraitImplementation;

	/// <summary>
	/// The <c>std::ops</c> trait each binary operator is spelled through.
	/// </summary>
	/// <remarks>
	/// Rust has operator overloading and spells it as a trait implementation, so an operator
	/// declaration is not a function with an odd name — it is <c>impl Add for Point</c> with a method
	/// called <c>add</c>. Each of these is one operator to one trait method, which is what makes them
	/// mechanical; see <see cref="ComparisonOperators"/> for the ones that are not.
	/// </remarks>
	private static readonly Dictionary<string, OperatorTrait> BinaryOperatorTraits = new(StringComparer.Ordinal)
	{
		{ "+", new("std::ops::Add", "add") },
		{ "-", new("std::ops::Sub", "sub") },
		{ "*", new("std::ops::Mul", "mul") },
		{ "/", new("std::ops::Div", "div") },
		{ "%", new("std::ops::Rem", "rem") },
		{ "&", new("std::ops::BitAnd", "bitand") },
		{ "|", new("std::ops::BitOr", "bitor") },
		{ "^", new("std::ops::BitXor", "bitxor") },
		{ "<<", new("std::ops::Shl", "shl") },
		{ ">>", new("std::ops::Shr", "shr") },
		{ "==", new("PartialEq", "eq", ReturnsBool: true) },
	};

	/// <summary>
	/// The <c>std::ops</c> trait each unary operator is spelled through.
	/// </summary>
	/// <remarks>
	/// Kept apart from the binary ones because <c>-</c> is in both, and which one a declaration means
	/// is decided by whether it takes an operand beside the instance.
	/// </remarks>
	private static readonly Dictionary<string, OperatorTrait> UnaryOperatorTraits = new(StringComparer.Ordinal)
	{
		{ "-", new("std::ops::Neg", "neg") },
		{ "!", new("std::ops::Not", "not") },
	};

	/// <summary>
	/// The operators Rust supplies from another one and will not let a type define by itself.
	/// </summary>
	/// <remarks>
	/// <c>!=</c> comes from <c>PartialEq</c> and the four orderings from <c>PartialOrd</c>'s
	/// <c>partial_cmp</c>; <c>&amp;&amp;</c> and <c>||</c> short-circuit and are not overloadable at
	/// all. A declaration of one of these is not dropped — it is written as a note naming the trait
	/// the type should implement instead, because the alternative is a generated file that silently
	/// lost a comparison somebody asked for.
	/// </remarks>
	private static readonly Dictionary<string, string> ComparisonOperators = new(StringComparer.Ordinal)
	{
		{ "!=", "PartialEq, which supplies != from ==" },
		{ "<", Ordering },
		{ "<=", Ordering },
		{ ">", Ordering },
		{ ">=", Ordering },
		{ "&&", ShortCircuit },
		{ "||", ShortCircuit },
	};

	/// <summary>
	/// What to implement instead of one of the orderings, which are four spellings of one decision.
	/// </summary>
	private const string Ordering = "PartialOrd, which supplies the orderings from partial_cmp";

	/// <summary>
	/// What to implement instead of a short-circuiting operator, which is nothing.
	/// </summary>
	private const string ShortCircuit = "nothing: a short-circuiting operator is not overloadable";

	/// <summary>
	/// A trait an operator is spelled through.
	/// </summary>
	/// <param name="Name">The trait's path.</param>
	/// <param name="Method">The method the operator calls.</param>
	/// <param name="ReturnsBool">
	/// Whether the method answers <c>bool</c> and borrows its operands, as <c>PartialEq::eq</c> does,
	/// rather than consuming them and naming an <c>Output</c>, as the arithmetic traits do.
	/// </param>
	private sealed record OperatorTrait(string Name, string Method, bool ReturnsBool = false);

	/// <summary>
	/// Gets the unique identifier for this language generator.
	/// </summary>
	public override string LanguageId => "rust";

	/// <summary>
	/// Gets the display name for this language generator.
	/// </summary>
	public override string DisplayName => "Rust";

	/// <summary>
	/// Gets the file extension (without the dot) used for this language.
	/// </summary>
	public override string FileExtension => "rs";

	/// <inheritdoc/>
	/// <remarks>
	/// The strict keywords and the ones reserved for later, from the 2018 edition on, which is the
	/// first to have raw identifiers. <c>gen</c> is reserved by 2024 and escaped here so the output
	/// reads the same under it.
	/// </remarks>
	protected override IReadOnlySet<string> ReservedWords { get; } = new HashSet<string>(StringComparer.Ordinal)
	{
		"as", "async", "await", "break", "const", "continue", "crate", "dyn", "else", "enum", "extern", "false",
		"fn", "for", "if", "impl", "in", "let", "loop", "match", "mod", "move", "mut", "pub", "ref", "return",
		"self", "Self", "static", "struct", "super", "trait", "true", "type", "unsafe", "use", "where", "while",
		"abstract", "become", "box", "do", "final", "gen", "macro", "override", "priv", "try", "typeof",
		"unsized", "virtual", "yield",
	};

	/// <inheritdoc/>
	/// <remarks>
	/// A raw identifier, <c>r#type</c>, which is the keyword used as a name rather than a different
	/// name, so nothing is renamed. The four path keywords cannot be raw — <c>r#self</c> is an error —
	/// so those, alone, have an underscore appended.
	/// </remarks>
	protected override string EscapeIdentifier(string name)
	{
		Ensure.NotNull(name);

		if (!ReservedWords.Contains(name))
		{
			return name;
		}

		return name is "self" or "Self" or "crate" or "super" ? $"{name}_" : $"r#{name}";
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The receiver, the path keywords that start a path, and the literal words.
	/// </remarks>
	protected override bool IsReceiverWord(string word) => word is "self" or "Self" or "crate" or "super" or "true" or "false";

	/// <inheritdoc/>
	/// <remarks>
	/// Enforced rather than conventional: rustc warns on a member name that is not snake case, so an invented one in any other convention makes the generated file noisy to build.
	/// </remarks>
	protected override NamingStyle MemberNaming => NamingStyle.Snake;

	/// <inheritdoc/>
	/// <remarks>
	/// A constant is an associated <c>const</c> in the same <c>impl</c> as every function, and two
	/// associated items of one name are E0592, so a getter <c>limit()</c> beside a constant
	/// <c>limit</c> is <c>get_limit()</c> (#444). A struct's fields are another namespace.
	/// </remarks>
	protected override bool SharesNameWithGetter(AstNode member, PropertyDeclaration declaration) =>
		member is FieldDeclaration { IsConstant: true } or FunctionDeclaration;

	/// <inheritdoc/>
	protected override string? SpellAnnotation(Annotation annotation, PreambleSite site) => $"#[{annotation}]";

	/// <summary>
	/// Maps a unary operator to its Rust spelling.
	/// </summary>
	/// <param name="op">The operator to map.</param>
	/// <returns>The operator's source spelling.</returns>
	/// <remarks>
	/// Rust has neither <c>~</c> nor a unary <c>+</c>. Its <c>!</c> is bitwise complement on an
	/// integer as well as logical negation on a <c>bool</c>, and unary plus, being the identity, is
	/// written as the operand alone. The emitter still parenthesises it, so precedence is unchanged.
	/// </remarks>
	protected override string GetUnaryOperatorSpelling(UnaryOperator op) => op switch
	{
		UnaryOperator.BitwiseNot => "!",
		UnaryOperator.Plus => string.Empty,
		_ => GetUnaryOperator(op)
	};

	/// <inheritdoc/>
	/// <remarks>
	/// Rust has no unary <c>-</c> on an unsigned integer (E0600), where the C family wraps, so
	/// negating a <c>uint</c> or <c>ulong</c> is written <c>wrapping_neg()</c>, which gives the same
	/// answer (#373).
	/// </remarks>
	protected override void GenerateUnary(UnaryExpression unary, CodeBlocker code)
	{
		Ensure.NotNull(unary);
		Ensure.NotNull(code);

		if (unary.Operator == UnaryOperator.Negate
			&& StaticType(unary.Operand) is { IsArray: false, Indirection: TypeIndirection.None, TypeArguments.Count: 0, Name: "uint" or "ulong" })
		{
			bool bare = unary.Operand is VariableReference;
			code.Write(bare ? "(" : "((");
			GenerateInternal(unary.Operand, code);
			code.Write(bare ? ".wrapping_neg())" : ").wrapping_neg())");
			return;
		}

		base.GenerateUnary(unary, code);
	}
	/// <inheritdoc/>
	/// <remarks>
	/// <c>use</c>, which is what Rust writes where the others write an include or an import. A path
	/// that already ends in a semicolon is left alone, so a caller who wrote the whole item — a
	/// grouped <c>use a::{b, c};</c>, or an attribute — gets what they wrote.
	/// </remarks>
	protected override string? SpellImport(string import)
	{
		Ensure.NotNull(import);
		return import.EndsWith(';') ? import : $"use {import};";
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The associated constants of <c>f64</c>, which need nothing imported.
	/// </remarks>
	protected override string SpellNonFiniteDouble(double value) =>
		double.IsNaN(value) ? "f64::NAN" : value > 0 ? "f64::INFINITY" : "f64::NEG_INFINITY";

	/// <inheritdoc/>
	/// <remarks>
	/// The associated constants of <c>f32</c>, since Rust does not convert an <c>f64</c> to an
	/// <c>f32</c> implicitly.
	/// </remarks>
	protected override string SpellNonFiniteSingle(float value) =>
		float.IsNaN(value) ? "f32::NAN" : value > 0 ? "f32::INFINITY" : "f32::NEG_INFINITY";

	/// <inheritdoc/>
	/// <remarks>
	/// Rust has modules, so a namespace is one — and a dotted name is nested modules rather than one
	/// module with a long name, because that is what the name says and what a caller reaching into it
	/// would have to write either way.
	/// </remarks>
	protected override void GenerateNamespaceDeclaration(NamespaceDeclaration namespaceDecl, CodeBlocker code)
	{
		Ensure.NotNull(namespaceDecl);
		Ensure.NotNull(code);

		WritePreamble(namespaceDecl, code, PreambleSite.Type);
		WriteModule([.. NamespaceDeclaration.Split(namespaceDecl.Name)], namespaceDecl.Members, code);
	}

	/// <summary>
	/// Writes one module, and whatever modules are nested inside it.
	/// </summary>
	/// <param name="path">The names left to open, outermost first.</param>
	/// <param name="members">What the innermost module holds.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteModule(IReadOnlyList<string> path, IReadOnlyCollection<AstNode> members, CodeBlocker code)
	{
		if (path.Count == 0)
		{
			WriteMembers(members, code);
			return;
		}

		// The line is left open, so the scope's brace lands on it: Rust braces hang.
		code.Write($"pub mod {path[0]} ");

		using Scope module = new(code);
		WriteModule([.. path.Skip(1)], members, code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Two of a kind that say nothing about themselves stay together, which keeps a run of type
	/// aliases or of constants reading as one block rather than as a paragraph each.
	/// </remarks>
	protected override bool NeedsSeparation(AstNode previous, AstNode member) => !GroupsWith(previous, member);

	/// <inheritdoc/>
	/// <remarks>
	/// A type declaration becomes a <c>struct</c> holding the data and an <c>impl</c> block holding
	/// the behaviour, which is the split Rust insists on. What does not go in the inherent block goes
	/// in a trait implementation of its own: a destructor is <c>impl Drop</c>, an operator is the
	/// <c>std::ops</c> trait for it, and a conversion is <c>impl From</c>.
	/// <para>
	/// An interface is a <c>trait</c> instead, which is the one mapping here that needs no
	/// explaining: a set of members an implementation supplies is what a trait is, and a base type is
	/// a supertrait.
	/// </para>
	/// <para>
	/// <see cref="ClassDeclaration.BaseType"/> on a struct is a field holding the base, and that is
	/// the one place Rust has nothing better. Inheritance is what Rust deliberately left out, so the
	/// field is written with a note rather than pretending <c>Deref</c> makes it inheritance.
	/// </para>
	/// <para>
	/// Nothing is derived on a plain struct. <c>#[derive(Clone, Debug)]</c> would be the obvious thing
	/// to write on a generated data type and would stop it compiling the moment one field does not
	/// implement them, which is a decision about the type rather than about the declaration. A record
	/// is the exception, since comparing by value is what it asks for, and the structs a record holds
	/// derive with it, because its derive does not compile otherwise.
	/// </para>
	/// </remarks>
	protected override void GenerateClassDeclaration(ClassDeclaration classDecl, CodeBlocker code)
	{
		Ensure.NotNull(classDecl);
		Ensure.NotNull(code);

		classDecl = Separated(classDecl);

		string name = classDecl.Name ?? "UnnamedStruct";

		foreach (AstNode nested in classDecl.Members.Where(IsTypeDeclaration))
		{
			GenerateInternal(nested, code);
			code.NewLine();
		}

		if (classDecl.IsSpecialisation)
		{
			GenerateSpecialisation(classDecl, name, code);
			return;
		}

		if (classDecl.Kind == TypeDeclarationKind.Interface)
		{
			GenerateTrait(classDecl, name, code);
			return;
		}

		// Everything below writes `Name<T>` where it names the type and `impl<T: Bound>` where it
		// opens a block, which is the one shape that compiles: the parameter is declared once, on
		// the impl, and named everywhere else.
		implBounds = SpellParameterDeclarations(classDecl.TypeParameters);
		string applied = $"{name}{SpellParameterArguments(classDecl.TypeParameters)}";

		GenerateStruct(classDecl, name, code);

		List<FunctionDeclaration> functions =
		[
			.. classDecl.Members.OfType<FunctionDeclaration>().Where(member => member.Kind is not FunctionKind.Destructor),
		];

		List<FunctionDeclaration> inherent =
		[
			.. functions.Where(member => member.Kind is FunctionKind.Method or FunctionKind.Constructor),
		];

		List<FieldDeclaration> associated = [.. classDecl.Members.OfType<FieldDeclaration>().Where(IsAssociatedField)];

		if (inherent.Count > 0 || associated.Count > 0)
		{
			code.NewLine();
			code.Write($"impl{implBounds} {applied} ");

			using Scope block = new(code);

			foreach (FieldDeclaration field in associated)
			{
				WriteAssociatedField(field, code);
			}

			ClassDeclaration? outerConstructed = constructedType;
			constructedType = classDecl;
			try
			{
				bool first = associated.Count == 0;
				foreach (FunctionDeclaration function in inherent)
				{
					if (!first)
					{
						code.NewLine();
					}

					first = false;
					GenerateFunction(function, code, name);
				}
			}
			finally
			{
				constructedType = outerConstructed;
			}
		}

		foreach (FunctionDeclaration function in functions.Except(inherent))
		{
			code.NewLine();
			GenerateTraitImplementation(function, applied, code);
		}

		foreach (FunctionDeclaration destructor in classDecl.Members
			.OfType<FunctionDeclaration>()
			.Where(member => member.Kind == FunctionKind.Destructor))
		{
			code.NewLine();
			GenerateDrop(destructor, applied, code);
		}

		implBounds = string.Empty;
	}

	/// <summary>
	/// Writes a declaration that is for a type rather than of one.
	/// </summary>
	/// <param name="classDecl">The declaration to emit.</param>
	/// <param name="name">The name being specialised.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// This is the one place Rust answers C++ exactly. An explicit specialisation attaches facts to a
	/// type without touching the type, and <c>impl Describe for RigidBody</c> is how Rust does that —
	/// so a specialisation is a trait implementation, its fields are associated constants and its
	/// functions are its methods.
	/// <para>
	/// Rust's own <c>specialization</c> feature is a different thing and is not what this needs: that
	/// one is about a more specific implementation overriding a blanket one, and is unstable. This
	/// needs no feature at all.
	/// </para>
	/// </remarks>
	private void GenerateSpecialisation(ClassDeclaration classDecl, string name, CodeBlocker code)
	{
		WritePreamble(classDecl, code, PreambleSite.Type);

		string arguments = string.Join(", ", classDecl.SpecialisationArguments.Select(SpellType));
		code.Write($"impl {name} for {arguments} ");

		using Scope body = new(code);

		// Restored in finally, so a member that throws cannot leave later output on this instance
		// generated as though it were still inside the impl.
		bool enclosingIsTraitImplementation = insideTraitImplementation;
		insideTraitImplementation = true;
		try
		{
			WriteMembers(classDecl.Members, code);
		}
		finally
		{
			insideTraitImplementation = enclosingIsTraitImplementation;
		}
	}

	/// <summary>
	/// Reports whether a member declares a type rather than data or behaviour.
	/// </summary>
	/// <param name="member">The member to test.</param>
	/// <returns>True when it declares a type.</returns>
	/// <remarks>
	/// A type declared inside another is written beside it. Rust nests modules rather than types, so
	/// a type declared within a type has nowhere to go except the module they are both in.
	/// </remarks>
	private static bool IsTypeDeclaration(AstNode member) =>
		member is ClassDeclaration or EnumDeclaration or UsingAlias;

	/// <summary>
	/// Writes the data half of a type declaration.
	/// </summary>
	/// <param name="classDecl">The declaration to emit.</param>
	/// <param name="name">The name it is written under.</param>
	/// <param name="code">The writer to emit into.</param>
	private void GenerateStruct(ClassDeclaration classDecl, string name, CodeBlocker code)
	{
		WritePreamble(classDecl, code, PreambleSite.Type);

		// A trait a struct implements needs an impl block, and an impl block needs the bodies of
		// the methods it supplies, which the declaration does not have: the members here belong to
		// the struct rather than to any one of the traits. So it is written down instead.
		if (classDecl.Interfaces.Count > 0)
		{
			WriteInexpressible(
				code,
				$"implements {string.Join(", ", classDecl.Interfaces.Select(SpellTypeName))}: "
					+ "each needs an impl block of its own, which this declaration does not say how to fill");
		}

		WriteTypePromises(classDecl, code, recordIsSpelled: true);
		WriteUnaskedConstraints(
			classDecl.TypeParameters,
			code,
			TypeConstraintKind.Implements,
			TypeConstraintKind.Constructible);

		// What a record asks for is exactly what derive supplies, which makes this the one target
		// besides C# that has a word for it rather than a comment about it. Clone is the copy,
		// PartialEq the comparison, Debug the readable form. Written last of the lines above the
		// struct, so that it sits against the item it applies to rather than behind the notes.
		// A type that declares its own == already implements PartialEq, and a second
		// implementation does not compile (E0119), so the declared one is what it compares by.
		if (Derives(classDecl, out string? underivable))
		{
			bool declaresEquality = classDecl.Members
				.OfType<FunctionDeclaration>()
				.Any(function => function.Kind == FunctionKind.Operator && function.Name == "==");
			code.WriteLine(declaresEquality ? "#[derive(Clone, Debug)]" : RecordDerive);
		}
		else if (underivable is not null)
		{
			WriteInexpressible(code, underivable);
		}
		else if (DerivesClone(classDecl))
		{
			// A field of this type is read out of self by value somewhere, which clones it (#495).
			code.WriteLine("#[derive(Clone)]");
		}

		if (DerivesDefault(classDecl))
		{
			code.WriteLine("#[derive(Default)]");
		}

		code.Write($"{SpellVisibilityOf(classDecl)}struct {name}{SpellParameterDeclarations(classDecl.TypeParameters)} ");

		using Scope body = new(code);

		insideType++;
		try
		{
			if (classDecl.BaseType is TypeReference baseType)
			{
				WriteInexpressible(code, "the base: Rust has no inheritance, so it is held rather than derived from");
				code.WriteLine($"pub {BaseMemberName}: {SpellType(baseType)},");
			}

			foreach (AstNode member in classDecl.Members)
			{
				switch (member)
				{
					case VariableDeclaration field:
						WriteUnconstructedDefault(classDecl, field.Name, field.InitialValue, code);
						WriteStructMember(field.Name, field.Type, VisibilityOf(field), code);
						break;

					case FieldDeclaration field when !IsAssociatedField(field):
						WritePreamble(field, code, PreambleSite.Field);
						WriteUnconstructedDefault(classDecl, field.Name, field.InitialValue, code);
						WriteStructMember(field.Name, field.Type, field.Visibility, code);
						break;

					default:
						break;
				}
			}

			// Rust rejects a type parameter no field mentions (E0392), which a typed handle or a
			// marker type does on purpose, so a zero-sized field mentions it instead (#387).
			if (PhantomType(classDecl) is string phantom)
			{
				code.WriteLine($"pub {PhantomFieldName}: {phantom},");
			}
		}
		finally
		{
			insideType--;
		}
	}

	/// <summary>
	/// The field a struct holds its otherwise unused type parameters in.
	/// </summary>
	private const string PhantomFieldName = "_phantom";

	/// <summary>
	/// The value of <see cref="PhantomFieldName"/>, which is the same whatever it holds.
	/// </summary>
	private const string PhantomValue = "std::marker::PhantomData";

	/// <summary>
	/// Spells the marker a struct holds for the type parameters none of its fields mention.
	/// </summary>
	/// <param name="classDecl">The struct.</param>
	/// <returns>
	/// <c>std::marker::PhantomData&lt;T&gt;</c> for one such parameter, <c>PhantomData&lt;(T, U)&gt;</c>
	/// for several, or null when every parameter appears in a field.
	/// </returns>
	private static string? PhantomType(ClassDeclaration classDecl)
	{
		if (classDecl.TypeParameters.Count == 0 || classDecl.Kind == TypeDeclarationKind.Interface)
		{
			return null;
		}

		List<TypeReference> fieldTypes = [.. classDecl.Members
			.Select(member => member switch
			{
				FieldDeclaration field when !IsAssociatedField(field) => field.Type,
				VariableDeclaration field => field.Type,
				_ => null,
			})
			.OfType<TypeReference>()];

		if (classDecl.BaseType is TypeReference baseType)
		{
			fieldTypes.Add(baseType);
		}

		string[] unused = [.. classDecl.TypeParameters
			.Select(parameter => parameter.Name)
			.Where(name => !fieldTypes.Any(type => Mentions(type, name)))];

		return unused.Length switch
		{
			0 => null,
			1 => $"{PhantomValue}<{unused[0]}>",
			_ => $"{PhantomValue}<({string.Join(", ", unused)})>",
		};

		static bool Mentions(TypeReference type, string name) =>
			string.Equals(type.Name, name, StringComparison.Ordinal)
			|| type.TypeArguments.Any(argument => Mentions(argument, name));
	}

	/// <summary>
	/// Decides whether a struct derives what a record asks for.
	/// </summary>
	/// <param name="classDecl">The declaration being written.</param>
	/// <param name="underivable">
	/// For a record that cannot derive, why not, written down in place of the derive. Null otherwise.
	/// </param>
	/// <returns>Whether the derive is written.</returns>
	/// <remarks>
	/// A derive compiles only when every field implements what it derives, so a record is not the
	/// only struct that needs one: every struct a record holds needs it too, and every struct those
	/// hold, through type arguments and array elements as well as plain fields. A struct no record
	/// reaches still derives nothing, for the reason the type's remarks give. Where a record reaches
	/// something that cannot derive (an interface, or a type the document does not declare) the
	/// derive could not compile, so the record says why instead, and the structs it holds derive
	/// nothing on its account.
	/// <para>
	/// Types are matched by name, because the declaration being written is a copy of the one in the
	/// document rather than the same object.
	/// </para>
	/// </remarks>
	private bool Derives(ClassDeclaration classDecl, out string? underivable)
	{
		underivable = null;

		Dictionary<string, AstNode> declared = DerivationLookup(classDecl);

		if (classDecl.IsRecord)
		{
			underivable = UnderivableReason(classDecl, declared, []);
			return underivable is null;
		}

		if (classDecl.Name is not string name)
		{
			return false;
		}

		foreach (ClassDeclaration record in declared.Values.OfType<ClassDeclaration>().Where(type => type.IsRecord && type.Kind != TypeDeclarationKind.Interface))
		{
			HashSet<string> reached = new(StringComparer.Ordinal);
			if (UnderivableReason(record, declared, reached) is null && reached.Contains(name))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Decides whether a struct derives <c>Default</c>, because a constructor leaves a field of its
	/// type unset.
	/// </summary>
	/// <param name="classDecl">The struct being written.</param>
	/// <returns>True when a constructor somewhere in the document reaches it through a field it value-initialises.</returns>
	/// <remarks>
	/// A field a constructor does not set is written <c>Default::default()</c> (#344), which names
	/// the field's type and compiles only where that type implements <c>Default</c> (#493). So a
	/// struct such a field holds derives it, and so does every struct that one holds, since the
	/// derive does not compile otherwise. A struct nothing value-initialises derives nothing, for
	/// the reason <see cref="GenerateClassDeclaration"/> gives. Where a field reaches something that
	/// cannot derive (an interface, or a type the document does not declare), nothing derives on
	/// its account.
	/// </remarks>
	private bool DerivesDefault(ClassDeclaration classDecl)
	{
		if (classDecl.Name is not string name)
		{
			return false;
		}

		Dictionary<string, AstNode> declared = DerivationLookup(classDecl);

		IEnumerable<ClassDeclaration> constructed = declared.Values
			.OfType<ClassDeclaration>()
			.Where(type => type.Kind != TypeDeclarationKind.Interface
				&& type.Members.OfType<FunctionDeclaration>().Any(function => function.Kind == FunctionKind.Constructor));

		foreach (ClassDeclaration type in constructed)
		{
			HashSet<string> parameters = new(type.TypeParameters.Select(parameter => parameter.Name), StringComparer.Ordinal);
			foreach (TypeReference fieldType in ValueInitialisableFieldTypes(type))
			{
				HashSet<string> reached = new(StringComparer.Ordinal);
				if (UnderivableReason(fieldType, parameters, declared, reached) is null && reached.Contains(name))
				{
					return true;
				}
			}
		}

		return false;
	}

	/// <summary>
	/// The types of the fields a constructor of a struct may leave to be value-initialised.
	/// </summary>
	/// <param name="classDecl">The struct.</param>
	/// <returns>The base, when there is one, then each instance field that declares no starting value.</returns>
	/// <remarks>
	/// A field with a declared starting value starts there rather than at its zero value, so it asks
	/// nothing of its type.
	/// </remarks>
	private static IEnumerable<TypeReference> ValueInitialisableFieldTypes(ClassDeclaration classDecl)
	{
		if (classDecl.BaseType is TypeReference baseType)
		{
			yield return baseType;
		}

		IEnumerable<TypeReference> fieldTypes = classDecl.Members
			.Select(member => member switch
			{
				VariableDeclaration { InitialValue: null } field => field.Type,
				FieldDeclaration { InitialValue: null } field when !IsAssociatedField(field) => field.Type,
				_ => null,
			})
			.OfType<TypeReference>();

		foreach (TypeReference type in fieldTypes)
		{
			yield return type;
		}
	}

	/// <summary>
	/// Finds the types, enumerations and aliases a derive decision can name.
	/// </summary>
	/// <param name="classDecl">The declaration being written, which counts as declared whatever the root is.</param>
	/// <returns>Each declaration by name; the first wins where two share one.</returns>
	private Dictionary<string, AstNode> DerivationLookup(ClassDeclaration classDecl)
	{
		Dictionary<string, AstNode> declared = new(StringComparer.Ordinal);
		IEnumerable<AstNode> nodes = GenerationRoot is null ? [] : SelfAndDescendants(GenerationRoot);

		foreach (AstNode node in nodes.Append(classDecl))
		{
			string? name = node switch
			{
				ClassDeclaration type => type.Name,
				EnumDeclaration enumeration => enumeration.Name,
				UsingAlias alias => alias.Name,
				_ => null,
			};

			if (name is not null)
			{
				declared.TryAdd(name, node);
			}
		}

		return declared;
	}

	/// <summary>
	/// Walks what a struct holds, collecting the structs a derive on it needs to reach.
	/// </summary>
	/// <param name="type">The struct whose fields to walk.</param>
	/// <param name="declared">What the document declares, by name.</param>
	/// <param name="reached">The structs reached so far, which also stops a cycle.</param>
	/// <returns>Why the derive cannot compile, or null when it can.</returns>
	private static string? UnderivableReason(ClassDeclaration type, Dictionary<string, AstNode> declared, HashSet<string> reached)
	{
		if (type.Name is string name && !reached.Add(name))
		{
			return null;
		}

		HashSet<string> parameters = new(type.TypeParameters.Select(parameter => parameter.Name), StringComparer.Ordinal);

		IEnumerable<TypeReference?> held = type.Members
			.Select(member => member switch
			{
				VariableDeclaration field => field.Type,
				FieldDeclaration field when !IsAssociatedField(field) => field.Type,
				_ => null,
			})
			.Prepend(type.BaseType);

		foreach (TypeReference? fieldType in held)
		{
			if (fieldType is not null
				&& UnderivableReason(fieldType, parameters, declared, reached) is string reason)
			{
				return reason;
			}
		}

		return null;
	}

	/// <summary>
	/// Walks one field type, and the types it is written over.
	/// </summary>
	/// <param name="type">The field type.</param>
	/// <param name="parameters">The type parameters of the struct holding it, which the derive bounds rather than requires.</param>
	/// <param name="declared">What the document declares, by name.</param>
	/// <param name="reached">The structs reached so far.</param>
	/// <returns>Why the derive cannot compile, or null when it can.</returns>
	private static string? UnderivableReason(TypeReference type, HashSet<string> parameters, Dictionary<string, AstNode> declared, HashSet<string> reached)
	{
		foreach (TypeReference argument in type.TypeArguments)
		{
			if (UnderivableReason(argument, parameters, declared, reached) is string reason)
			{
				return reason;
			}
		}

		string name = type.Name;

		if (parameters.Contains(name)
			|| string.Equals(name, "list", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(name, "dict", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}

		if (declared.TryGetValue(name, out AstNode? declaration))
		{
			return declaration switch
			{
				ClassDeclaration { Kind: TypeDeclarationKind.Interface } => NotDerived($"{name} is a trait, which a field cannot hold by value"),
				ClassDeclaration held => UnderivableReason(held, declared, reached),
				UsingAlias { AliasedType: TypeReference aliased } => UnderivableReason(aliased, parameters, declared, reached),
				_ => null,
			};
		}

		if (TypeMappings.TryGetValue(name, out string? mapped))
		{
			return mapped == TypeMappings[UnknownTypeName]
				? NotDerived($"{name} is {mapped}, which implements none of them")
				: null;
		}

		return NotDerived($"{name} is not declared here, so whether it implements them is not known");
	}

	/// <summary>
	/// Words the note a record writes where its derive could not compile.
	/// </summary>
	/// <param name="why">What stops it.</param>
	/// <returns>The note.</returns>
	private static string NotDerived(string why) =>
		$"record: Clone, Debug and PartialEq are not derived, because {why}";

	/// <summary>
	/// Says what a field starts at when the type has no constructor to start it there.
	/// </summary>
	/// <param name="classDecl">The type the field belongs to.</param>
	/// <param name="name">The name of the field being written.</param>
	/// <param name="value">What its declaration says it starts at, if anything.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A constructor builds a field it does not set from its declared value, so a type with one
	/// needs no note. A type without one has nothing to carry the value, and leaving it out would
	/// look like the declaration never asked for one — Go and C say the same thing for the same
	/// reason.
	/// </remarks>
	private void WriteUnconstructedDefault(ClassDeclaration classDecl, string? name, Expression? value, CodeBlocker code)
	{
		if (value is not Expression initialValue
			|| classDecl.Members.OfType<FunctionDeclaration>().Any(function => function.Kind == FunctionKind.Constructor))
		{
			return;
		}

		WriteInexpressible(code, $"{name} defaults to {GenerateExpression(initialValue)}: Rust has no field initialisers, and no constructor sets it");
	}

	/// <summary>
	/// Writes an expression to a string, for the places a comment has to quote one.
	/// </summary>
	/// <param name="expression">The expression to write.</param>
	/// <returns>Its Rust source.</returns>
	private string GenerateExpression(Expression expression)
	{
		using CodeBlocker inline = CodeBlocker.Create(IndentString);
		GenerateInternal(expression, inline);
		return inline.ToString().TrimEnd('\r', '\n');
	}

	/// <summary>
	/// Reports whether a field belongs to its type rather than to each instance of it.
	/// </summary>
	/// <param name="field">The field to test.</param>
	/// <returns>True when the field is static or constant.</returns>
	/// <remarks>
	/// A constant is static whether or not the declaration says so. Either way it has no place in
	/// the struct: a struct's fields are what every instance holds and every constructor supplies.
	/// </remarks>
	private static bool IsAssociatedField(FieldDeclaration field) => field.IsStatic || field.IsConstant;

	/// <summary>
	/// The struct whose inherent functions are being written, which a constructor reads the declared
	/// starting values of its fields from.
	/// </summary>
	private ClassDeclaration? constructedType;

	/// <summary>
	/// Writes a field that belongs to its type into the type's inherent impl block.
	/// </summary>
	/// <param name="field">The field to write.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A constant is an associated <c>const</c>, named through the type as <c>Cfg::Limit</c>, which
	/// is what a C++ <c>static constexpr</c> member is. A mutable static has no such form: Rust has
	/// associated constants but no associated statics, so it is written down rather than dropped.
	/// </remarks>
	private void WriteAssociatedField(FieldDeclaration field, CodeBlocker code)
	{
		WritePreamble(field, code, PreambleSite.Field);

		if (!field.IsConstant)
		{
			WriteInexpressible(code, $"{field.Name}: Rust has no associated statics, so a mutable static belongs to no type");
			return;
		}

		if (field.InitialValue is null)
		{
			WriteInexpressible(code, $"{field.Name}: Rust gives a const no value of its own");
			return;
		}

		TypeReference type = field.Type ?? new TypeReference(UnknownTypeName);

		code.Write($"{SpellVisibilityKeyword(field.Visibility)}const {EscapeIdentifier(field.Name ?? string.Empty)}: {SpellStorageType(type)} = ");

		if (type.IsArray)
		{
			code.Write("&");
		}

		GenerateInternal(field.InitialValue, code);
		EndStatement(code);
	}

	/// <summary>
	/// Writes one field of a struct.
	/// </summary>
	/// <param name="name">The field's name.</param>
	/// <param name="type">The field's type.</param>
	/// <param name="visibility">What the declaration said about who may see it.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A field's initial value is not written here: a Rust struct is built by naming every field at
	/// once, so what a field starts at is the constructor's business rather than the declaration's.
	/// Where there is no constructor, <see cref="WriteUnconstructedDefault"/> says so instead.
	/// </remarks>
	private void WriteStructMember(string? name, TypeReference? type, Visibility visibility, CodeBlocker code) =>
		code.WriteLine($"{SpellVisibilityKeyword(visibility)}{EscapeIdentifier(name ?? string.Empty)}: {SpellType(type ?? new TypeReference(UnknownTypeName))},");

	/// <summary>
	/// Writes an interface as the trait it is.
	/// </summary>
	/// <param name="classDecl">The declaration to emit.</param>
	/// <param name="name">The name it is written under.</param>
	/// <param name="code">The writer to emit into.</param>
	private void GenerateTrait(ClassDeclaration classDecl, string name, CodeBlocker code)
	{
		WritePreamble(classDecl, code, PreambleSite.Type);
		WriteTypePromises(classDecl, code);
		WriteUnaskedConstraints(
			classDecl.TypeParameters,
			code,
			TypeConstraintKind.Implements,
			TypeConstraintKind.Constructible);
		code.Write($"{SpellVisibilityOf(classDecl)}trait {name}{SpellParameterDeclarations(classDecl.TypeParameters)}");

		// A supertrait: something every implementation of this one must also be. A base type and an
		// interface are the same thing to a trait, which is the one place Rust answers the
		// distinction exactly rather than working around it -- the reason the two are kept apart in
		// the AST is the struct below, where only one of them has an answer at all.
		string[] supertraits =
		[
			.. classDecl.BaseType is TypeReference baseType ? (string[])[SpellTypeName(baseType)] : [],
			.. classDecl.Interfaces.Select(SpellTypeName),
		];

		if (supertraits.Length > 0)
		{
			code.Write($": {string.Join(" + ", supertraits)}");
		}

		code.Write(" ");

		using Scope body = new(code);

		// Restored in finally, so a member that throws cannot leave later output on this instance
		// generated as trait items.
		bool enclosingIsTrait = insideTrait;
		insideTrait = true;
		try
		{
			bool first = true;
			foreach (AstNode member in classDecl.Members.Where(member => member is FunctionDeclaration or FieldDeclaration))
			{
				if (!first)
				{
					code.NewLine();
				}

				first = false;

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
			insideTrait = enclosingIsTrait;
		}
	}

	/// <summary>
	/// Writes an operator or a conversion as the trait implementation Rust spells it through.
	/// </summary>
	/// <param name="funcDecl">The declaration to emit.</param>
	/// <param name="typeName">The type it belongs to.</param>
	/// <param name="code">The writer to emit into.</param>
	private void GenerateTraitImplementation(FunctionDeclaration funcDecl, string typeName, CodeBlocker code)
	{
		if (funcDecl.Kind == FunctionKind.ConversionOperator)
		{
			GenerateConversion(funcDecl, typeName, code);
			return;
		}

		string symbol = funcDecl.Name ?? string.Empty;

		// A friend is declared beside the type and names every operand itself, the first being the
		// one a trait method takes as self. It is written as the method with that operand rebound
		// to its own name, so the body reads what it was written against.
		Parameter? receiver = funcDecl.IsFriend ? funcDecl.Parameters.FirstOrDefault() : null;
		List<Parameter> operands = [.. funcDecl.Parameters.Skip(funcDecl.IsFriend ? 1 : 0)];
		bool unary = operands.Count == 0;
		Dictionary<string, OperatorTrait> traits = unary ? UnaryOperatorTraits : BinaryOperatorTraits;

		if (!traits.TryGetValue(symbol, out OperatorTrait? op))
		{
			string reason = ComparisonOperators.TryGetValue(symbol, out string? supplied)
				? supplied
				: "no std::ops trait";
			WritePreamble(funcDecl, code, PreambleSite.Method);
			WriteInexpressible(code, $"operator{symbol} on {typeName}: implement {reason}");
			return;
		}

		WritePreamble(funcDecl, code, PreambleSite.Method);
		code.Write($"impl{implBounds} {op.Name} for {typeName} ");

		using Scope block = new(code);

		string result = SpellType(funcDecl.ReturnType ?? new TypeReference(typeName));

		if (!op.ReturnsBool)
		{
			code.WriteLine($"type Output = {result};");
			code.NewLine();
		}

		// A comparison borrows what it compares and answers a bool; an arithmetic operator consumes
		// its operands and answers the type it named as its Output. An operand it consumes is its
		// own to change, but only if it is bound mut, as a parameter is.
		string receiverName = receiver?.Name ?? SelfName;
		HashSet<string> reassigned = op.ReturnsBool
			? []
			: ReassignedNames(funcDecl.Body, [
				new(receiverName, receiver?.Type ?? new TypeReference(typeName)),
				.. operands.Select(parameter => new KeyValuePair<string, TypeReference?>(OperandName(parameter), parameter.Type)),
			]);
		bool rebind = receiverName != SelfName;
		string self = op.ReturnsBool ? "&self" : reassigned.Contains(receiverName) && !rebind ? $"mut {SelfName}" : SelfName;
		code.Write($"fn {op.Method}({self}");

		foreach (Parameter parameter in operands)
		{
			string name = OperandName(parameter);
			code.Write(", ");
			code.Write($"{(reassigned.Contains(name) ? "mut " : string.Empty)}{name}: {SpellOperandType(parameter, op, typeName)}");
		}

		code.Write($") -> {(op.ReturnsBool ? "bool" : result)} ");

		using Scope body = new(code);

		if (rebind)
		{
			code.WriteLine($"let {(reassigned.Contains(receiverName) ? "mut " : string.Empty)}{receiverName} = {SelfName};");
		}

		WriteBody(funcDecl.Body, code);
	}

	/// <summary>
	/// Names the operand beside the instance.
	/// </summary>
	/// <param name="parameter">The operand as the declaration carries it.</param>
	/// <returns>Its name, or <c>rhs</c>, which is what the standard library's traits call it.</returns>
	private static string OperandName(Parameter parameter) => parameter.Name ?? "rhs";

	/// <summary>
	/// Spells the type of the operand beside the instance.
	/// </summary>
	/// <param name="parameter">The operand as the declaration carries it.</param>
	/// <param name="op">The trait being implemented.</param>
	/// <param name="typeName">The type the operator belongs to.</param>
	/// <returns>The type as Rust writes it.</returns>
	/// <remarks>
	/// A comparison borrows its operand for the same reason it borrows the instance — answering
	/// whether two values are equal is not a reason to consume either of them.
	/// </remarks>
	private string SpellOperandType(Parameter parameter, OperatorTrait op, string typeName)
	{
		string spelled = SpellType(parameter.Type ?? new TypeReference(typeName));
		return op.ReturnsBool ? $"&{spelled}" : spelled;
	}

	/// <summary>
	/// Writes a conversion as the <c>From</c> implementation Rust spells it through.
	/// </summary>
	/// <param name="funcDecl">The declaration to emit.</param>
	/// <param name="typeName">The type being converted from.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// <c>From</c> rather than <c>Into</c>: implementing one gives the other for free, and this is
	/// the direction the standard library asks to be implemented.
	/// </remarks>
	private void GenerateConversion(FunctionDeclaration funcDecl, string typeName, CodeBlocker code)
	{
		string target = SpellType(funcDecl.ReturnType ?? new TypeReference(UnknownTypeName));

		WritePreamble(funcDecl, code, PreambleSite.Method);
		code.Write($"impl{implBounds} From<{typeName}> for {target} ");

		using Scope block = new(code);
		code.Write($"fn from(value: {typeName}) -> {target} ");

		using Scope body = new(code);
		WriteBody(funcDecl.Body, code);
	}

	/// <summary>
	/// Writes a destructor as the <c>Drop</c> implementation Rust spells it through.
	/// </summary>
	/// <param name="funcDecl">The declaration to emit.</param>
	/// <param name="typeName">The type being dropped.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A destructor is the one member whose name Rust fixes: <c>drop</c>, taking <c>&amp;mut self</c>,
	/// called for you. It cannot go in the inherent block, because a type that both implements
	/// <c>Drop</c> and has its own <c>drop</c> has two of them.
	/// </remarks>
	private void GenerateDrop(FunctionDeclaration funcDecl, string typeName, CodeBlocker code)
	{
		WritePreamble(funcDecl, code, PreambleSite.Method);
		code.Write($"impl{implBounds} Drop for {typeName} ");

		using Scope block = new(code);
		code.Write("fn drop(&mut self) ");

		using Scope body = new(code);
		WriteBody(funcDecl.Body, code);
	}

	/// <summary>
	/// Writes a note in place of a function declaration Rust has no way to state.
	/// </summary>
	/// <param name="funcDecl">The declaration.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <returns>Whether the declaration was written down, so nothing else is to be written for it.</returns>
	private bool WritesDeclarationDown(FunctionDeclaration funcDecl, CodeBlocker code)
	{
		string? reason = funcDecl switch
		{
			// A deleted declaration exists to make a call illegal, and Rust has no way to say that of
			// one member. Writing the signature would do the opposite of what it asks for.
			{ Definition: FunctionDefinition.Deleted } => "is deleted: Rust cannot refuse a call",

			// A defaulted declaration is one the language supplies. Rust supplies it too, through a
			// derive rather than through the declaration, which is the caller's line to write.
			{ Definition: FunctionDefinition.Defaulted } => "is defaulted: derive it, or implement Default",

			// An abstract member of a struct has nowhere to be implemented: a bodiless fn in an
			// inherent impl is an error, so it is written down the way Go writes it down.
			{ IsAbstract: true } when !insideTrait => "has no body: only a trait may require one",

			_ => null,
		};

		if (reason is null)
		{
			return false;
		}

		WriteInexpressible(code, $"{SpellFunctionName(funcDecl)} {reason}");
		return true;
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
	/// what it is called on takes <c>&amp;self</c> and one that does not takes <c>&amp;mut self</c>.
	/// That is the same promise C++ spells as a trailing <c>const</c>, and the one modifier here that
	/// Rust states more strongly than the language it came from.
	/// <para>
	/// Nothing is written for <see cref="FunctionDeclaration.IsNoThrow"/>,
	/// <see cref="FunctionDeclaration.IsExplicit"/> or <see cref="FunctionDeclaration.IsFriend"/>:
	/// Rust has no exceptions, no converting constructors, and no way to make an exception to privacy
	/// for one named friend.
	/// </para>
	/// </remarks>
	private void GenerateFunction(FunctionDeclaration funcDecl, CodeBlocker code, string? enclosingType)
	{
		Ensure.NotNull(funcDecl);
		Ensure.NotNull(code);

		// A parameter is bound for its own declaration and no longer. A declaration with no body
		// never reaches the WriteBody that clears them, and a name left behind would hide a
		// same-named mutable static from every body written after it (#397).
		string[] outerBound = [.. boundLocals];
		try
		{
			WriteFunction(funcDecl, code, enclosingType);
		}
		finally
		{
			boundLocals.Clear();
			boundLocals.UnionWith(outerBound);
		}
	}

	/// <summary>
	/// Emits a function, once <see cref="GenerateFunction"/> has scoped its parameter bindings.
	/// </summary>
	/// <param name="funcDecl">The declaration to emit.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	private void WriteFunction(FunctionDeclaration funcDecl, CodeBlocker code, string? enclosingType)
	{

		WritePreamble(funcDecl, code, enclosingType is null ? PreambleSite.Function : PreambleSite.Method);

		if (WritesDeclarationDown(funcDecl, code))
		{
			return;
		}

		// #[must_use] says what a pure function's purity means to a caller, and is worth nothing on
		// one that answers nothing.
		if ((funcDecl.IsPure || funcDecl.MustUseResult) && ReturnsAValue(funcDecl))
		{
			code.WriteLine("#[must_use]");
		}

		if (!IsAssociatedItem)
		{
			code.Write(SpellVisibilityOf(funcDecl));
		}

		if (funcDecl.IsCompileTimeEvaluable)
		{
			code.Write("const ");
		}

		WriteUnaskedConstraints(
			funcDecl.TypeParameters,
			code,
			TypeConstraintKind.Implements,
			TypeConstraintKind.Constructible);

		code.Write($"fn {SpellFunctionName(funcDecl)}{SpellParameterDeclarations(funcDecl.TypeParameters)}(");
		WriteReceiver(funcDecl, enclosingType, code);

		IReadOnlySet<string> outerReassigned = reassignedParameters;
		reassignedParameters = ReassignedParameters(funcDecl);
		GenerateParameterList(funcDecl.Parameters, code);
		reassignedParameters = outerReassigned;
		code.Write(")");

		if (funcDecl.Kind == FunctionKind.Constructor)
		{
			code.Write(" -> Self");
			WriteDefaultBounds(funcDecl, code);
		}
		else if (ReturnsAValue(funcDecl))
		{
			code.Write($" -> {SpellType(funcDecl.ReturnType!)}");
		}

		// A declaration with no definition is a requirement, which is a thing only a trait can hold.
		if (insideTrait && (funcDecl.IsAbstract || funcDecl.Body.Count == 0))
		{
			code.WriteLine(";");
			return;
		}

		// The line is left open, so the scope's brace lands on it: Rust braces hang.
		code.Write(" ");

		using Scope body = new(code);

		// The parameters' and locals' types are what tells a join of strings from an addition of
		// numbers, and what says where a number has to be widened.
		using IDisposable types = OpenStaticTypeScope(funcDecl);

		if (funcDecl.Kind == FunctionKind.Constructor)
		{
			WriteConstructorBody(funcDecl, code);
			return;
		}

		TypeReference? outerReturnType = returnType;
		returnType = ReturnsAValue(funcDecl) ? funcDecl.ReturnType : null;
		WriteBody(funcDecl.Body, code);
		returnType = outerReturnType;
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A raw pointer is not dereferenced for a method call the way a reference is, so a call through
	/// one is written <c>unsafe { (*p).length() }</c>, which says what the call does: reads through a
	/// pointer the compiler cannot vouch for (#170). Every other receiver is written as the base
	/// writes it.
	/// </remarks>
	protected override void GenerateCallExpression(CallExpression callExpr, CodeBlocker code)
	{
		Ensure.NotNull(callExpr);
		Ensure.NotNull(code);

		if (callExpr.Receiver is not Expression receiver
			|| StaticType(receiver) is not { Indirection: TypeIndirection.Pointer, IsArray: false })
		{
			base.GenerateCallExpression(callExpr, code);
			return;
		}

		code.Write("unsafe { (*");
		GenerateInternal(receiver, code);
		code.Write($").{SpellCallee(callExpr.Callee)}(");
		GenerateArgumentList(callExpr.Arguments, code);
		code.Write(") }");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// An argument is written for the type of the parameter it is passed as, when the call names
	/// exactly one function or method declared in what is being generated, so a string literal passed
	/// as a <c>String</c> is made into one (#233), and a number is widened as the base widens it.
	/// </remarks>
	protected override void GenerateArgument(CallExpression callExpr, int index, CodeBlocker code)
	{
		Ensure.NotNull(callExpr);
		Ensure.NotNull(code);
		WriteValue(callExpr.Arguments[index], DeclaredParameterType(callExpr, index), code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The value is written for the type the function answers, so a string literal returned as an
	/// owned <c>String</c> is made into one.
	/// </remarks>
	protected override void GenerateReturnStatement(ReturnStatement returnStmt, CodeBlocker code)
	{
		Ensure.NotNull(returnStmt);
		Ensure.NotNull(code);

		code.Write("return");

		if (returnStmt.Expression is not null)
		{
			code.Write(" ");
			WriteValue(returnStmt.Expression, returnType, code);
		}

		EndStatement(code);
	}

	/// <summary>
	/// Writes a value where a declared type receives it.
	/// </summary>
	/// <param name="value">The value to write.</param>
	/// <param name="target">The type receiving it, or null where none is declared.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A string literal is a borrowed <c>&amp;str</c> in Rust, and <c>str</c> and <c>string</c>
	/// map to the owned <c>String</c>, so a literal received as one is written
	/// <c>String::from("…")</c>. Rust converts neither way on its own. Where the receiving type is
	/// borrowed, or not declared, the literal stays bare, which is what those positions want.
	/// <para>
	/// A conditional answers what its branches do, so each branch is written for the same type.
	/// </para>
	/// <para>
	/// A list with no type that names its members takes the receiving type as its own, so it is
	/// written as that type's struct literal.
	/// </para>
	/// </remarks>
	private void WriteValue(AstNode value, TypeReference? target, CodeBlocker code)
	{
		// A list with no type that names its members is a struct literal of the type receiving it,
		// which is the only place the type can come from: `[x: 1]` is not Rust at all (#473).
		if (value is ConstructionExpression { Type: null } list
			&& target is { IsArray: false }
			&& list.Arguments.Any(argument => argument is MemberInitialiser))
		{
			ConstructionExpression typed = new(target);
			foreach (AstNode argument in list.Arguments)
			{
				typed.Arguments.Add(argument);
			}

			GenerateConstructionExpression(typed, code);
			return;
		}

		if (value is ConditionalExpression conditional && IsOwnedString(target))
		{
			code.Write("(if ");
			GenerateInternal(conditional.Condition, code);
			code.Write(" { ");
			WriteValue(conditional.WhenTrue, target, code);
			code.Write(" } else { ");
			WriteValue(conditional.WhenFalse, target, code);
			code.Write(" })");
			return;
		}

		// A string constant or static is stored as the `&'static str` its literal is, so a read of one
		// is borrowed as well, and is made into a `String` the same way (#497).
		bool owned = (value is LiteralExpression<string> || IsBorrowedStringStorage(value)) && IsOwnedString(target);

		// A method borrows its receiver, so a by-value read of a field of self that is not Copy would
		// move out of the borrow, which rustc refuses (E0507). The value is cloned instead (#495).
		bool cloned = !owned && IsMovedOutOfSelf(value, target);

		if (owned)
		{
			code.Write("String::from(");
		}

		GenerateWidenedTo(value, target, code);

		if (owned)
		{
			code.Write(")");
		}

		if (cloned)
		{
			code.Write(".clone()");
		}
	}

	/// <summary>
	/// Reports whether a value is a read of a field of <c>self</c> that would move out of it.
	/// </summary>
	/// <param name="value">The value being written.</param>
	/// <param name="target">The type receiving it, or null where none is declared.</param>
	/// <returns>
	/// True for a dotted reference through <c>self</c> whose declared type is a <c>String</c>, a struct
	/// the document declares, or a <c>Vec</c> or container of clonable values, received by value.
	/// </returns>
	/// <remarks>
	/// Numbers, <c>bool</c> and the generated enumerations are <c>Copy</c> and are read as they are.
	/// A type parameter, a trait object, or a type the document does not declare is left alone, since
	/// whether it can be cloned is not known.
	/// </remarks>
	private bool IsMovedOutOfSelf(AstNode value, TypeReference? target) =>
		value is VariableReference reference
		&& reference.Name.StartsWith(SelfFieldPrefix, StringComparison.Ordinal)
		&& target is not { Indirection: not TypeIndirection.None }
		&& StaticType(reference) is TypeReference type
		&& IsClonedToMove(type);

	/// <summary>
	/// Reports whether a value of a type is moved rather than copied, and can be cloned instead.
	/// </summary>
	/// <param name="type">The type.</param>
	/// <returns>True for a <c>String</c>, a declared struct, and a <c>Vec</c> or container of clonable values.</returns>
	private bool IsClonedToMove(TypeReference type)
	{
		if (type.Indirection != TypeIndirection.None)
		{
			return false;
		}

		if (type.IsArray)
		{
			TypeReference element = type.Clone();
			element.IsArray = false;
			return IsClonable(element);
		}

		if (string.Equals(type.Name, "list", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(type.Name, "dict", StringComparison.OrdinalIgnoreCase))
		{
			return type.TypeArguments.Count > 0 && type.TypeArguments.All(IsClonable);
		}

		return IsOwnedString(type) || ClonableStruct(type) is not null;
	}

	/// <summary>
	/// Reports whether a type implements <c>Clone</c>, or is a struct that can derive it.
	/// </summary>
	/// <param name="type">The type.</param>
	/// <returns>True for a copied primitive, a generated enumeration, or a type <see cref="IsClonedToMove"/> accepts.</returns>
	private bool IsClonable(TypeReference type) =>
		IsClonedToMove(type)
		|| (type is { Indirection: TypeIndirection.None, IsArray: false, TypeArguments.Count: 0 }
			&& ((TypeMappings.TryGetValue(type.Name, out string? mapped) && mapped != TypeMappings[UnknownTypeName])
				|| (GenerationRoot is not null && SelfAndDescendants(GenerationRoot).OfType<EnumDeclaration>().Any(enumeration => enumeration.Name == type.Name))));

	/// <summary>
	/// Finds the declaration of a struct a value of a type is, when the document declares one.
	/// </summary>
	/// <param name="type">The type.</param>
	/// <returns>The struct, or null for anything else, an interface included.</returns>
	private ClassDeclaration? ClonableStruct(TypeReference type) =>
		type is { Indirection: TypeIndirection.None, IsArray: false }
			? DeclaredTypes(GenerationRoot).FirstOrDefault(declared => declared.Name == type.Name && declared.Kind != TypeDeclarationKind.Interface)
			: null;

	/// <summary>
	/// Reads the structs a by-value read of a field of <c>self</c> clones, once per document.
	/// </summary>
	/// <returns>Their names, and the names of the structs held by the arrays and containers cloned.</returns>
	/// <remarks>
	/// Every dotted reference through <c>self</c> in a type's functions counts, whether or not it is in
	/// a position that clones it, so a struct may derive <c>Clone</c> it never uses. That costs nothing,
	/// where a missing derive stops the clone compiling.
	/// </remarks>
	private HashSet<string> ClonedTypes()
	{
		if (ReferenceEquals(clonedTypesRoot, GenerationRoot))
		{
			return clonedTypes;
		}

		clonedTypesRoot = GenerationRoot;
		clonedTypes = new(StringComparer.Ordinal);

		foreach (ClassDeclaration type in DeclaredTypes(GenerationRoot).Where(type => type.Kind != TypeDeclarationKind.Interface))
		{
			IEnumerable<VariableReference> reads = type.Members
				.OfType<AstNode>()
				.Where(member => member is not ClassDeclaration)
				.SelectMany(SelfAndDescendants)
				.OfType<VariableReference>()
				.Where(reference => reference.Name.StartsWith(SelfFieldPrefix, StringComparison.Ordinal));

			foreach (VariableReference read in reads)
			{
				if (SelfFieldType(type, read.Name) is TypeReference fieldType)
				{
					CollectClonedStructs(fieldType);
				}
			}
		}

		return clonedTypes;
	}

	/// <summary>
	/// Follows a dotted reference through <c>self</c> to the type of the field it names.
	/// </summary>
	/// <param name="type">The type <c>self</c> is.</param>
	/// <param name="name">The reference, such as <c>self.home.x</c>.</param>
	/// <returns>The field's type, or null where any step is not a declared field.</returns>
	private TypeReference? SelfFieldType(ClassDeclaration type, string name)
	{
		string[] segments = name.Split('.');
		ClassDeclaration? current = type;
		TypeReference? found = null;

		foreach (string segment in segments.Skip(1))
		{
			found = InstanceFieldType(current, segment);
			if (found is null)
			{
				return null;
			}

			current = ClonableStruct(found);
		}

		return found;
	}

	/// <summary>
	/// Records the structs cloning a value of a type needs to derive <c>Clone</c>.
	/// </summary>
	/// <param name="type">The type of the value cloned.</param>
	private void CollectClonedStructs(TypeReference type)
	{
		foreach (TypeReference argument in type.TypeArguments)
		{
			CollectClonedStructs(argument);
		}

		if (type.Indirection == TypeIndirection.None && DeclaredTypes(GenerationRoot).Any(declared => declared.Name == type.Name && declared.Kind != TypeDeclarationKind.Interface))
		{
			clonedTypes.Add(type.Name);
		}
	}

	/// <summary>
	/// Decides whether a struct derives <c>Clone</c>, because a field of its type is read out of
	/// <c>self</c> by value.
	/// </summary>
	/// <param name="classDecl">The struct being written.</param>
	/// <returns>True when a struct cloned somewhere in the document is, or holds, this one.</returns>
	/// <remarks>
	/// A derived <c>Clone</c> compiles only when every field implements it, so each struct the cloned
	/// one holds derives it too. Where the walk reaches something that cannot derive (an interface,
	/// or a type the document does not declare), nothing derives on its account.
	/// </remarks>
	private bool DerivesClone(ClassDeclaration classDecl)
	{
		if (classDecl.Name is not string name)
		{
			return false;
		}

		Dictionary<string, AstNode> declared = DerivationLookup(classDecl);

		foreach (string cloned in ClonedTypes())
		{
			if (declared.TryGetValue(cloned, out AstNode? node)
				&& node is ClassDeclaration { Kind: not TypeDeclarationKind.Interface } clonedType)
			{
				HashSet<string> reached = new(StringComparer.Ordinal);
				if (UnderivableReason(clonedType, declared, reached) is null && reached.Contains(name))
				{
					return true;
				}
			}
		}

		return false;
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Rust converts no number to another on its own, so <c>a + b</c> on an <c>i64</c> and an
	/// <c>i32</c>, or <c>x * 2</c> on an <c>f64</c>, does not compile (#238).
	/// </remarks>
	protected override bool WidensNumbersExplicitly => true;

	/// <inheritdoc/>
	/// <remarks>
	/// <c>as</c>, parenthesised because it binds tighter than any operator around it. An integer
	/// literal is left to inference where the receiving type is an integer, and written as a
	/// floating literal where it is a floating one, so <c>x * 2</c> is <c>x * 2.0</c>.
	/// </remarks>
	protected override void WriteWidened(Expression value, TypeReference wider, CodeBlocker code)
	{
		Ensure.NotNull(value);
		Ensure.NotNull(wider);
		Ensure.NotNull(code);

		long? integer = value switch
		{
			LiteralExpression<int> literal => literal.Value,
			LiteralExpression<long> literal => literal.Value,
			_ => null,
		};

		if (integer is long whole)
		{
			if (IsFloatingType(wider))
			{
				code.Write(FormatDouble(whole));
			}
			else
			{
				GenerateInternal(value, code);
			}

			return;
		}

		code.Write("(");
		GenerateInternal(value, code);
		code.Write($" as {SpellType(wider)})");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A value assigned to a field of <c>self</c> is written for the type the field was declared
	/// with, so a string literal assigned to a String field is made into one.
	/// <para>
	/// A <c>String</c> appended to a <c>String</c> is passed by reference, because Rust implements
	/// <c>+=</c> on a <c>String</c> only for a <c>&amp;str</c>. A literal already is one.
	/// </para>
	/// </remarks>
	protected override void GenerateAssignmentStatement(AssignmentStatement assignment, CodeBlocker code)
	{
		Ensure.NotNull(assignment);
		Ensure.NotNull(code);

		if (assignment.Operator == AssignmentOperator.Assign
			&& assignment.Target is VariableReference { Name: string target }
			&& target.StartsWith(SelfFieldPrefix, StringComparison.Ordinal)
			&& InstanceFieldType(constructedType, target[SelfFieldPrefix.Length..]) is TypeReference fieldType)
		{
			GenerateInternal(assignment.Target, code);
			code.Write($" {GetAssignmentOperator(AssignmentOperator.Assign)} ");
			WriteValue(assignment.Value, fieldType, code);
			EndStatement(code);
			return;
		}

		if (assignment.Target is VariableReference { Name: string name } && IsMutableStatic(RootOf(name)))
		{
			// Every access to a static mut is unsafe, because nothing stops two threads reaching it at
			// once. The block holds the whole statement so a value read from the same static is
			// covered by it rather than needing a block of its own.
			code.WriteLine("unsafe {");
			code.Indent();
			insideUnsafe = true;
			try
			{
				GenerateAssignmentOrAppend(assignment, code);
			}
			finally
			{
				insideUnsafe = false;
			}

			code.Outdent();
			code.WriteLine("}");
			return;
		}

		GenerateAssignmentOrAppend(assignment, code);
	}

	/// <summary>
	/// Emits an assignment, writing a <c>String</c> appended to a <c>String</c> by reference.
	/// </summary>
	/// <param name="assignment">The statement to emit.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A plain assignment to a local, parameter or field of a known type is written for that type, so
	/// a string literal assigned to a <c>String</c> is made into one (#233).
	/// </remarks>
	private void GenerateAssignmentOrAppend(AssignmentStatement assignment, CodeBlocker code)
	{
		if (assignment.Operator == AssignmentOperator.Assign
			&& (assignment.Value is LiteralExpression<string> or ConditionalExpression || IsBorrowedStringStorage(assignment.Value))
			&& StaticType(assignment.Target) is TypeReference targetType
			&& IsOwnedString(targetType))
		{
			GenerateInternal(assignment.Target, code);
			code.Write($" {GetAssignmentOperator(AssignmentOperator.Assign)} ");
			WriteValue(assignment.Value, targetType, code);
			EndStatement(code);
			return;
		}

		if (assignment.Operator == AssignmentOperator.AddAssign
			&& assignment.Value is not LiteralExpression<string>
			&& !IsBorrowedStringStorage(assignment.Value)
			&& IsOwnedString(StaticType(assignment.Target))
			&& IsOwnedString(StaticType(assignment.Value)))
		{
			GenerateInternal(assignment.Target, code);
			code.Write($" {GetAssignmentOperator(AssignmentOperator.AddAssign)} &");
			GenerateInternal(assignment.Value, code);
			EndStatement(code);
			return;
		}

		base.GenerateAssignmentStatement(assignment, code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A read of a <c>static mut</c> is unsafe as well as a write, so outside a block that is
	/// already unsafe it is written as an <c>unsafe</c> expression that yields the value.
	/// </remarks>
	protected override void GenerateVariableReference(VariableReference reference, CodeBlocker code)
	{
		Ensure.NotNull(reference);
		Ensure.NotNull(code);

		if (!insideUnsafe && IsMutableStatic(RootOf(reference.Name)))
		{
			code.Write($"unsafe {{ {EscapeReference(reference.Name)} }}");
			return;
		}

		base.GenerateVariableReference(reference, code);
	}

	/// <summary>
	/// Tells whether a name, as a body sees it, is a module-level field declared <c>static mut</c>.
	/// </summary>
	/// <param name="name">The name to look up.</param>
	/// <returns>Whether it names a mutable static rather than a local, parameter or constant.</returns>
	private bool IsMutableStatic(string name) =>
		!boundLocals.Contains(name) && WrittenStatics().Contains(name);

	/// <summary>
	/// Reads the module-level fields written to in the document being generated, once per document.
	/// </summary>
	/// <returns>Their names.</returns>
	private HashSet<string> WrittenStatics()
	{
		if (!ReferenceEquals(writtenStaticsRoot, GenerationRoot))
		{
			writtenStaticsRoot = GenerationRoot;
			writtenStatics = WrittenFileScopeFields();
		}

		return writtenStatics;
	}

	/// <summary>
	/// How a body names a field of the instance its function was called on.
	/// </summary>
	private const string SelfFieldPrefix = "self.";

	/// <summary>
	/// Reports whether a value is a read of a string constant or static, which is stored borrowed.
	/// </summary>
	/// <param name="value">The value to test.</param>
	/// <returns>
	/// True for a bare name that no local or parameter binds and that names a string constant or
	/// static of a file, a namespace or a type, or a variable of a file or a namespace.
	/// </returns>
	/// <remarks>
	/// <see cref="SpellStorageType"/> writes each of those as <c>&amp;'static str</c>, while the AST
	/// still calls it <c>string</c>, so where an owned <c>String</c> receives it the read has to be
	/// converted the way a literal is (#497). Where the name is declared more than once and only some
	/// declarations are storage, nothing is assumed.
	/// </remarks>
	private bool IsBorrowedStringStorage(AstNode value)
	{
		if (value is not VariableReference reference
			|| boundLocals.Contains(reference.Name)
			|| GenerationRoot is null)
		{
			return false;
		}

		bool found = false;
		foreach (AstNode container in SelfAndDescendants(GenerationRoot))
		{
			(IEnumerable<AstNode> members, bool moduleScope) = container switch
			{
				SourceFile file => (file.Members, true),
				NamespaceDeclaration space => (space.Members, true),
				ClassDeclaration type => (type.Members, false),
				_ => (Enumerable.Empty<AstNode>(), false),
			};

			foreach (AstNode member in members)
			{
				(string? name, TypeReference? type, bool storage) = member switch
				{
					FieldDeclaration field => (field.Name, field.Type, moduleScope || IsAssociatedField(field)),
					VariableDeclaration variable => (variable.Name, variable.Type
						?? (variable.InitialValue is Expression initialValue ? StaticType(initialValue) : null), moduleScope),
					PropertyDeclaration property => (property.Name, property.Type, false),
					_ => (null, null, false),
				};

				if (name != reference.Name)
				{
					continue;
				}

				if (!storage || type is not { IsArray: false } || !IsOwnedString(type))
				{
					return false;
				}

				found = true;
			}
		}

		return found;
	}

	/// <summary>
	/// Reports whether a type is spelled as Rust's owned <c>String</c>.
	/// </summary>
	/// <param name="type">The type, or null where none is declared.</param>
	/// <returns>True for <c>str</c> and <c>string</c> as a plain value.</returns>
	private bool IsOwnedString(TypeReference? type) =>
		type is not null && SpellType(type) == TypeMappings["string"];

	/// <summary>
	/// Finds the declared type of an instance field of a type.
	/// </summary>
	/// <param name="type">The type, or null where it is not declared in the document.</param>
	/// <param name="name">The field's name.</param>
	/// <returns>The field's type, or null where the field or its type is not declared.</returns>
	private static TypeReference? InstanceFieldType(ClassDeclaration? type, string? name) =>
		type?.Members
			.Select(member => member switch
			{
				FieldDeclaration field when !IsAssociatedField(field) && field.Name == name => field.Type,
				VariableDeclaration field when field.Name == name => field.Type,
				_ => null,
			})
			.FirstOrDefault(found => found is not null);

	/// <summary>
	/// Finds the declaration of a type a struct literal builds.
	/// </summary>
	/// <param name="type">The type the literal names.</param>
	/// <returns>The declaration, or null where the document does not declare it.</returns>
	/// <remarks>
	/// <c>Self</c> is the type whose functions are being written. Any other name is looked up in the
	/// document, so a literal built outside the type's own impl is written for its fields too.
	/// </remarks>
	private ClassDeclaration? BuiltType(TypeReference type) =>
		type.Name == "Self" || type.Name == constructedType?.Name
			? constructedType
			: DeclaredTypes(GenerationRoot).FirstOrDefault(declared => declared.Name == type.Name);

	/// <summary>
	/// Writes a function's statements.
	/// </summary>
	/// <param name="statements">The statements to write.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteBody(IEnumerable<AstNode> statements, CodeBlocker code)
	{
		try
		{
			foreach (AstNode statement in statements)
			{
				GenerateInternal(statement, code);
			}
		}
		finally
		{
			boundLocals.Clear();
		}
	}

	/// <summary>
	/// Writes what a constructor builds.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A Rust value is built by naming every field at once, so the initialiser list is the whole of
	/// the constructor rather than a preamble to it — and it is the function's tail expression, which
	/// is how Rust returns without saying so.
	/// <para>
	/// A field initialised from a name of its own spelling is written as that name alone, which is
	/// Rust's field-init shorthand and what anybody would have written by hand.
	/// </para>
	/// <para>
	/// An initialiser with no value value-initialises its field, as C++'s <c>x()</c> does, which Rust
	/// spells <c>Default::default()</c>. Leaving it out, as a braced list does, would leave the field
	/// unnamed in a literal that has to name every one.
	/// </para>
	/// </remarks>
	private void WriteConstructorBody(FunctionDeclaration funcDecl, CodeBlocker code)
	{
		WriteBody(funcDecl.Body, code);

		// A field the declaration gave a starting value, and this constructor did not set, starts
		// at that value, as it does in every other target. Rust has no field initialisers, so the
		// constructor's literal is the only place left to say it.
		List<MemberInitialiser> defaulted = constructedType is null
			? []
			: [.. InstanceDefaults(constructedType)
				.Where(field => !funcDecl.Initialisers.Any(initialiser => initialiser.Name == field.Name))];

		if (constructedType is null)
		{
			// A constructor outside any type has no fields to name, so Default is the one thing it
			// can ask for.
			code.WriteLine("Self::default()");
			return;
		}

		ConstructionExpression value = new(new TypeReference("Self"));
		foreach (MemberInitialiser initialiser in funcDecl.Initialisers)
		{
			value.Arguments.Add(initialiser.Value is null
				? new MemberInitialiser { Name = initialiser.Name, Value = new CallExpression("Default::default") }
				: initialiser);
		}

		foreach (MemberInitialiser field in defaulted)
		{
			value.Arguments.Add(new MemberInitialiser(field.Name ?? string.Empty, (Expression)field.Value!.DeepClone()));
		}

		// A field nobody gave a value is value-initialised by name. Self::default(), or struct
		// update syntax's ..Self::default(), would ask the struct for a Default it never derives
		// (#344), where naming the field asks only its type, as an empty initialiser already does.
		HashSet<string?> named = [.. value.Arguments.OfType<MemberInitialiser>().Select(initialiser => initialiser.Name)];
		foreach (string field in InstanceFieldNames(constructedType).Where(field => !named.Contains(field)))
		{
			value.Arguments.Add(new MemberInitialiser(field, new CallExpression("Default::default")));
		}

		if (value.Arguments.Count == 0)
		{
			// A struct with no fields is built by its empty literal, unless it holds a marker for an
			// unused type parameter, which the literal names like any other field.
			if (PhantomType(constructedType) is null)
			{
				code.WriteLine("Self {}");
				return;
			}

			value.Arguments.Add(new MemberInitialiser(PhantomFieldName, new VariableReference(PhantomValue)));
		}

		GenerateConstructionExpression(value, code);
		code.WriteLine();
	}

	/// <summary>
	/// Bounds the type parameters a constructor value-initialises a field of by <c>Default</c>.
	/// </summary>
	/// <param name="funcDecl">The constructor.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A field the constructor does not set is written <c>Default::default()</c>, which a bare
	/// type parameter does not implement unless it is bounded by it (#493). The bound goes on the
	/// constructor rather than on the impl, so the struct's other functions still take any type.
	/// A parameter already declared constructible is bounded by <c>Default</c> on the impl, so it
	/// is not repeated.
	/// </remarks>
	private void WriteDefaultBounds(FunctionDeclaration funcDecl, CodeBlocker code)
	{
		if (constructedType is null || constructedType.TypeParameters.Count == 0)
		{
			return;
		}

		HashSet<string> declaredTypes = new(DeclaredTypes(GenerationRoot).Select(type => type.Name).OfType<string>(), StringComparer.Ordinal);
		if (constructedType.Name is string constructedName)
		{
			declaredTypes.Add(constructedName);
		}

		List<TypeReference> defaulted = [.. ValueInitialisedFieldTypes(funcDecl, constructedType)];

		string[] bounded =
		[
			.. constructedType.TypeParameters
				.Where(parameter => !parameter.Constraints.Any(constraint => constraint.Kind == TypeConstraintKind.Constructible))
				.Select(parameter => parameter.Name)
				.Where(parameter => defaulted.Any(type => NeedsDefaultOf(type, parameter, declaredTypes))),
		];

		if (bounded.Length > 0)
		{
			code.Write($" where {string.Join(", ", bounded.Select(parameter => $"{parameter}: Default"))}");
		}
	}

	/// <summary>
	/// The types of the fields a constructor writes <c>Default::default()</c> for.
	/// </summary>
	/// <param name="funcDecl">The constructor.</param>
	/// <param name="classDecl">The struct it builds.</param>
	/// <returns>The type of each field it value-initialises, the base included.</returns>
	private static IEnumerable<TypeReference> ValueInitialisedFieldTypes(FunctionDeclaration funcDecl, ClassDeclaration classDecl)
	{
		Dictionary<string, TypeReference> types = new(StringComparer.Ordinal);
		HashSet<string> declaredValues = new(StringComparer.Ordinal);

		if (classDecl.BaseType is TypeReference baseType)
		{
			types[BaseMemberName] = baseType;
		}

		foreach (AstNode member in classDecl.Members)
		{
			(string? name, TypeReference? type, Expression? value) = member switch
			{
				VariableDeclaration field => (field.Name, field.Type, field.InitialValue),
				FieldDeclaration field when !IsAssociatedField(field) => (field.Name, field.Type, field.InitialValue),
				_ => (null, null, null),
			};

			if (name is not null && type is not null)
			{
				types.TryAdd(name, type);
				if (value is not null)
				{
					declaredValues.Add(name);
				}
			}
		}

		foreach ((string field, TypeReference type) in types)
		{
			MemberInitialiser? initialiser = funcDecl.Initialisers.FirstOrDefault(candidate => candidate.Name == field);
			bool valueInitialised = initialiser is null ? !declaredValues.Contains(field) : initialiser.Value is null;
			if (valueInitialised)
			{
				yield return type;
			}
		}
	}

	/// <summary>
	/// Reports whether <c>Default::default()</c> of a type asks a type parameter for a <c>Default</c>.
	/// </summary>
	/// <param name="type">The field type.</param>
	/// <param name="parameter">The type parameter.</param>
	/// <param name="declaredTypes">The structs the document declares, whose derived <c>Default</c> asks it of their arguments.</param>
	/// <returns>True when the type is the parameter, or a declared struct written over it.</returns>
	private static bool NeedsDefaultOf(TypeReference type, string parameter, HashSet<string> declaredTypes) =>
		type.Name == parameter
		|| (declaredTypes.Contains(type.Name) && type.TypeArguments.Any(argument => NeedsDefaultOf(argument, parameter, declaredTypes)));

	/// <summary>
	/// The names of the fields every instance of a struct holds, as its literal has to name them.
	/// </summary>
	/// <param name="classDecl">The struct being built.</param>
	/// <returns>The field holding the base, when there is one, then each instance field.</returns>
	/// <remarks>
	/// The marker for an unused type parameter is left out: the literal adds it itself.
	/// </remarks>
	private static IEnumerable<string> InstanceFieldNames(ClassDeclaration classDecl)
	{
		if (classDecl.BaseType is not null)
		{
			yield return BaseMemberName;
		}

		foreach (AstNode member in classDecl.Members)
		{
			string? name = member switch
			{
				VariableDeclaration field => field.Name,
				FieldDeclaration field when !IsAssociatedField(field) => field.Name,
				_ => null,
			};

			if (name is not null)
			{
				yield return name;
			}
		}
	}

	/// <summary>
	/// Writes the instance a member function acts on, when it acts on one.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <param name="enclosingType">The name of the type it belongs to, when it belongs to one.</param>
	/// <param name="code">The writer to emit into.</param>
	private static void WriteReceiver(FunctionDeclaration funcDecl, string? enclosingType, CodeBlocker code)
	{
		// A static member acts on no instance, and a constructor has none to act on yet.
		if (enclosingType is null || funcDecl.IsStatic || funcDecl.Kind == FunctionKind.Constructor)
		{
			return;
		}

		code.Write(funcDecl.IsReadOnly ? "&self" : "&mut self");

		if (funcDecl.Parameters.Count > 0)
		{
			code.Write(", ");
		}
	}

	/// <summary>
	/// Reports whether a function answers with something.
	/// </summary>
	/// <param name="funcDecl">The declaration to test.</param>
	/// <returns>True when it has a return type that is not the unit.</returns>
	/// <remarks>
	/// Rust writes no return type for a function that answers nothing, rather than naming the unit:
	/// <c>-&gt; ()</c> is legal and nobody writes it.
	/// </remarks>
	private bool ReturnsAValue(FunctionDeclaration funcDecl) =>
		funcDecl.ReturnType is TypeReference declared && SpellType(declared) != "()";

	/// <summary>
	/// Spells the name a declaration is written under.
	/// </summary>
	/// <param name="funcDecl">The declaration being emitted.</param>
	/// <returns>The name as Rust writes it.</returns>
	/// <remarks>
	/// A constructor is <c>new</c>, which is a convention rather than a keyword — Rust has no
	/// constructors, and an associated function returning <c>Self</c> is what every type writes
	/// instead.
	/// </remarks>
	private string SpellFunctionName(FunctionDeclaration funcDecl) => funcDecl.Kind switch
	{
		FunctionKind.Constructor => "new",
		FunctionKind.Destructor => "drop",
		_ => EscapeIdentifier(funcDecl.Name ?? "unnamed_function"),
	};

	/// <summary>
	/// Finds the parameters a function's body assigns to before any local takes the name over.
	/// </summary>
	/// <param name="funcDecl">The function to inspect.</param>
	/// <returns>The names of the parameters to declare <c>mut</c>.</returns>
	private HashSet<string> ReassignedParameters(FunctionDeclaration funcDecl) =>
		ReassignedNames(funcDecl.Body, funcDecl.Parameters
			.Where(parameter => parameter.Name is not null)
			.Select(parameter => new KeyValuePair<string, TypeReference?>(parameter.Name!, parameter.Type)));

	/// <summary>
	/// Finds which of the given bindings a body assigns to, assigns a field of, or calls a mutating
	/// method on, before any local takes the name over.
	/// </summary>
	/// <param name="body">The statements to inspect.</param>
	/// <param name="candidates">The names bound on entry, with their types: parameters, and <c>self</c> where it is taken by value.</param>
	/// <returns>The names to declare <c>mut</c>.</returns>
	/// <remarks>
	/// Member access is a dotted <see cref="VariableReference"/>, so <c>p.x = …</c> names <c>p</c> by
	/// the text before its first dot — and Rust asks for <c>mut p</c> to assign through a field of a
	/// value just as it does to assign the whole of it.
	/// <para>
	/// A method call borrows its receiver, and a method that is not
	/// <see cref="FunctionDeclaration.IsReadOnly"/> takes <c>&amp;mut self</c>, so calling one on a
	/// binding held by value needs that binding <c>mut</c> too. A binding held through a reference or
	/// pointer is reborrowed instead and needs nothing. A call is left out only when the method is
	/// declared in the document being generated and every overload of it is read-only: an unneeded
	/// <c>mut</c> is a warning, and a missing one is an error.
	/// </para>
	/// <para>
	/// A local declared with a parameter's name shadows it from there on, so an assignment after
	/// that point is to the local, which is already <c>let mut</c>, and not to the parameter. Its own
	/// initialiser is evaluated before it binds, so that still refers to the parameter.
	/// </para>
	/// </remarks>
	private HashSet<string> ReassignedNames(IEnumerable<AstNode> body, IEnumerable<KeyValuePair<string, TypeReference?>> candidates)
	{
		Dictionary<string, TypeReference?> bound = new(StringComparer.Ordinal);
		foreach (KeyValuePair<string, TypeReference?> candidate in candidates)
		{
			bound[candidate.Key] = candidate.Value;
		}

		HashSet<string> reassigned = new(StringComparer.Ordinal);

		foreach (AstNode statement in body)
		{
			switch (statement)
			{
				case VariableDeclaration local:
					CollectMutatingCalls(local.InitialValue, bound, reassigned);
					bound.Remove(local.Name);
					break;

				case AssignmentStatement assignment:
					if (assignment.Target is VariableReference target && bound.ContainsKey(RootOf(target.Name)))
					{
						reassigned.Add(RootOf(target.Name));
					}

					CollectMutatingCalls(assignment.Value, bound, reassigned);
					break;

				case ExpressionStatement expression:
					CollectMutatingCalls(expression.Expression, bound, reassigned);
					break;

				case ReturnStatement result:
					CollectMutatingCalls(result.Expression, bound, reassigned);
					break;

				default:
					break;
			}
		}

		return reassigned;
	}

	/// <summary>
	/// Adds to <paramref name="reassigned"/> every by-value binding an expression calls a mutating
	/// method on.
	/// </summary>
	/// <param name="node">The expression to search, at any depth.</param>
	/// <param name="bound">The bindings still in scope, with their types.</param>
	/// <param name="reassigned">The names found so far.</param>
	private void CollectMutatingCalls(AstNode? node, Dictionary<string, TypeReference?> bound, HashSet<string> reassigned)
	{
		switch (node)
		{
			case CallExpression call:
				if (call.Receiver is VariableReference receiver)
				{
					string root = RootOf(receiver.Name);
					if (bound.TryGetValue(root, out TypeReference? type)
						&& type is not { Indirection: not TypeIndirection.None }
						&& !(root == receiver.Name && type is not null && IsReadOnlyMethod(type.Name, call.Callee)))
					{
						reassigned.Add(root);
					}
				}
				else
				{
					CollectMutatingCalls(call.Receiver, bound, reassigned);
				}

				foreach (AstNode argument in call.Arguments)
				{
					CollectMutatingCalls(argument, bound, reassigned);
				}

				break;

			case BinaryExpression binary:
				CollectMutatingCalls(binary.Left, bound, reassigned);
				CollectMutatingCalls(binary.Right, bound, reassigned);
				break;

			case UnaryExpression unary:
				CollectMutatingCalls(unary.Operand, bound, reassigned);
				break;

			case ConditionalExpression conditional:
				CollectMutatingCalls(conditional.Condition, bound, reassigned);
				CollectMutatingCalls(conditional.WhenTrue, bound, reassigned);
				CollectMutatingCalls(conditional.WhenFalse, bound, reassigned);
				break;

			case ConstructionExpression construction:
				foreach (AstNode argument in construction.Arguments)
				{
					CollectMutatingCalls(argument, bound, reassigned);
				}

				break;

			case MemberInitialiser initialiser:
				CollectMutatingCalls(initialiser.Value, bound, reassigned);
				break;

			default:
				break;
		}
	}

	/// <summary>
	/// Reports whether a type declared in the document being generated has an instance method of the
	/// given name, every overload of which is read-only.
	/// </summary>
	/// <param name="typeName">The name of the type the method is called on.</param>
	/// <param name="method">The method's name.</param>
	/// <returns>True only when the method is found and none of its overloads takes <c>&amp;mut self</c>.</returns>
	private bool IsReadOnlyMethod(string typeName, string method)
	{
		List<FunctionDeclaration> overloads = [.. DeclaredTypes(GenerationRoot)
			.Where(type => type.Name == typeName)
			.SelectMany(type => type.Members.OfType<FunctionDeclaration>())
			.Where(function => function.Name == method && !function.IsStatic)];
		return overloads.Count > 0 && overloads.All(function => function.IsReadOnly);
	}

	/// <summary>
	/// Lists every type declared in a node, at any depth.
	/// </summary>
	/// <param name="node">A file, namespace or type, or anything else, which declares none.</param>
	/// <returns>The type declarations found.</returns>
	private static IEnumerable<ClassDeclaration> DeclaredTypes(AstNode? node)
	{
		IEnumerable<AstNode> members;
		switch (node)
		{
			case SourceFile file:
				members = file.Members;
				break;
			case NamespaceDeclaration namespaceDecl:
				members = namespaceDecl.Members;
				break;
			case ClassDeclaration classDecl:
				yield return classDecl;
				members = classDecl.Members;
				break;
			default:
				yield break;
		}

		foreach (AstNode member in members)
		{
			foreach (ClassDeclaration type in DeclaredTypes(member))
			{
				yield return type;
			}
		}
	}

	/// <summary>
	/// Gives the binding a possibly dotted name starts from.
	/// </summary>
	/// <param name="name">A name, or a member access written as one.</param>
	/// <returns>The text before the first dot, or the whole name when there is none.</returns>
	private static string RootOf(string name)
	{
		int dot = name.IndexOf('.', StringComparison.Ordinal);
		return dot < 0 ? name : name[..dot];
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A parameter's default value is written beside it as a comment. Rust has no default arguments,
	/// so the caller has to pass one — and the value the declaration chose is exactly what they need
	/// in order to pass the same thing.
	/// </remarks>
	protected override void GenerateParameter(Parameter parameter, CodeBlocker code, int position)
	{
		Ensure.NotNull(parameter);
		Ensure.NotNull(code);

		if (parameter.Name is not null && reassignedParameters.Contains(parameter.Name))
		{
			code.Write("mut ");
		}

		if (parameter.Name is not null)
		{
			boundLocals.Add(parameter.Name);
		}

		code.Write($"{EscapeIdentifier(parameter.Name ?? $"param{position}")}: ");
		code.Write(SpellType(parameter.Type ?? new TypeReference(UnknownTypeName)));

		AppendDefaultValueComment(parameter, code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <c>let</c> binds immutably in Rust, which is the opposite of every other target here, so an
	/// ordinary declaration is written <c>let mut</c> and a constant one plain <c>let</c>. The
	/// warning an unneeded <c>mut</c> earns is a better outcome than the error a missing one causes,
	/// and the AST says whether a value is constant rather than whether it is ever assigned again.
	/// <para>
	/// An inferred declaration writes no type at all, which is the one thing on this list Rust does
	/// better than the language the node was modelled on: <c>let x = 5;</c> needs no <c>auto</c> and
	/// no <c>var</c>.
	/// </para>
	/// </remarks>
	protected override void GenerateVariableDeclaration(VariableDeclaration varDecl, CodeBlocker code)
	{
		Ensure.NotNull(varDecl);
		Ensure.NotNull(code);

		RegisterStaticType(varDecl);

		// `let` is a statement, so a variable of a module or a file is the item that holds one there:
		// a `const` or a `static`, each of which has to say its type.
		if (IsModuleVariable(varDecl))
		{
			TypeReference? declared = InfersType(varDecl) ? null : varDecl.Type;
			GenerateFieldDeclaration(new FieldDeclaration(varDecl.Name)
			{
				Type = declared ?? (varDecl.InitialValue is Expression initialValue ? StaticType(initialValue) : null),
				InitialValue = varDecl.InitialValue,
				Visibility = varDecl.Visibility,
				IsConstant = varDecl.IsConstant,
			}, code);
			return;
		}

		code.Write(varDecl.IsConstant ? "let " : "let mut ");
		code.Write(EscapeIdentifier(varDecl.Name));
		boundLocals.Add(varDecl.Name);

		// A typeless list would be inferred as an array, so a declaration it initialises keeps the
		// type it was given, which is what makes a list a `Vec` (#447).
		bool inferred = InfersType(varDecl) || varDecl.Type is null;
		TypeReference? annotation = !inferred ? varDecl.Type
			: varDecl.InitialValue is null ? new TypeReference(UnknownTypeName)
			: InferredLiteralWidth(varDecl.InitialValue) ?? InferredOwnedString(varDecl.InitialValue);

		if (annotation is not null)
		{
			code.Write($": {SpellType(annotation)}");
		}

		if (varDecl.InitialValue is not null)
		{
			code.Write(" = ");
			WriteValue(varDecl.InitialValue, annotation, code);
		}

		EndStatement(code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Inside a struct this is a field; at module scope it is a <c>const</c> when the declaration
	/// says its value never changes and a <c>static</c> otherwise. The difference is real rather than
	/// stylistic: a <c>const</c> is substituted wherever it is named and a <c>static</c> is one
	/// object with an address, which is what a large table wants to be.
	/// <para>
	/// Both require a value, and an array one requires a length that
	/// <see cref="TypeReference.IsArray"/> deliberately does not carry — so a constant array is
	/// written as a borrowed slice, <c>&amp;[T]</c>, which is the bound-free spelling Rust does have
	/// and the one a generated table wants anyway.
	/// </para>
	/// </remarks>
	protected override void GenerateFieldDeclaration(FieldDeclaration field, CodeBlocker code)
	{
		Ensure.NotNull(field);
		Ensure.NotNull(code);

		if (insideType > 0)
		{
			WritePreamble(field, code, PreambleSite.Field);
			WriteStructMember(field.Name, field.Type, field.Visibility, code);
			return;
		}

		WritePreamble(field, code, PreambleSite.Field);

		TypeReference type = field.Type ?? new TypeReference(UnknownTypeName);

		// A trait's constant may say only what it is, leaving every implementation to say what it
		// holds. That is a requirement rather than a value with something missing.
		if (insideTrait && field.InitialValue is null)
		{
			code.Write($"const {EscapeIdentifier(field.Name ?? string.Empty)}: {SpellStorageType(type)}");
			EndStatement(code);
			return;
		}

		if (field.InitialValue is null)
		{
			WriteInexpressible(code, $"{field.Name}: Rust gives a const or a static no value of its own");
			return;
		}

		string visibility = IsAssociatedItem ? string.Empty : SpellVisibilityKeyword(field.Visibility);
		string storage = IsAssociatedItem || field.IsConstant ? "const"
			: field.Name is not null && WrittenStatics().Contains(field.Name) ? "static mut"
			: "static";

		code.Write($"{visibility}{storage} ");
		code.Write($"{EscapeIdentifier(field.Name ?? string.Empty)}: {SpellStorageType(type)} = ");

		// A slice borrows the array literal it is written from, which is what makes a table with no
		// length a constant at all.
		if (type.IsArray)
		{
			code.Write("&");
		}

		GenerateInternal(field.InitialValue, code);
		EndStatement(code);
	}

	/// <summary>
	/// Spells the type a constant or a static is declared with.
	/// </summary>
	/// <param name="type">The declared type.</param>
	/// <returns>The type as Rust writes it in that position.</returns>
	/// <remarks>
	/// A string is the borrowed <c>&amp;'static str</c> rather than the owned <c>String</c> it is
	/// everywhere else: <c>String::from</c> is not a <c>const fn</c>, so no constant or static can
	/// hold a <c>String</c> built from a literal, and the literal itself is a <c>&amp;'static str</c>.
	/// The lifetime is spelled because an associated constant may not leave it out.
	/// </remarks>
	private string SpellStorageType(TypeReference type)
	{
		TypeReference element = type.Clone();
		element.IsArray = false;

		string spelled = IsOwnedString(element) ? "&'static str" : SpellType(element);

		return type.IsArray ? $"&[{spelled}]" : spelled;
	}

	/// <inheritdoc/>
	/// <remarks>
	/// An enumeration's variants are named through it — <c>Colour::Red</c> — so nothing has to be
	/// prefixed to keep two enumerations with a <c>None</c> each apart, which is the thing C cannot
	/// do. A fixed underlying type is <c>#[repr]</c>, which is the guarantee rather than a comment
	/// about one. An enumeration with no variants has no representation to fix, and rustc rejects
	/// <c>#[repr]</c> on one (E0084), so it is left off.
	/// <para>
	/// Every enumeration derives the traits a value of it needs to be compared, copied and printed.
	/// The reason a plain struct derives nothing, that one of its fields might not implement them,
	/// cannot apply to a fieldless enumeration, and without them <c>a == b</c> is E0369, a record
	/// holding one is E0277, and reading one out of <c>&amp;self</c> is E0507. <c>PartialOrd</c> and
	/// <c>Ord</c> are among them because every other target orders an enumeration's values, and a
	/// derived ordering on a fieldless enumeration compares discriminants, which is the same order;
	/// without them <c>a &lt; b</c> is E0369 too.
	/// </para>
	/// </remarks>
	protected override void GenerateEnumDeclaration(EnumDeclaration enumDecl, CodeBlocker code)
	{
		Ensure.NotNull(enumDecl);
		Ensure.NotNull(code);

		WritePreamble(enumDecl, code, PreambleSite.Enum);

		if (enumDecl.UnderlyingType is TypeReference underlying && enumDecl.Members.Count > 0)
		{
			code.WriteLine($"#[repr({SpellType(underlying)})]");
		}

		string name = enumDecl.Name ?? "UnnamedEnum";

		// Default is derived so that a constructor leaving a field of this type unset, which writes
		// Default::default() for it, compiles (#493). A derived Default needs a variant to name, so
		// an enumeration with none derives without it.
		bool derivesDefault = enumDecl.Members.Count > 0;
		code.WriteLine(derivesDefault
			? "#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, PartialOrd, Ord, Hash)]"
			: "#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash)]");
		code.Write($"{SpellVisibilityOf(enumDecl)}enum {name} ");

		// A variant is not a value in a discriminant, so one naming another is cast to the
		// discriminant's type: Perm::Read as i32, or as isize where no representation is fixed.
		string discriminant = enumDecl.UnderlyingType is TypeReference fixedType ? SpellType(fixedType) : "isize";

		// A variant's discriminant must be unique, so a member that repeats an earlier one's value is
		// not a variant at all but a constant naming that one. A reference to it in a later
		// discriminant goes to the variant it names, because the constant is of the enumeration's own
		// type and the type's layout is what the discriminant is being evaluated for.
		Dictionary<string, string> aliases = FindEnumAliases(enumDecl);
		// Parenthesised because `as` binds tighter than anything around it: `X as isize << 1` reads
		// `<<` as the start of generic arguments, and `-X as isize` negates the variant (#396).
		string Discriminant(string sibling) => $"({name}::{EscapeIdentifier(aliases.GetValueOrDefault(sibling, sibling))} as {discriminant})";

		using (Scope body = new(code))
		{
			string? previous = null;
			foreach (EnumMember member in enumDecl.Members)
			{
				string memberName = member.Name ?? "Unnamed";
				if (aliases.ContainsKey(memberName))
				{
					previous = memberName;
					continue;
				}

				// The first member is the zero value, as every other target starts an enumeration
				// at it. It cannot be an alias, since an alias repeats an earlier member.
				if (previous is null)
				{
					code.WriteLine("#[default]");
				}

				code.Write(EscapeIdentifier(memberName));

				if (member.Value is not null)
				{
					code.Write($" = {RenameSiblingMembers(enumDecl, member.Value, Discriminant)}");
				}
				else if (previous is not null && aliases.ContainsKey(previous))
				{
					// Rust counts an implicit discriminant on from the previous variant, and the
					// member before this one became a constant rather than a variant, so the count
					// it continues from is spelled out.
					code.Write($" = {Discriminant(previous)} + 1");
				}

				// A trailing comma on the last variant too, so adding one after it is a one-line diff.
				code.WriteLine(",");
				previous = memberName;
			}
		}

		if (aliases.Count == 0)
		{
			return;
		}

		code.Write($"impl {name} ");
		using Scope constants = new(code);
		IEnumerable<string> aliasNames = enumDecl.Members
			.Select(member => member.Name)
			.OfType<string>()
			.Where(aliases.ContainsKey);
		foreach (string memberName in aliasNames)
		{
			code.WriteLine("#[allow(non_upper_case_globals)]");
			code.WriteLine($"{SpellVisibilityOf(enumDecl)}const {EscapeIdentifier(memberName)}: {name} = {name}::{EscapeIdentifier(aliases[memberName])};");
		}
	}

	/// <summary>
	/// Finds the members of an enumeration whose value repeats an earlier member's.
	/// </summary>
	/// <param name="enumDecl">The enumeration.</param>
	/// <returns>Each repeating member's name, mapped to the earliest member with the same value.</returns>
	/// <remarks>
	/// Values are compared by what they are written as rather than what they evaluate to, which is
	/// all a generator can know without evaluating C# expressions: a number is its value, a bare
	/// sibling name is that sibling's value, an implicit value is one past the member before it, and
	/// anything else is a value of its own. That is enough for <c>Default = Low</c> and for the
	/// implicit successor of an alias landing on the successor of what it aliases.
	/// </remarks>
	private static Dictionary<string, string> FindEnumAliases(EnumDeclaration enumDecl)
	{
		Dictionary<string, (string Base, long Offset)> values = [];
		Dictionary<(string Base, long Offset), string> first = [];
		Dictionary<string, string> aliases = [];
		(string Base, long Offset)? previous = null;

		foreach (EnumMember member in enumDecl.Members)
		{
			string? text = member.Value?.Trim();
			(string Base, long Offset) value = text switch
			{
				null => previous is (string b, long o) ? (b, o + 1) : (string.Empty, 0),
				_ when TryParseIntegerLiteral(text, out long number) => (string.Empty, number),
				_ when values.TryGetValue(text, out (string Base, long Offset) sibling) => sibling,
				_ => (text, 0),
			};

			if (member.Name is string memberName)
			{
				if (first.TryGetValue(value, out string? earlier))
				{
					aliases[memberName] = earlier;
				}
				else
				{
					first[value] = memberName;
				}

				values.TryAdd(memberName, value);
			}

			previous = value;
		}

		return aliases;
	}

	/// <summary>
	/// Reads an integer literal as C# writes one.
	/// </summary>
	/// <param name="text">The literal's text.</param>
	/// <param name="value">The value, when the text is a literal.</param>
	/// <returns>True when the text is a decimal, hexadecimal or binary integer literal.</returns>
	private static bool TryParseIntegerLiteral(string text, out long value)
	{
		string digits = text.Replace("_", string.Empty, StringComparison.Ordinal).TrimEnd('u', 'U', 'l', 'L');
		bool negative = digits.StartsWith('-');
		if (negative)
		{
			digits = digits[1..];
		}

		bool parsed;
		if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
		{
			parsed = long.TryParse(digits[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
		}
		else if (digits.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
		{
			parsed = digits.Length > 2 && digits[2..].All(digit => digit is '0' or '1');
			value = parsed ? Convert.ToInt64(digits[2..], 2) : 0;
		}
		else
		{
			parsed = long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
		}

		if (negative)
		{
			value = -value;
		}

		return parsed;
	}

	/// <inheritdoc/>
	protected override void GenerateUsingAlias(UsingAlias usingAlias, CodeBlocker code)
	{
		Ensure.NotNull(usingAlias);
		Ensure.NotNull(code);

		WritePreamble(usingAlias, code, PreambleSite.Type);
		code.Write($"{SpellVisibilityOf(usingAlias)}type {usingAlias.Name} = ");
		code.Write(SpellType(usingAlias.AliasedType ?? new TypeReference(UnknownTypeName)));
		EndStatement(code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <c>const _: () = assert!(…)</c>, which is Rust's own compile-time assertion and needs no
	/// macro crate: a constant nobody names still has to be evaluated for the program to build, and
	/// a failed <c>assert!</c> in that position is a compile error naming the message.
	/// <para>
	/// The message is <c>assert!</c>'s format string rather than a plain literal, so its braces are
	/// doubled: a single <c>{N}</c> would be read as a placeholder naming a value that does not exist.
	/// They are doubled before the message is escaped, because a numeric escape is spelled
	/// <c>\u{XXXX}</c> and doubling its braces too makes an escape rustc rejects.
	/// </para>
	/// </remarks>
	protected override void GenerateCompileTimeAssertion(CompileTimeAssertion assertion, CodeBlocker code)
	{
		Ensure.NotNull(assertion);
		Ensure.NotNull(code);

		string condition = assertion.Condition ?? "false";

		code.Write($"const _: () = assert!({condition}");

		if (assertion.Message is not null)
		{
			code.WriteLine(",");
			code.Indent();
			string message = EscapeString(assertion.Message
				.Replace("{", "{{", StringComparison.Ordinal)
				.Replace("}", "}}", StringComparison.Ordinal));
			code.Write($"\"{message}\"");
			code.Outdent();
		}

		code.Write(")");
		EndStatement(code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Rust has no ternary operator at all, so the inherited <c>?:</c> would not be a different
	/// spelling of this — it would not compile. What it has instead is an <c>if</c> that is an
	/// expression rather than a statement, which is the same idea reached from the other side: the
	/// branches yield the value rather than assigning one.
	/// <para>
	/// Parenthesised, for a reason the braces do not already cover. An <c>if</c> at the start of a
	/// statement is parsed as a statement, so a conditional used for its effect alone would have its
	/// branches' values silently discarded; wrapping it keeps it an expression wherever it stands.
	/// </para>
	/// </remarks>
	protected override void GenerateConditionalExpression(ConditionalExpression conditional, CodeBlocker code)
	{
		Ensure.NotNull(conditional);
		Ensure.NotNull(code);

		code.Write("(if ");
		GenerateInternal(conditional.Condition, code);
		code.Write(" { ");
		GenerateInternal(conditional.WhenTrue, code);
		code.Write(" } else { ");
		GenerateInternal(conditional.WhenFalse, code);
		code.Write(" })");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Joining strings is written <c>format!</c> rather than <c>+</c>. Rust implements <c>+</c> only
	/// as <c>String + &amp;str</c>, so a literal on the left, or a <c>String</c> on the right, does
	/// not compile; <c>format!</c> takes any mix of the two by reference and moves neither. A chain
	/// of joins is one call with one placeholder per operand.
	/// <para>
	/// An ordering comparison between a <c>String</c> and a string literal borrows the
	/// <c>String</c> as a <c>&amp;str</c>, because <c>String</c> implements <c>PartialOrd</c> with
	/// itself only, so <c>a &lt; "m"</c> is E0308 where <c>a == "m"</c> compiles (#372).
	/// </para>
	/// </remarks>
	protected override void GenerateBinary(BinaryExpression binary, CodeBlocker code)
	{
		Ensure.NotNull(binary);
		Ensure.NotNull(code);

		if (IsOwnedStringAgainstLiteral(binary))
		{
			code.Write("(");
			WriteBorrowedString(binary.Left, code);
			code.Write($" {GetOperatorSpelling(binary.Operator)} ");
			WriteBorrowedString(binary.Right, code);
			code.Write(")");
			return;
		}

		if (!IsStringJoin(binary))
		{
			base.GenerateBinary(binary, code);
			return;
		}

		List<Expression> operands = [];
		CollectJoined(binary, operands);

		code.Write($"format!(\"{string.Concat(Enumerable.Repeat("{}", operands.Count))}\"");
		foreach (Expression operand in operands)
		{
			code.Write(", ");
			GenerateInternal(operand, code);
		}

		code.Write(")");
	}

	/// <summary>
	/// Reports whether a binary expression joins two strings.
	/// </summary>
	/// <param name="binary">The expression to inspect.</param>
	/// <returns>True for an addition either of whose operands is known to be a string.</returns>
	private bool IsStringJoin(BinaryExpression binary) =>
		binary.Operator == BinaryOperator.Add
		&& (IsOwnedString(StaticType(binary.Left)) || IsOwnedString(StaticType(binary.Right)));

	/// <summary>
	/// Reports whether an ordering comparison sets an owned <c>String</c> against a string literal.
	/// </summary>
	/// <param name="binary">The expression to inspect.</param>
	/// <returns>True for <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> or <c>&gt;=</c> with a literal on one side
	/// and a value known to be a <c>String</c> on the other.</returns>
	private bool IsOwnedStringAgainstLiteral(BinaryExpression binary) =>
		binary.Operator is BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual
			or BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual
		&& ((binary.Left is LiteralExpression<string> && binary.Right is not LiteralExpression<string> && IsOwnedString(StaticType(binary.Right)))
			|| (binary.Right is LiteralExpression<string> && binary.Left is not LiteralExpression<string> && IsOwnedString(StaticType(binary.Left))));

	/// <summary>
	/// Writes one side of a string comparison as a <c>&amp;str</c>.
	/// </summary>
	/// <param name="operand">The operand: a literal, which already is one, or a <c>String</c>.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteBorrowedString(Expression operand, CodeBlocker code)
	{
		GenerateInternal(operand, code);
		if (operand is not LiteralExpression<string>)
		{
			code.Write(".as_str()");
		}
	}

	/// <summary>
	/// Flattens a chain of string joins into its operands, in order.
	/// </summary>
	/// <param name="operand">The join, or one of its operands.</param>
	/// <param name="operands">Receives the operands.</param>
	private void CollectJoined(Expression operand, List<Expression> operands)
	{
		if (operand is BinaryExpression binary && IsStringJoin(binary))
		{
			CollectJoined(binary.Left, operands);
			CollectJoined(binary.Right, operands);
			return;
		}

		operands.Add(operand);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Three shapes, and which one is written depends on what the expression is rather than on where
	/// it stands: a construction naming its members is a struct literal, one that does not is a call,
	/// and one with no type at all is an array literal — which is what initialises a declaration that
	/// has already said its type, a constant table most of all.
	/// <para>
	/// Rust needs no distinction between an initialiser and a value the way C does. A struct literal
	/// is an expression everywhere, including in the constant that a table has to be.
	/// </para>
	/// </remarks>
	protected override void GenerateConstructionExpression(ConstructionExpression construction, CodeBlocker code)
	{
		Ensure.NotNull(construction);
		Ensure.NotNull(code);

		if (construction.Type is null)
		{
			WriteElementList(construction, code, "[", "]", "[]");
			return;
		}

		string type = SpellType(construction.Type);

		if (construction.Arguments.Any(argument => argument is MemberInitialiser))
		{
			code.Write($"{type} ");

			ClassDeclaration? outerLiteral = literalType;
			literalType = BuiltType(construction.Type);
			try
			{
				// A literal names every field, the marker a struct holds for an unused type parameter
				// as well, unless struct update syntax fills in the rest.
				if (literalType is not null
					&& PhantomType(literalType) is not null
					&& !construction.Arguments.Any(argument =>
						(argument is MemberInitialiser { Name: PhantomFieldName })
						|| (argument is CallExpression call && call.Callee.StartsWith("..", StringComparison.Ordinal))))
				{
					ConstructionExpression marked = new(construction.Type);
					foreach (AstNode argument in construction.Arguments)
					{
						marked.Arguments.Add(argument);
					}

					marked.Arguments.Add(new MemberInitialiser(PhantomFieldName, new VariableReference(PhantomValue)));
					construction = marked;
				}

				WriteElementList(construction, code, "{", "}", "{}");
			}
			finally
			{
				literalType = outerLiteral;
			}

			return;
		}

		code.Write(type);
		WriteCallArguments(construction, code);
	}

	/// <summary>
	/// The type whose struct literal is being written, where the document declares it, which says
	/// what each field named in the literal receives.
	/// </summary>
	private ClassDeclaration? literalType;

	/// <summary>
	/// Writes the arguments of a construction that names none of its members.
	/// </summary>
	/// <param name="construction">The expression whose arguments to write.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A call rather than a list: a tuple struct and a function are built the same way, and neither
	/// is a table, so the arguments stay on one line however many there are.
	/// </remarks>
	private void WriteCallArguments(ConstructionExpression construction, CodeBlocker code)
	{
		code.Write("(");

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

	/// <inheritdoc/>
	/// <remarks>
	/// A field initialised from a variable of its own name is written as that name alone, which is
	/// Rust's field-init shorthand and what the same line would look like written by hand. It is not
	/// only shorter: <c>x: x</c> is what clippy's <c>redundant_field_names</c> exists to complain
	/// about, so writing it would make every generated constructor a lint.
	/// </remarks>
	protected override void WriteListElement(AstNode argument, CodeBlocker code)
	{
		Ensure.NotNull(code);

		if (argument is MemberInitialiser { Value: VariableReference reference } designated
			&& string.Equals(designated.Name, reference.Name, StringComparison.Ordinal))
		{
			code.Write(EscapeReference(reference.Name));
			return;
		}

		// A field is written for the type it was declared with, so a string literal filling a
		// String field is made into one, as it is where a function returns one.
		if (argument is MemberInitialiser { Value: AstNode value } field
			&& InstanceFieldType(literalType, field.Name) is TypeReference fieldType)
		{
			ClassDeclaration? outerLiteral = literalType;
			literalType = null;
			try
			{
				WriteDesignator(EscapeIdentifier(field.Name ?? string.Empty), code);
				WriteValue(value, fieldType, code);
			}
			finally
			{
				literalType = outerLiteral;
			}

			return;
		}

		base.WriteListElement(argument, code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Rust's <c>main</c> takes no arguments and returns nothing, so a program that wants either
	/// reaches for the standard library: the arguments come from <c>std::env::args</c>, and an exit
	/// code is handed to <c>std::process::exit</c>.
	/// <para>
	/// The first of <c>std::env::args</c> is the program's own path, which every other target here
	/// leaves out, so it is skipped: a body reading <c>args[0]</c> means the first argument the
	/// user typed in all of them.
	/// </para>
	/// <para>
	/// A program that returns an exit code is written as a <c>run</c> answering one and a
	/// <c>main</c> exiting with what it answered — the same shape Python's <c>__main__</c> guard
	/// takes here, and for the same reason: it is what keeps the body's own <c>return</c> meaning
	/// what it says.
	/// </para>
	/// </remarks>
	protected override void GenerateEntryPoint(EntryPoint entryPoint, CodeBlocker code)
	{
		Ensure.NotNull(entryPoint);
		Ensure.NotNull(code);

		string arguments = entryPoint.AcceptsArguments ? "args: Vec<String>" : string.Empty;
		string collect = entryPoint.AcceptsArguments ? "std::env::args().skip(1).collect()" : string.Empty;

		// Opened over both shapes, so the body's locals are typed whether it lands in main or in run.
		// Without it a join of two String locals was a bare + (E0308) and an i32 added to an i64 was
		// not widened (E0277) inside main, though both were inside any function (#338).
		using IDisposable types = OpenStaticTypeScope(entryPoint);
		if (entryPoint.AcceptsArguments)
		{
			RegisterStaticType(new VariableDeclaration("args", "string[]"));
		}

		if (entryPoint.ReturnsExitCode)
		{
			// A user's own run would be declared twice, so the helper takes another name then (#299).
			string run = UnclaimedName("run", "run_main");
			code.Write($"fn {run}({arguments}) -> i32 ");

			using (Scope helper = new(code))
			{
				WriteModuleImport(entryPoint, code);
				WriteBody(entryPoint.Body, code);
			}

			code.NewLine();
			code.Write("fn main() ");

			using Scope main = new(code);
			code.WriteLine($"std::process::exit({run}({collect}));");
			return;
		}

		code.Write("fn main() ");

		using Scope body = new(code);

		WriteModuleImport(entryPoint, code);
		if (entryPoint.AcceptsArguments)
		{
			code.WriteLine($"let args: Vec<String> = {collect};");
		}

		WriteBody(entryPoint.Body, code);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The compiler looks for <c>main</c> only at the crate root; one in a module is an ordinary
	/// private function and the crate fails with E0601.
	/// </remarks>
	protected override bool EntryPointsLeaveNamespaces => true;

	/// <summary>
	/// Brings the names of the module an entry point was declared in into its body.
	/// </summary>
	/// <param name="entryPoint">The entry point being written.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// The entry point is written at the crate root, where the compiler looks for it, and the body
	/// still names what was declared beside it (#128). A <c>use</c> inside the function reaches the
	/// module without adding anything to the crate root's own names.
	/// </remarks>
	private void WriteModuleImport(EntryPoint entryPoint, CodeBlocker code)
	{
		if (NamespacesLeftBy(entryPoint) is [_, ..] modules)
		{
			code.WriteLine("#[allow(unused_imports)]");
			code.WriteLine($"use self::{string.Join("::", modules)}::*;");
		}
	}

	/// <summary>
	/// Spells what a declaration said about who may see it, with a trailing space.
	/// </summary>
	/// <param name="node">The declaration to read.</param>
	/// <returns>The keyword and a space, or nothing.</returns>
	private static string SpellVisibilityOf(AstNode node) => SpellVisibilityKeyword(VisibilityOf(node));

	/// <summary>
	/// Spells a visibility, with a trailing space.
	/// </summary>
	/// <param name="visibility">The visibility to spell.</param>
	/// <returns>The keyword and a space, or nothing.</returns>
	/// <remarks>
	/// Rust's default is private to the module, so <c>pub</c> has to be written wherever anything
	/// outside is meant to reach the declaration — including on every field, which is what makes a
	/// generated data type usable at all. That is why <see cref="Visibility.Unspecified"/> is public
	/// here: a type nothing can read is not what a declaration that said nothing asked for.
	/// <para>
	/// <see cref="Visibility.Protected"/> is <c>pub(crate)</c>, which is the nearest Rust has and is
	/// not very near. Protected means visible to whatever derives from this, and nothing derives from
	/// anything here.
	/// </para>
	/// </remarks>
	private static string SpellVisibilityKeyword(Visibility visibility) => visibility switch
	{
		Visibility.Private => string.Empty,
		Visibility.Internal or Visibility.Protected => "pub(crate) ",
		_ => "pub ",
	};

	/// <summary>
	/// Spells a type in Rust.
	/// </summary>
	/// <param name="type">The type to spell.</param>
	/// <returns>The Rust source for it.</returns>
	/// <remarks>
	/// A reference is <c>&amp;</c>, and whether it is a <c>&amp;mut</c> is what
	/// <see cref="TypeReference.IsReadOnly"/> decides — which is the same question C++ answers with
	/// <c>const T&amp;</c> against <c>T&amp;</c>, asked in the other order. A pointer is a raw
	/// pointer, which is the only thing Rust has that a pointer is, and is <c>*const</c> or
	/// <c>*mut</c> for the same reason.
	/// <para>
	/// Borrowing an owned type gives the borrowed one rather than a reference to the owned one:
	/// <c>&amp;str</c> and <c>&amp;[T]</c>, never <c>&amp;String</c> or <c>&amp;Vec&lt;T&gt;</c>.
	/// </para>
	/// </remarks>
	private string SpellType(TypeReference type)
	{
		string core = SpellCoreType(type);

		if (type.Indirection == TypeIndirection.Pointer)
		{
			return $"*{(type.IsReadOnly ? "const" : "mut")} {core}";
		}

		if (type.Indirection == TypeIndirection.Reference)
		{
			return $"&{(type.IsReadOnly ? string.Empty : "mut ")}{Borrow(core)}";
		}

		return core;
	}

	/// <summary>
	/// Spells a type without saying how it is reached.
	/// </summary>
	/// <param name="type">The type to spell.</param>
	/// <returns>The owned form.</returns>
	/// <remarks>
	/// A trait is not a type a value can have, so a type naming one the document declares as an
	/// interface is a trait object: <c>dyn Shape</c> behind a reference or a pointer, and
	/// <c>Box&lt;dyn Shape&gt;</c> where it is held by value or as an element, since a trait object
	/// has no size of its own (#298).
	/// </remarks>
	private string SpellCoreType(TypeReference type)
	{
		string core = SpellTypeName(type);

		if (NamesTrait(type))
		{
			core = type.IsArray || type.Indirection == TypeIndirection.None ? $"Box<dyn {core}>" : $"dyn {core}";
		}

		return type.IsArray ? $"Vec<{core}>" : core;
	}

	/// <summary>
	/// Says whether a type names an interface the document declares, which Rust writes as a trait.
	/// </summary>
	/// <param name="type">The type to look up.</param>
	/// <returns>True when the name is a declared interface.</returns>
	private bool NamesTrait(TypeReference type) =>
		DeclaredTypes(GenerationRoot).Any(declared => declared.Kind == TypeDeclarationKind.Interface && declared.Name == type.Name);

	/// <summary>
	/// Spells a type's name and its arguments.
	/// </summary>
	/// <param name="type">The type whose name to spell.</param>
	/// <returns>The name as Rust writes it.</returns>
	/// <remarks>
	/// <c>list</c> and <c>dict</c> are the two names the AST has that Rust spells from the standard
	/// library rather than from the name. A container named without arguments is a container of the
	/// most general thing there is, which is what the caller left unsaid.
	/// </remarks>
	private string SpellTypeName(TypeReference type)
	{
		string unknown = TypeMappings[UnknownTypeName];

		if (string.Equals(type.Name, "list", StringComparison.OrdinalIgnoreCase))
		{
			return $"Vec<{(type.TypeArguments.Count == 1 ? SpellType(type.TypeArguments[0]) : unknown)}>";
		}

		if (string.Equals(type.Name, "dict", StringComparison.OrdinalIgnoreCase))
		{
			return type.TypeArguments.Count == 2
				? $"std::collections::HashMap<{SpellType(type.TypeArguments[0])}, {SpellType(type.TypeArguments[1])}>"
				: $"std::collections::HashMap<String, {unknown}>";
		}

		string name = TypeMappings.TryGetValue(type.Name, out string? mapped) ? mapped : type.Name;

		return type.TypeArguments.Count == 0
			? name
			: $"{name}<{string.Join(", ", type.TypeArguments.Select(SpellType))}>";
	}

	/// <summary>
	/// Gives the form a type takes when it is borrowed rather than owned.
	/// </summary>
	/// <param name="owned">The owned spelling.</param>
	/// <returns>The borrowed spelling, which is usually the same one.</returns>
	private static string Borrow(string owned)
	{
		if (BorrowedForms.TryGetValue(owned, out string? borrowed))
		{
			return borrowed;
		}

		// A borrowed sequence is a slice, whatever it is a sequence of.
		return owned.StartsWith("Vec<", StringComparison.Ordinal) && owned.EndsWith('>')
			? $"[{owned[4..^1]}]"
			: owned;
	}

	/// <inheritdoc/>
	/// <remarks>Rust writes a Unicode escape with the code point in braces.</remarks>
	protected override string EscapeCodeUnit(char c) => $"\\u{{{(int)c:X4}}}";
}
