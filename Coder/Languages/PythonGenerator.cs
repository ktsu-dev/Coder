// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.Coder.Languages;

using System.Collections.ObjectModel;
using System.Linq;
using ktsu.Coder.Ast;
using ktsu.CodeBlocker;

/// <summary>
/// Generates Python code from AST nodes.
/// </summary>
/// <remarks>
/// Python has neither access modifiers nor constants, so <see cref="Visibility"/> and
/// <see cref="VariableDeclaration.IsConstant"/> are deliberately dropped, the same way JavaScript
/// drops the types the AST carries. The conventions Python does have for both — a leading underscore
/// for a non-public member, an upper-case name for a constant — are spellings of the identifier
/// rather than modifiers on the declaration, and renaming a declaration here would leave every
/// <see cref="VariableReference"/> to it naming something that no longer exists.
/// </remarks>
public class PythonGenerator : StandardLanguageGenerator
{
	private HashSet<FieldDeclaration>? instanceInitialisedFields;

	/// <summary>
	/// The names the class being written holds at class scope, which a static getter's invented name
	/// must stay clear of.
	/// </summary>
	private HashSet<string> classScopeNames = new(StringComparer.Ordinal);

	/// <summary>
	/// The root <see cref="writtenModuleFields"/> was worked out for.
	/// </summary>
	private AstNode? writtenModuleFieldsRoot;

	/// <summary>
	/// The module-level fields something in the document assigns to.
	/// </summary>
	private HashSet<string> writtenModuleFields = new(StringComparer.Ordinal);

	/// <summary>
	/// Gets the unique identifier for this language generator.
	/// </summary>
	public override string LanguageId => "python";

	/// <summary>
	/// Gets the display name for this language generator.
	/// </summary>
	public override string DisplayName => "Python";

	/// <summary>
	/// Gets the file extension (without the dot) used for this language.
	/// </summary>
	public override string FileExtension => "py";

	/// <summary>
	/// Spells a boolean literal. Python capitalizes them.
	/// </summary>
	/// <param name="value">The literal's value.</param>
	/// <returns>The keyword Python uses.</returns>
	protected override string FormatBoolean(bool value) => value ? "True" : "False";

	/// <inheritdoc/>
	/// <remarks>
	/// The hard keywords, which <c>keyword.kwlist</c> lists. The soft ones — <c>match</c>,
	/// <c>case</c>, <c>type</c> and <c>_</c> — are keywords only where a statement starts with them
	/// and are legal names everywhere else, so they are left alone. An escaped name has an underscore
	/// appended, which is a rename: Python has no way to use a keyword as a name, and the trailing
	/// underscore is the spelling PEP 8 gives for exactly this.
	/// </remarks>
	protected override IReadOnlySet<string> ReservedWords { get; } = new HashSet<string>(StringComparer.Ordinal)
	{
		"False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue", "def",
		"del", "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is",
		"lambda", "nonlocal", "not", "or", "pass", "raise", "return", "try", "while", "with", "yield",
		"self",
	};

	/// <inheritdoc/>
	/// <remarks>
	/// The literal words, which a reference written as text means as Python means them, and
	/// <c>self</c>, the receiver every method is given. <c>self</c> is not a keyword, but it is
	/// reserved here because a method's parameter of that name would collide with the receiver
	/// (#403): it is declared <c>self_</c>, and a reference to it says so.
	/// </remarks>
	protected override bool IsReceiverWord(string word) => word is "True" or "False" or "None" or "self";

	/// <summary>
	/// Ends a statement. Python has no terminator, and the function body emits the line breaks, so
	/// this deliberately writes nothing.
	/// </summary>
	/// <param name="code">The writer, left untouched.</param>
	protected override void EndStatement(CodeBlocker code)
	{
		// Python statements end at the newline the caller writes.
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Python puts the chosen values around the condition rather than after it, so the same node
	/// comes out as <c>go if ready else wait</c> where the others write <c>ready ? go : wait</c>.
	/// This is the whole of the difference: the operands are the same three and only their order
	/// changes, which is why the node is worth having rather than the text.
	/// </remarks>
	protected override void GenerateConditionalExpression(ConditionalExpression conditional, CodeBlocker code)
	{
		Ensure.NotNull(conditional);
		Ensure.NotNull(code);

		code.Write("(");
		GenerateInternal(conditional.WhenTrue, code);
		code.Write(" if ");
		GenerateInternal(conditional.Condition, code);
		code.Write(" else ");
		GenerateInternal(conditional.WhenFalse, code);
		code.Write(")");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Python's documentation is a docstring rather than a comment, and a docstring belongs inside
	/// the construct it documents — which is a different shape from every other language here. Rather
	/// than move the lines somewhere the other three cannot follow, they are emitted as ordinary
	/// <c>#</c> comments: the reader still gets them, and nothing claims to be a docstring that is
	/// not one.
	/// </remarks>
	protected override string DocumentationPrefix => "#";

	/// <inheritdoc/>
	protected override string CommentPrefix => "#";

	/// <inheritdoc/>
	/// <remarks>
	/// A decorator, which is the one of these that is an ordinary runtime value: <c>@name</c> looks
	/// the name up and calls it on what follows. That makes it the closest of the four to being a
	/// caller's own, and the least likely to be something the language itself reads.
	/// </remarks>
	protected override string? SpellAnnotation(Annotation annotation, PreambleSite site) =>
		site == PreambleSite.Field ? null : $"@{annotation}";

	/// <inheritdoc/>
	/// <remarks>
	/// Python has the thing itself. An automatic property is a plain attribute — Python stores
	/// whatever is assigned to one and there is nothing to declare — so it comes out as the
	/// annotated name, which is what a reader and a type checker both want. One with bodies is a
	/// <c>@property</c> and its <c>@name.setter</c>, which is the language's own spelling and needs
	/// no import.
	/// </remarks>
	protected override void GeneratePropertyDeclaration(PropertyDeclaration declaration, CodeBlocker code)
	{
		Ensure.NotNull(declaration);
		Ensure.NotNull(code);

		string name = EscapeIdentifier(declaration.Name ?? "value");
		// The two spellings of a type: an annotation on a name is a colon, and on a function it is
		// an arrow. Same type, and Python is particular about which goes where.
		string annotation = declaration.Type is TypeReference type ? $": {PythonTypeFromGenericType(type)}" : string.Empty;
		string result = declaration.Type is TypeReference answered ? $" -> {PythonTypeFromGenericType(answered)}" : string.Empty;

		WritePreamble(declaration, code, PreambleSite.Property);

		if (declaration.IsAutomatic)
		{
			code.Write($"{name}{annotation} = ");
			WriteUnassignedValue(declaration.Type, code);
			code.WriteLine();
			return;
		}

		if (declaration.IsStatic)
		{
			GenerateStaticAccessors(declaration, annotation, result, code);
			return;
		}

		if (declaration.CanRead)
		{
			code.WriteLine("@property");
			code.Write($"def {name}(self){result}:");
			WriteAccessorBody(declaration, isSetter: false, code);
		}

		if (declaration.CanWrite && !declaration.CanRead)
		{
			// `@name.setter` is an attribute of the property the getter made, so with no getter there
			// is nothing for the decorator to name and the class statement raises NameError. The
			// property is built from the setter alone instead.
			string setter = $"_set_{name}";
			code.Write($"def {setter}(self, value{annotation}) -> None:");
			WriteAccessorBody(declaration, isSetter: true, code);
			code.WriteLine($"{name} = property(fset={setter})");
			return;
		}

		if (declaration.CanWrite)
		{
			code.WriteLine($"@{name}.setter");
			code.Write($"def {name}(self, value{annotation}) -> None:");
			WriteAccessorBody(declaration, isSetter: true, code);
		}
	}

	/// <summary>
	/// Writes a static property with bodies as a getter and a setter on the class.
	/// </summary>
	/// <param name="declaration">The property to write.</param>
	/// <param name="annotation">The value's type, spelled as a parameter annotation.</param>
	/// <param name="result">The value's type, spelled as a return annotation.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// A <c>@property</c> works only on an instance: read from the class, it answers the property
	/// object itself rather than calling the getter. Python has no static property, so this one
	/// becomes the two <c>@staticmethod</c> functions C, Rust and Go already lower it to, named the
	/// way they name them (<c>limit()</c> and <c>set_limit(value)</c>), and reachable from the class.
	/// <para>
	/// A class attribute and a function of one name are one name in Python, and the function written
	/// second replaces the attribute, so a getter that would take the name of something else in the
	/// class is <c>get_limit()</c> instead, as it is in the other targets (#444).
	/// </para>
	/// </remarks>
	private void GenerateStaticAccessors(PropertyDeclaration declaration, string annotation, string result, CodeBlocker code)
	{
		if (declaration.CanRead)
		{
			code.WriteLine("@staticmethod");
			string getter = declaration.GetterName(NamingStyle.Snake);
			if (classScopeNames.Contains(getter))
			{
				getter = NameStyles.Spell($"get {declaration.Name ?? "value"}", NamingStyle.Snake);
			}

			classScopeNames.Add(getter);
			code.Write($"def {EscapeIdentifier(getter)}(){result}:");
			WriteAccessorBody(declaration, isSetter: false, code);
		}

		if (declaration.CanWrite)
		{
			code.WriteLine("@staticmethod");
			code.Write($"def {EscapeIdentifier(declaration.SetterName(NamingStyle.Snake))}(value{annotation}) -> None:");
			WriteAccessorBody(declaration, isSetter: true, code);
		}
	}

	/// <summary>
	/// Writes an accessor's statements, indented under it.
	/// </summary>
	/// <param name="declaration">The property the accessor belongs to.</param>
	/// <param name="isSetter">True to write the setter's body; false to write the getter's.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// An empty one is <c>pass</c>, for the reason an empty class is: Python's body is delimited by
	/// indentation, so there is nothing to write that is nothing.
	/// </remarks>
	private void WriteAccessorBody(PropertyDeclaration declaration, bool isSetter, CodeBlocker code)
	{
		Collection<AstNode> body = isSetter ? declaration.SetterBody : declaration.GetterBody;
		using IDisposable types = OpenStaticTypeScope(declaration, isSetter);
		code.WriteLine();

		using IndentScope statements = new(code);
		WriteGlobalDeclarations(body, [], code);

		if (body.Count == 0)
		{
			code.WriteLine("pass");
			return;
		}

		foreach (AstNode statement in body)
		{
			GenerateInternal(statement, code);
			code.WriteLine();
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <c>from __future__ import annotations</c>, which defers every annotation in the module. Python
	/// before 3.14 evaluates an annotation when the <c>def</c> or the class body runs, so a factory
	/// answering its own class, a method taking another instance, or a parameter naming a class
	/// declared further down is a name that does not exist yet and the module raises
	/// <c>NameError</c> on import. Deferring them all is the language's own answer and needs nothing
	/// to know which names are forward; a base list is an expression rather than an annotation, which
	/// is why <see cref="PythonBaseFromGenericType"/> still quotes. A future statement has to come
	/// before any other, so it is written here rather than as an import.
	/// </remarks>
	protected override bool WriteFileDirectives(SourceFile file, CodeBlocker code)
	{
		Ensure.NotNull(file);
		Ensure.NotNull(code);

		if (file.Members.Count == 0)
		{
			return false;
		}

		code.WriteLine("from __future__ import annotations");
		return true;
	}

	/// <inheritdoc/>
	protected override string? SpellImport(string import)
	{
		Ensure.NotNull(import);
		return import.StartsWith("import ", StringComparison.Ordinal) || import.StartsWith("from ", StringComparison.Ordinal)
			? import
			: $"import {import}";
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Python has no literal for these, and <c>math.nan</c> would need an import that
	/// <c>float("nan")</c> does not.
	/// </remarks>
	protected override string SpellNonFiniteDouble(double value) =>
		double.IsNaN(value) ? "float(\"nan\")" : value > 0 ? "float(\"inf\")" : "float(\"-inf\")";

	/// <inheritdoc/>
	protected override IEnumerable<string> RequiredImports(SourceFile file)
	{
		Ensure.NotNull(file);
		if (ContainsEnum(file.Members))
		{
			yield return "from enum import IntEnum";
		}

		if (ContainsFloatingRemainder(file) || ContainsInScope(file, IsGuardedFloatingDivision))
		{
			yield return MathModule;
		}
	}

	/// <summary>
	/// Reads whether a node is a floating quotient that <see cref="WriteFloatingDivision"/> guards,
	/// and so needs <c>math</c>.
	/// </summary>
	private bool IsGuardedFloatingDivision(AstNode node) => node switch
	{
		BinaryExpression { Operator: BinaryOperator.Divide } binary => NeedsDivisionGuard(binary.Left, binary.Right),
		AssignmentStatement { Operator: AssignmentOperator.DivideAssign } assignment => NeedsDivisionGuard(assignment.Target, assignment.Value),
		_ => false,
	};

	/// <summary>
	/// Reads whether a quotient is floating and its divisor can be zero.
	/// </summary>
	/// <remarks>
	/// A divisor that is a literal other than zero cannot raise, so <c>x / 2.0</c> is left as it is.
	/// </remarks>
	private bool NeedsDivisionGuard(Expression dividend, Expression divisor) =>
		FloatingRemainderType(dividend, divisor) is not null && !IsNonZeroLiteral(divisor);

	private static bool IsNonZeroLiteral(Expression operand) => operand switch
	{
		LiteralExpression<int> literal => literal.Value != 0,
		LiteralExpression<long> literal => literal.Value != 0,
		LiteralExpression<float> literal => literal.Value.CompareTo(0f) != 0,
		LiteralExpression<double> literal => literal.Value.CompareTo(0d) != 0,
		_ => false,
	};

	private static bool IsFiniteLiteral(Expression operand) => operand switch
	{
		LiteralExpression<int> or LiteralExpression<long> => true,
		LiteralExpression<float> literal => float.IsFinite(literal.Value),
		LiteralExpression<double> literal => double.IsFinite(literal.Value),
		_ => false,
	};

	/// <summary>
	/// The module that defines <c>math.fmod</c>, and the IEEE 754 results a floating quotient or
	/// remainder by zero gives everywhere else.
	/// </summary>
	private const string MathModule = "math";

	/// <inheritdoc/>
	/// <remarks>
	/// Python's <c>%</c> takes floats, but it floors and the result takes the divisor's sign, so
	/// <c>-7.5 % 2.0</c> is <c>0.5</c> where the C family's <c>fmod</c> gives <c>-1.5</c>. An integer
	/// remainder is truncated by <see cref="GenerateBinary"/> before the base class is asked.
	/// </remarks>
	protected override bool SpellsFloatingRemainderAsCall => true;

	/// <inheritdoc/>
	/// <remarks>
	/// <c>math.fmod</c> truncates, matching C's <c>fmod</c>. Python has one floating type, so a
	/// remainder taken in <c>float</c> is written the same as one taken in <c>double</c>.
	/// <para>
	/// <c>math.fmod</c> raises where IEEE 754 gives NaN, for a zero divisor or an infinite dividend,
	/// and every other target returns NaN there (#425). Those two cases are answered before it is
	/// called, each only where the operand could be one. <c>math.fmod(a, inf)</c> is already <c>a</c>,
	/// and a NaN operand already gives NaN.
	/// </para>
	/// </remarks>
	protected override void WriteFloatingRemainder(Expression dividend, Expression divisor, string floatingType, CodeBlocker code)
	{
		Ensure.NotNull(dividend);
		Ensure.NotNull(divisor);
		Ensure.NotNull(code);
		bool divisorCanBeZero = !IsNonZeroLiteral(divisor);
		bool dividendCanBeInfinite = !IsFiniteLiteral(dividend);
		if (!divisorCanBeZero && !dividendCanBeInfinite)
		{
			code.Write("math.fmod(");
			GenerateInternal(dividend, code);
			code.Write(", ");
			GenerateInternal(divisor, code);
			code.Write(")");
			return;
		}

		WriteReadingTwice(dividend, divisor, code, (left, right) =>
		{
			code.Write("(math.nan if ");
			if (divisorCanBeZero)
			{
				right();
				code.Write(" == 0");
			}

			if (divisorCanBeZero && dividendCanBeInfinite)
			{
				code.Write(" or ");
			}

			if (dividendCanBeInfinite)
			{
				code.Write("math.isinf(");
				left();
				code.Write(")");
			}

			code.Write(" else math.fmod(");
			left();
			code.Write(", ");
			right();
			code.Write("))");
		});
	}

	/// <summary>
	/// Writes the IEEE 754 quotient of two operands, at least one of them floating.
	/// </summary>
	/// <param name="dividend">The left operand.</param>
	/// <param name="divisor">The right operand.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// Python's <c>/</c> raises <c>ZeroDivisionError</c> for a zero divisor, where every other target
	/// gives an infinity signed by both operands, or NaN when the dividend is zero or NaN (#425). The
	/// zero divisor is answered before <c>/</c> is reached. <c>-0.0</c> is a zero, so it reaches the
	/// same branch, and <c>math.copysign</c> reads its sign.
	/// </remarks>
	private void WriteFloatingDivision(Expression dividend, Expression divisor, CodeBlocker code) =>
		WriteReadingTwice(dividend, divisor, code, (left, right) =>
		{
			code.Write("(");
			left();
			code.Write(" / ");
			right();
			code.Write(" if ");
			right();
			code.Write(" != 0 else math.copysign(math.inf, ");
			left();
			code.Write(") * math.copysign(1.0, ");
			right();
			code.Write(") if ");
			left();
			code.Write(" != 0 and not math.isnan(");
			left();
			code.Write(") else math.nan)");
		});

	/// <summary>
	/// Writes an expression that reads each of two operands more than once.
	/// </summary>
	/// <param name="left">The left operand.</param>
	/// <param name="right">The right operand.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="write">Writes the expression, given a writer for each operand.</param>
	/// <remarks>
	/// An operand that is a literal or a variable reads the same every time; when either is anything
	/// else both are bound once, as the parameters of a lambda called where it stands, so a call is not
	/// made twice.
	/// </remarks>
	private void WriteReadingTwice(Expression left, Expression right, CodeBlocker code, Action<Action, Action> write)
	{
		if (IsReadTwiceSafely(left) && IsReadTwiceSafely(right))
		{
			write(() => GenerateInternal(left, code), () => GenerateInternal(right, code));
			return;
		}

		code.Write("(lambda a, b: ");
		write(() => code.Write("a"), () => code.Write("b"));
		code.Write(")(");
		GenerateInternal(left, code);
		code.Write(", ");
		GenerateInternal(right, code);
		code.Write(")");
	}

	private static bool ContainsEnum(IEnumerable<AstNode> nodes)
	{
		foreach (AstNode node in nodes)
		{
			if (node is EnumDeclaration
				|| (node is ClassDeclaration declaration && ContainsEnum(declaration.Members))
				|| (node is NamespaceDeclaration namespaceDeclaration && ContainsEnum(namespaceDeclaration.Members)))
			{
				return true;
			}
		}

		return false;
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Python has nothing that is checked before the program runs, so what was asserted is written as
	/// a comment. Dropping it would leave a file that looks like one still making the guarantee.
	/// </remarks>
	protected override void GenerateCompileTimeAssertion(CompileTimeAssertion assertion, CodeBlocker code)
	{
		Ensure.NotNull(assertion);
		Ensure.NotNull(code);

		WriteInexpressible(code, $"asserted at build time: {assertion.Condition}");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// An alias is an ordinary assignment in Python, which is what a type alias is there.
	/// </remarks>
	protected override void GenerateUsingAlias(UsingAlias usingAlias, CodeBlocker code)
	{
		Ensure.NotNull(usingAlias);
		Ensure.NotNull(code);

		WritePreamble(usingAlias, code, PreambleSite.Type);
		code.WriteLine($"{EscapeIdentifier(usingAlias.Name ?? string.Empty)} = {PythonTypeFromGenericType(usingAlias.AliasedType ?? new TypeReference("object"))}");
	}

	/// <inheritdoc/>
	/// <remarks>
	/// An argument that names the member it is for becomes a keyword argument, which is what Python
	/// has in place of a designated initialiser and reads the same way. A construction with no type
	/// is a literal rather than a call: a dictionary when its arguments are named, a list when they
	/// are not, which is what a language with no aggregate type to name uses instead.
	/// </remarks>
	protected override void GenerateConstructionExpression(ConstructionExpression construction, CodeBlocker code)
	{
		Ensure.NotNull(construction);
		Ensure.NotNull(code);

		if (construction.Type is null)
		{
			WriteLiteral(construction, code);
			return;
		}

		code.Write($"{PythonTypeFromGenericType(construction.Type)}(");
		WriteArguments(construction, code);
		code.Write(")");
	}

	/// <summary>
	/// Writes a typeless construction as the literal Python builds that value with.
	/// </summary>
	/// <param name="construction">The expression whose arguments to write.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteLiteral(ConstructionExpression construction, CodeBlocker code)
	{
		bool named = construction.Arguments.Any(argument => argument is MemberInitialiser);

		code.Write(named ? "{" : "[");

		IReadOnlyList<AstNode> elements = WrittenElements(construction);

		for (int index = 0; index < elements.Count; index++)
		{
			if (index > 0)
			{
				code.Write(", ");
			}

			if (elements[index] is MemberInitialiser member)
			{
				code.Write($"\"{member.Name}\": ");
				GenerateInternal(member.Value!, code);
				continue;
			}

			GenerateInternal(elements[index], code);
		}

		code.Write(named ? "}" : "]");
	}

	/// <summary>
	/// Writes a construction's arguments, separated by commas.
	/// </summary>
	/// <param name="construction">The expression whose arguments to write.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteArguments(ConstructionExpression construction, CodeBlocker code)
	{
		IReadOnlyList<AstNode> elements = WrittenElements(construction);

		for (int index = 0; index < elements.Count; index++)
		{
			if (index > 0)
			{
				code.Write(", ");
			}

			if (elements[index] is MemberInitialiser member)
			{
				code.Write($"{EscapeIdentifier(member.Name ?? string.Empty)}=");
				GenerateInternal(member.Value!, code);
				continue;
			}

			GenerateInternal(elements[index], code);
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Python has no enumeration syntax; <c>enum.IntEnum</c> is a class. A member with no value of its
	/// own is one more than the member before it, matching what a language with real enumerations
	/// would give it; see <see cref="LanguageGeneratorBase.EnumMemberValues"/>. The
	/// <c>from enum import IntEnum</c> this needs belongs to the file rather than to the declaration.
	/// <para>
	/// <c>IntEnum</c> rather than <c>Enum</c>, because every other target orders an enumeration's
	/// values by their numbers, and a plain <c>Enum</c> member defines no ordering at all:
	/// <c>a &lt; b</c> raises <c>TypeError</c> at run time.
	/// </para>
	/// </remarks>
	protected override void GenerateEnumDeclaration(EnumDeclaration enumDecl, CodeBlocker code)
	{
		Ensure.NotNull(enumDecl);
		Ensure.NotNull(code);

		WritePreamble(enumDecl, code, PreambleSite.Enum);
		code.WriteLine($"class {EscapeIdentifier(enumDecl.Name ?? "UnnamedEnum")}(IntEnum):");

		using IndentScope body = new(code);
		if (enumDecl.Members.Count == 0)
		{
			code.WriteLine("pass");
			return;
		}

		foreach ((EnumMember member, string value) in enumDecl.Members.Zip(EnumMemberValues(enumDecl)))
		{
			string spelled = RenameSiblingMembers(enumDecl, value, sibling => ReservedWords.Contains(sibling) ? EscapeIdentifier(sibling) : null);
			code.WriteLine($"{EscapeIdentifier(member.Name ?? "UNNAMED")} = {spelled}");
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// A field is written as an annotated class attribute. One with no initialiser is given its type's
	/// zero, or <c>None</c> where the type has none, because a bare annotation creates no attribute:
	/// <c>self.count += 1</c> would raise <c>AttributeError</c> on a fresh instance, where every other
	/// target starts the field at zero (#345). Each value it can be given is immutable, so a class-level
	/// default is safe to share between instances.
	/// </remarks>
	protected override void GenerateFieldDeclaration(FieldDeclaration field, CodeBlocker code)
	{
		Ensure.NotNull(field);
		Ensure.NotNull(code);

		WritePreamble(field, code, PreambleSite.Field);
		code.Write(EscapeIdentifier(field.Name ?? "unnamed"));

		if (field.Type is TypeReference type)
		{
			code.Write($": {PythonTypeFromGenericType(type)}");
		}

		if (field.InitialValue is not null && instanceInitialisedFields?.Contains(field) != true)
		{
			code.Write(" = ");
			GenerateInternal(field.InitialValue, code);
		}
		else if (field.InitialValue is null)
		{
			code.Write(" = ");
			WriteUnassignedValue(field.Type, code);
		}

		code.WriteLine();
	}

	/// <summary>
	/// Writes the value a field or automatic property holds before anything is assigned to it.
	/// </summary>
	/// <param name="type">The declared type, or null where none is declared.</param>
	/// <param name="code">The writer to emit into.</param>
	private void WriteUnassignedValue(TypeReference? type, CodeBlocker code)
	{
		if (ZeroValue(type) is Expression zero)
		{
			GenerateInternal(zero, code);
			return;
		}

		if (type is not null && EnumZeroMember(type) is EnumMember { Name: string member })
		{
			code.Write($"{PythonTypeFromGenericType(type)}.{EscapeIdentifier(member)}");
			return;
		}

		code.Write("None");
	}

	/// <summary>
	/// Declares <c>global</c> the module-level fields a body assigns to.
	/// </summary>
	/// <param name="body">The statements of the body about to be written.</param>
	/// <param name="parameters">The parameters the body can see, which shadow a module field of the same name.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// Python decides a name's scope from the whole function before running any of it: one assignment
	/// anywhere makes the name local everywhere in that body, so the read in <c>count += 1</c> finds an
	/// unbound local and raises <c>UnboundLocalError</c>. A <c>global</c> line is what says the
	/// assignment means the module's. Only fields the body itself assigns are listed, because a read
	/// alone already reaches the module and a declaration nothing needs is noise.
	/// </remarks>
	private void WriteGlobalDeclarations(IEnumerable<AstNode> body, IEnumerable<Parameter> parameters, CodeBlocker code)
	{
		if (!ReferenceEquals(writtenModuleFieldsRoot, GenerationRoot))
		{
			writtenModuleFieldsRoot = GenerationRoot;
			writtenModuleFields = WrittenFileScopeFields();
		}

		if (writtenModuleFields.Count == 0)
		{
			return;
		}

		AstNode[] nodes = [.. body.SelectMany(SelfAndDescendants)];
		HashSet<string> shadowed = new(
			parameters.Select(parameter => parameter.Name).OfType<string>()
				.Concat(nodes.OfType<VariableDeclaration>().Select(declaration => declaration.Name)),
			StringComparer.Ordinal);

		List<string> globals = [.. nodes
			.OfType<AssignmentStatement>()
			.Select(assignment => assignment.Target)
			.OfType<VariableReference>()
			.Select(reference => reference.Name.Split('.')[0])
			.Where(name => writtenModuleFields.Contains(name) && !shadowed.Contains(name))
			.Distinct(StringComparer.Ordinal)];

		if (globals.Count > 0)
		{
			code.WriteLine($"global {string.Join(", ", globals.Select(EscapeIdentifier))}");
		}
	}

	/// <inheritdoc/>
	protected override void GenerateFunctionDeclaration(FunctionDeclaration funcDecl, CodeBlocker code)
	{
		Ensure.NotNull(funcDecl);
		Ensure.NotNull(code);

		using IDisposable types = OpenStaticTypeScope(funcDecl);
		WritePreamble(funcDecl, code, PreambleSite.Function);

		// The same reason a class's parameters are written down: TypeVar needs an import.
		WriteTypeParametersDown(funcDecl.TypeParameters, code);

		// Function signature
		code.Write($"def {EscapeIdentifier(funcDecl.Name ?? "unnamed_function")}(");
		GenerateParameterList(funcDecl.Parameters, code);
		code.Write(")");

		// Add return type hint if available
		if (funcDecl.ReturnType != null)
		{
			code.Write($" -> {PythonTypeFromGenericType(funcDecl.ReturnType)}");
		}

		code.WriteLine(":");

		// Python's body is delimited by indentation alone, so there is no brace scope to open.
		using IndentScope body = new(code);
		WriteGlobalDeclarations(funcDecl.Body, funcDecl.Parameters, code);

		// Function body
		if (funcDecl.Body.Count == 0)
		{
			// Empty function body needs a pass statement
			code.WriteLine("pass");
		}
		else
		{
			// Generate each statement in the body. EndStatement writes nothing for Python, so the
			// line break is this loop's to write.
			foreach (AstNode statement in funcDecl.Body)
			{
				GenerateInternal(statement, code);
				code.WriteLine();
			}
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Python's suite may not be empty, so a class with no members gets a <c>pass</c>, the same way an
	/// empty function body does.
	/// </remarks>
	protected override void GenerateClassDeclaration(ClassDeclaration classDecl, CodeBlocker code)
	{
		Ensure.NotNull(classDecl);
		Ensure.NotNull(code);

		// C++ can attach a declaration to a type it does not own, by specialising a template on it.
		// Nothing here can, so the fact is written down rather than lost: what follows is an
		// ordinary declaration, and the comment says which type it was the declaration for.
		if (classDecl.IsSpecialisation)
		{
			WriteInexpressible(code, $"specialised for {string.Join(", ", classDecl.SpecialisationArguments)}");
		}

		// Python's @dataclass is what a record asks for, and it is not written here: the decorator
		// needs an import, and a class is generated on its own as readily as inside a file whose
		// imports the AST carries. Emitting one would be a change to how this generator writes a
		// file rather than to how it writes a class.
		WritePreamble(classDecl, code, PreambleSite.Type);
		WriteTypePromises(classDecl, code);

		// Python has TypeVar and Generic, and both need an import the AST does not carry for a
		// class generated on its own -- the same reason @dataclass is not written above.
		WriteTypeParametersDown(classDecl.TypeParameters, code);

		code.Write($"class {EscapeIdentifier(classDecl.Name ?? "UnnamedClass")}");

		// Python inherits from as many things as it is given and has no separate notion of an
		// interface, so the base and the interfaces are one list of bases -- which is what the
		// abstract base classes in the standard library already are.
		string? declaring = classDecl.Name;
		string[] bases =
		[
			.. classDecl.BaseType is TypeReference baseType ? (string[])[PythonBaseFromGenericType(baseType, declaring)] : [],
			.. classDecl.Interfaces.Select(implemented => PythonBaseFromGenericType(implemented, declaring)),
		];

		if (bases.Length > 0)
		{
			code.Write($"({string.Join(", ", bases)})");
		}

		code.WriteLine(":");

		HashSet<FieldDeclaration>? previousFields = instanceInitialisedFields;
		instanceInitialisedFields = new HashSet<FieldDeclaration>(
			InstanceInitialised(classDecl, NeedsConstruction),
			ReferenceEqualityComparer.Instance);
		HashSet<string> previousNames = classScopeNames;
		classScopeNames = NamesOf(classDecl.Members);
		try
		{
			// Python's body is delimited by indentation alone, so there is no brace scope to open.
			using IndentScope members = new(code);

			bool hasConstructor = classDecl.Members
				.OfType<FunctionDeclaration>()
				.Any(member => member.Kind == FunctionKind.Constructor);
			// Python inherits a constructor, so a class with nothing of its own to initialise writes
			// none and takes whatever its base takes. One written for a subclass would hide the base's
			// and refuse its arguments.
			bool synthesiseConstructor = !hasConstructor && instanceInitialisedFields.Count > 0;

			if (classDecl.Members.Count == 0 && !synthesiseConstructor)
			{
				code.WriteLine("pass");
				return;
			}

			// EndStatement writes nothing for Python, so the line break is this loop's to write.
			foreach (AstNode member in classDecl.Members)
			{
				if (member is FunctionDeclaration method)
				{
					GenerateMethod(method, classDecl, code);
				}
				else
				{
					GenerateInternal(member, code);
				}

				code.WriteLine();
			}

			if (synthesiseConstructor)
			{
				// A subclass's constructor passes on whatever it is given, so it still accepts what the
				// base's constructor does and only adds the initialisers.
				bool forwards = classDecl.BaseType is not null;
				code.WriteLine(forwards ? "def __init__(self, *args, **kwargs):" : "def __init__(self):");
				using IndentScope body = new(code);
				if (forwards)
				{
					code.WriteLine("super().__init__(*args, **kwargs)");
				}

				WriteConstructorPrologue(classDecl, code, NeedsConstruction, WriteInstanceInitialiser);
			}
		}
		finally
		{
			instanceInitialisedFields = previousFields;
			classScopeNames = previousNames;
		}
	}

	/// <summary>
	/// Emits a function as a method, which in Python means giving it the receiver as its first
	/// parameter.
	/// </summary>
	/// <param name="method">The function to emit as a method.</param>
	/// <param name="declaration">The containing class.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// <c>self</c> is Python's spelling of the receiver a method is called on. It is not carried in
	/// the AST — no other target language has it — so it is supplied here rather than being something
	/// the user has to remember to add as a parameter and then remove for every other language.
	/// <para>
	/// A static method is the one case where that receiver is not supplied, because
	/// <c>@staticmethod</c> is what says there is none. Every other language spells <c>static</c>
	/// alongside the signature; Python spells it by changing the signature.
	/// </para>
	/// </remarks>
	private void GenerateMethod(FunctionDeclaration method, ClassDeclaration declaration, CodeBlocker code)
	{
		using IDisposable types = OpenStaticTypeScope(method);
		WritePreamble(method, code, PreambleSite.Method);
		WriteTypeParametersDown(method.TypeParameters, code);

		if (method.Definition != FunctionDefinition.Provided)
		{
			string state = method.Definition == FunctionDefinition.Defaulted ? "supplied by the language" : "deleted";
			WriteInexpressible(code, $"{method.Name} is {state}, which Python has no way to say.");
			return;
		}

		if (method.Kind is FunctionKind.Operator or FunctionKind.ConversionOperator && SpecialMethodName(method) is null)
		{
			string described = method.Kind == FunctionKind.ConversionOperator
				? $"conversion to {method.ReturnType}"
				: $"operator {method.Name}";
			WriteInexpressible(code, $"{described} has no Python spelling.");
			return;
		}

		WriteMethodSignature(method, code);

		using IndentScope body = new(code);
		WriteGlobalDeclarations(method.Body, method.Parameters, code);

		// A method a derived class has to supply is a method whose body is a refusal. Python has no
		// declaration without a definition, so the definition says what calling it means.
		if (method.IsAbstract)
		{
			code.WriteLine("raise NotImplementedError");
			return;
		}

		WriteInitialiserAssignments(method, code);
		if (method.Kind == FunctionKind.Constructor)
		{
			WriteConstructorPrologue(declaration, code, NeedsConstruction, WriteInstanceInitialiser);
		}

		if (method.Body.Count == 0 && method.Initialisers.Count == 0)
		{
			code.WriteLine("pass");
			return;
		}

		foreach (AstNode statement in method.Body)
		{
			GenerateInternal(statement, code);
			code.WriteLine();
		}
	}

	private static bool NeedsConstruction(FieldDeclaration field) =>
		field.InitialValue is not null and not (
			LiteralExpression<string>
			or LiteralExpression<int>
			or LiteralExpression<long>
			or LiteralExpression<float>
			or LiteralExpression<double>
			or LiteralExpression<bool>);

	private void WriteInstanceInitialiser(FieldDeclaration field, CodeBlocker code)
	{
		code.Write($"self.{EscapeIdentifier(field.Name ?? "unnamed")} = ");
		GenerateInternal(field.InitialValue!, code);
		code.WriteLine();
	}

	/// <summary>
	/// Writes a method's signature, up to and including the colon that opens its suite.
	/// </summary>
	/// <param name="method">The declaration being emitted.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// The receiver is supplied here rather than carried in the AST, because no other target language
	/// has one — and it is left out of a static method, which is what <c>@staticmethod</c> means.
	/// </remarks>
	private void WriteMethodSignature(FunctionDeclaration method, CodeBlocker code)
	{
		// A static or friend operator declares its left operand as a parameter, and a special method
		// receives the left operand as its first parameter, so that parameter is the receiver.
		bool receiverDeclared = IsReceiverDeclared(method);
		if (method.IsStatic && !receiverDeclared)
		{
			code.WriteLine("@staticmethod");
		}

		code.Write($"def {SpecialMethodName(method) ?? SpellMethodName(method)}(");

		bool needsSeparator = !method.IsStatic && !receiverDeclared;
		if (needsSeparator)
		{
			code.Write("self");
		}

		for (int index = 0; index < method.Parameters.Count; index++)
		{
			if (needsSeparator)
			{
				code.Write(", ");
			}

			GenerateParameter(method.Parameters[index], code, index);
			needsSeparator = true;
		}

		code.Write(")");

		if (method.ReturnType is not null && method.Kind is FunctionKind.Method or FunctionKind.Operator or FunctionKind.ConversionOperator)
		{
			code.Write($" -> {PythonTypeFromGenericType(method.ReturnType)}");
		}

		code.WriteLine(":");
	}

	/// <summary>
	/// Writes what the type's members start at, as assignments at the top of the body.
	/// </summary>
	/// <param name="method">The declaration being emitted.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <remarks>
	/// Python assigns where C++ initialises, in the order declared, which is what the initialiser
	/// means where there is no initialiser list to put it in.
	/// <para>
	/// One with no value value-initialises the member, as C++'s <c>x()</c> does. Python has no type
	/// to take a default from, so the member is created holding <c>None</c>.
	/// </para>
	/// </remarks>
	private void WriteInitialiserAssignments(FunctionDeclaration method, CodeBlocker code)
	{
		foreach (MemberInitialiser initialiser in method.Initialisers)
		{
			code.Write($"self.{EscapeIdentifier(initialiser.Name ?? string.Empty)} = ");

			if (initialiser.Value is not null)
			{
				GenerateInternal(initialiser.Value, code);
			}
			else
			{
				code.Write("None");
			}

			code.WriteLine();
		}
	}

	/// <summary>
	/// Spells the name a method is written under.
	/// </summary>
	/// <param name="method">The declaration being emitted.</param>
	/// <returns>The name as Python writes it.</returns>
	/// <remarks>
	/// A constructor and a destructor have fixed names in Python rather than the type's, so whatever
	/// the declaration is called is ignored for those two.
	/// </remarks>
	private static bool IsReceiverDeclared(FunctionDeclaration method) =>
		method.Kind is FunctionKind.Operator or FunctionKind.ConversionOperator && (method.IsStatic || method.IsFriend);

	/// <summary>
	/// Names the special method Python calls for an operator or a conversion.
	/// </summary>
	/// <param name="method">The declaration.</param>
	/// <returns>The dunder name, or null for anything else and for an operator Python cannot overload.</returns>
	/// <remarks>
	/// Python spells an overloaded operator as a method with a reserved name, so <c>v + w</c> calls
	/// <c>v.__add__(w)</c> (#303). Unary <c>-</c> and binary <c>-</c> share a symbol and are told apart
	/// by how many operands the declaration takes besides its receiver. <c>/</c> is
	/// <c>__truediv__</c>, because a call site on anything but two integers writes <c>/</c>. A
	/// conversion is named for the kind of value it gives: Python calls <c>__int__</c>,
	/// <c>__float__</c>, <c>__bool__</c> and <c>__str__</c> from <c>int()</c>, <c>float()</c>,
	/// <c>bool()</c> and <c>str()</c>. <c>=</c>, <c>&amp;&amp;</c>, <c>||</c> and a conversion to any
	/// other type have no special method, and stay a note.
	/// </remarks>
	private static string? SpecialMethodName(FunctionDeclaration method)
	{
		if (method.Kind == FunctionKind.ConversionOperator)
		{
			return method.ReturnType is { IsArray: false, Indirection: TypeIndirection.None, TypeArguments.Count: 0 } target
				? PythonTypeName(target) switch
				{
					"int" => "__int__",
					"float" => "__float__",
					"bool" => "__bool__",
					"str" => "__str__",
					_ => null,
				}
				: null;
		}

		if (method.Kind != FunctionKind.Operator)
		{
			return null;
		}

		int operands = method.Parameters.Count - (IsReceiverDeclared(method) ? 1 : 0);
		return operands switch
		{
			0 => method.Name switch
			{
				"-" => "__neg__",
				"+" => "__pos__",
				"~" => "__invert__",
				_ => null,
			},
			1 => method.Name switch
			{
				"+" => "__add__",
				"-" => "__sub__",
				"*" => "__mul__",
				"/" => "__truediv__",
				"%" => "__mod__",
				"==" => "__eq__",
				"!=" => "__ne__",
				"<" => "__lt__",
				"<=" => "__le__",
				">" => "__gt__",
				">=" => "__ge__",
				"&" => "__and__",
				"|" => "__or__",
				"^" => "__xor__",
				"<<" => "__lshift__",
				">>" => "__rshift__",
				_ => null,
			},
			_ => null,
		};
	}

	private string SpellMethodName(FunctionDeclaration method) => method.Kind switch
	{
		FunctionKind.Constructor => "__init__",
		FunctionKind.Destructor => "__del__",
		_ => EscapeIdentifier(method.Name ?? "unnamed_method"),
	};

	/// <inheritdoc/>
	/// <remarks>
	/// The function is emitted with the <c>__main__</c> guard that runs it, which is how a Python
	/// file is both a script and an importable module. Arguments and the exit code go through
	/// <c>sys</c>, so the import it needs is emitted with it — the entry point is the top of a file,
	/// which is the one place a generator can put an import without knowing what else the document
	/// holds.
	/// </remarks>
	protected override void GenerateEntryPoint(EntryPoint entryPoint, CodeBlocker code)
	{
		Ensure.NotNull(entryPoint);
		Ensure.NotNull(code);

		bool needsSys = entryPoint.AcceptsArguments || entryPoint.ReturnsExitCode;
		if (needsSys)
		{
			code.WriteLine("import sys");
			code.WriteLine();
			code.WriteLine();
		}

		code.Write("def main(");

		if (entryPoint.AcceptsArguments)
		{
			code.Write("args");
		}

		code.WriteLine("):");

		// Python's body is delimited by indentation alone, so there is no brace scope to open.
		using (IDisposable types = OpenStaticTypeScope(entryPoint))
		using (IndentScope body = new(code))
		{
			WriteGlobalDeclarations(entryPoint.Body, [], code);
			if (entryPoint.Body.Count == 0)
			{
				code.WriteLine("pass");
			}
			else
			{
				// EndStatement writes nothing for Python, so the line break is this loop's to write.
				foreach (AstNode statement in entryPoint.Body)
				{
					GenerateInternal(statement, code);
					code.WriteLine();
				}
			}
		}

		// PEP 8 puts two blank lines between a top-level definition and what follows it.
		code.WriteLine();
		code.WriteLine();
		code.WriteLine("if __name__ == \"__main__\":");

		using IndentScope guard = new(code);
		string call = entryPoint.AcceptsArguments ? "main(sys.argv[1:])" : "main()";
		code.WriteLine(entryPoint.ReturnsExitCode ? $"sys.exit({call})" : call);
	}

	/// <inheritdoc/>
	protected override void GenerateParameter(Parameter parameter, CodeBlocker code, int position)
	{
		Ensure.NotNull(parameter);
		Ensure.NotNull(code);

		code.Write(EscapeIdentifier(parameter.Name ?? $"param{position}"));

		// Type hints are optional in Python, so they are emitted only when the AST carries one.
		if (parameter.Type is not null)
		{
			code.Write($": {PythonTypeFromGenericType(parameter.Type)}");
		}

		AppendDefaultValue(parameter, code);
	}

	/// <summary>
	/// Spells a type in Python.
	/// </summary>
	/// <param name="type">The type to spell.</param>
	/// <returns>The Python source for it.</returns>
	/// <remarks>
	/// Python parameterises a type with brackets rather than angle brackets, which is only spellable
	/// now that the arguments are a list rather than part of a name. Read-only-ness and indirection
	/// have no spelling in Python at all, so neither is emitted.
	/// </remarks>
	private static string PythonTypeFromGenericType(TypeReference type)
	{
		string name = PythonTypeName(type);

		string spelled = type.TypeArguments.Count == 0
			? name
			: $"{name}[{string.Join(", ", type.TypeArguments.Select(PythonTypeFromGenericType))}]";

		// Python spells an array as a list of the element type, since the bracketed form after a
		// name is a subscript rather than a declarator here.
		return type.IsArray ? $"list[{spelled}]" : spelled;
	}

	/// <summary>
	/// Maps a type's name to the Python spelling of it.
	/// </summary>
	/// <param name="type">The type whose name to map.</param>
	/// <returns>The name Python knows it by.</returns>
	private static string PythonTypeName(TypeReference type) => type.Name.ToLowerInvariant() switch
	{
		"int" or "long" or "short" or "ushort" or "uint" or "ulong" or "byte" or "sbyte" => "int",
		"string" or "char" => "str",
		"bool" => "bool",
		"float" or "double" or "decimal" => "float",
		"object" => "object",
		"void" => "None",
		_ => type.Name
	};

	/// <summary>
	/// Spells a base of a class, quoting any argument that names the class being declared.
	/// </summary>
	/// <param name="type">The base to spell.</param>
	/// <param name="declaring">The name of the class the base list belongs to.</param>
	/// <returns>The Python source for it.</returns>
	/// <remarks>
	/// A base list is an expression and Python evaluates it as the <c>class</c> statement is run, so a
	/// base naming the class being declared is a name that does not exist yet: the self-type idiom —
	/// <c>IVector0&lt;TSelf, T&gt;</c>, the interface that hands a method the implementing type — makes
	/// the module raise <c>NameError</c> on import rather than misbehave later. Nothing about the
	/// declaration is wrong; Python is the one target that reads a base eagerly.
	/// <para>
	/// A quoted argument is the language's own answer, and the one <c>typing</c> consumers write for
	/// exactly this case: <c>typing</c> takes a string as a forward reference and resolves it when
	/// something asks, by which time the class exists. <c>from __future__ import annotations</c> is
	/// the other half of the idea and does not reach here — it defers *annotations*, and a base is an
	/// expression.
	/// </para>
	/// <para>
	/// Only the arguments are quoted, never the base itself. A class may inherit from a subscripted
	/// generic holding a forward reference and may not inherit from a string, and quoting is at the
	/// outermost argument alone for the same reason: one quoted argument carries every name inside it,
	/// and a second pair of quotes within the first would end the string rather than nest.
	/// </para>
	/// </remarks>
	private static string PythonBaseFromGenericType(TypeReference type, string? declaring)
	{
		if (declaring is null || type.TypeArguments.Count == 0 || !NamesType(type.TypeArguments, declaring))
		{
			return PythonTypeFromGenericType(type);
		}

		IEnumerable<string> arguments = type.TypeArguments.Select(argument =>
			NamesType(argument, declaring)
				? $"\"{PythonTypeFromGenericType(argument)}\""
				: PythonTypeFromGenericType(argument));

		string spelled = $"{PythonTypeName(type)}[{string.Join(", ", arguments)}]";

		return type.IsArray ? $"list[{spelled}]" : spelled;
	}

	/// <summary>
	/// Asks whether a type names another anywhere in it.
	/// </summary>
	/// <param name="type">The type to look through.</param>
	/// <param name="name">The name being looked for.</param>
	/// <returns>True when the name is the type's own or any of its arguments'.</returns>
	/// <remarks>
	/// Through the arguments rather than at the top alone, because a base is as readily written over a
	/// type holding the class — <c>IVector0&lt;Wrapper&lt;Length&lt;T&gt;&gt;, T&gt;</c> — as over the
	/// class itself, and Python evaluates all of it at once either way.
	/// </remarks>
	private static bool NamesType(TypeReference type, string name) =>
		string.Equals(type.Name, name, StringComparison.Ordinal) || NamesType(type.TypeArguments, name);

	/// <summary>
	/// Asks whether any of several types names another anywhere in it.
	/// </summary>
	/// <param name="types">The types to look through.</param>
	/// <param name="name">The name being looked for.</param>
	/// <returns>True when any of them names it.</returns>
	private static bool NamesType(IEnumerable<TypeReference> types, string name) =>
		types.Any(type => NamesType(type, name));

	/// <inheritdoc/>
	/// <remarks>
	/// A constant is emitted as an ordinary assignment: Python has no constant declaration, and the
	/// upper-case naming that stands in for one is a convention about the identifier rather than
	/// something the declaration can say.
	/// </remarks>
	protected override void GenerateVariableDeclaration(VariableDeclaration varDecl, CodeBlocker code)
	{
		Ensure.NotNull(varDecl);
		Ensure.NotNull(code);
		RegisterStaticType(varDecl);

		code.Write(EscapeIdentifier(varDecl.Name));

		if (varDecl.InitialValue != null)
		{
			code.Write(" = ");
			GenerateInternal(varDecl.InitialValue, code);
		}
		else
		{
			// Python requires initialization, so use None for uninitialized variables
			code.Write(" = None");
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The AST means integer <see cref="BinaryOperator.Divide"/> and <see cref="BinaryOperator.Modulo"/>
	/// the way the C family does: the quotient truncates toward zero and the remainder takes the sign
	/// of the dividend, so <c>-7 / 2</c> is <c>-3</c> and <c>-7 % 2</c> is <c>-1</c>. Python's <c>/</c>
	/// is true division and gives <c>-3.5</c>, a float, and its <c>//</c> and <c>%</c> floor, giving
	/// <c>-4</c> and <c>1</c>. So when both operands are known to be integers the quotient is truncated,
	/// and the remainder is what is left once the truncated quotient is taken away.
	/// <para>
	/// The quotient is truncated in integer arithmetic only: <c>a // b</c> when the operands have the
	/// same sign, where flooring and truncating agree, and <c>-(-a // b)</c> when they differ. Going
	/// through <c>/</c> and <c>int()</c> instead would be exact for an <c>int</c> and not for a
	/// <c>long</c>, because <c>/</c> gives a float, which rounds any quotient above 2^53 before it is
	/// truncated. <c>math.fmod</c> is no better, being a float function too.
	/// </para>
	/// <para>
	/// Both forms name each operand more than once. An operand that is a literal or a variable reads
	/// the same every time; anything else is bound once, as the parameters of a lambda called where it
	/// stands, so a call is not made twice.
	/// </para>
	/// </remarks>
	protected override void GenerateBinary(BinaryExpression binary, CodeBlocker code)
	{
		Ensure.NotNull(binary);
		Ensure.NotNull(code);

		if (TryWriteConvertedJoin(binary, code, (operand, _) =>
		{
			code.Write("str(");
			GenerateInternal(operand, code);
			code.Write(")");
		}))
		{
			return;
		}

		if (binary.Operator == BinaryOperator.Divide && NeedsDivisionGuard(binary.Left, binary.Right))
		{
			WriteFloatingDivision(binary.Left, binary.Right, code);
			return;
		}

		if (binary.Operator == BinaryOperator.LeftShift && IntegerWidthOf(StaticType(binary.Left)) is IntegerWidth width)
		{
			WriteWrapped(width, code, () => base.GenerateBinary(binary, code));
			return;
		}

		if (WrappedArithmeticWidth(binary) is IntegerWidth arithmeticWidth)
		{
			WriteWrapped(arithmeticWidth, code, () => base.GenerateBinary(binary, code));
			return;
		}

		if (binary.Operator is not (BinaryOperator.Divide or BinaryOperator.Modulo) || !IsIntegerArithmetic(binary))
		{
			base.GenerateBinary(binary, code);
			return;
		}

		bool divide = binary.Operator == BinaryOperator.Divide;
		WriteReadingTwice(binary.Left, binary.Right, code, (left, right) => WriteTruncated(code, divide, left, right));
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <c>x /= y</c> and <c>x %= y</c> are Python's true division and floored remainder, the same as
	/// the binary operators, so on integers they give <c>2.5</c> for <c>5 /= 2</c> and <c>1</c> for
	/// <c>-7 %= 2</c> where the C family gives <c>2</c> and <c>-1</c>. When both sides are known to be
	/// integers the assignment is written out as <c>x = x / y</c>, whose quotient or remainder
	/// <see cref="GenerateBinary"/> truncates. <c>x &lt;&lt;= n</c> on a fixed-width integer is written
	/// out the same way, so the result is wrapped to the width (#351), and so are <c>+=</c>, <c>-=</c>
	/// and <c>*=</c> on an unsigned or 8- or 16-bit integer (#479). Every other compound assignment,
	/// and one on operands the AST does not know to be integers, is left as it is.
	/// </remarks>
	protected override void GenerateAssignmentStatement(AssignmentStatement assignment, CodeBlocker code)
	{
		Ensure.NotNull(assignment);
		Ensure.NotNull(code);

		BinaryOperator? op = assignment.Operator switch
		{
			AssignmentOperator.DivideAssign => BinaryOperator.Divide,
			AssignmentOperator.ModuloAssign => BinaryOperator.Modulo,
			AssignmentOperator.LeftShiftAssign => BinaryOperator.LeftShift,
			AssignmentOperator.AddAssign => BinaryOperator.Add,
			AssignmentOperator.SubtractAssign => BinaryOperator.Subtract,
			AssignmentOperator.MultiplyAssign => BinaryOperator.Multiply,
			_ => null,
		};

		BinaryExpression? binary = op is null ? null : new(assignment.Target, op.Value, assignment.Value);
		if (binary is { Operator: BinaryOperator.Divide } && NeedsDivisionGuard(binary.Left, binary.Right))
		{
			GenerateInternal(assignment.Target, code);
			code.Write(" = ");
			WriteFloatingDivision(binary.Left, binary.Right, code);
			EndStatement(code);
			return;
		}

		bool writtenOut = binary is not null && binary.Operator switch
		{
			BinaryOperator.LeftShift => IntegerWidthOf(StaticType(binary.Left)) is not null,
			BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply => WrappedArithmeticWidth(binary) is not null,
			_ => IsIntegerArithmetic(binary),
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

	/// <summary>
	/// Writes the C family's truncating quotient or remainder of two integers in integer arithmetic.
	/// </summary>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="divide">True for the quotient, false for the remainder.</param>
	/// <param name="left">Writes the dividend, which is read more than once.</param>
	/// <param name="right">Writes the divisor, which is read more than once.</param>
	private static void WriteTruncated(CodeBlocker code, bool divide, Action left, Action right)
	{
		if (!divide)
		{
			code.Write("(");
			left();
			code.Write(" - ");
			right();
			code.Write(" * ");
		}

		code.Write("(");
		left();
		code.Write(" // ");
		right();
		code.Write(" if (");
		left();
		code.Write(" < 0) == (");
		right();
		code.Write(" < 0) else -(-");
		left();
		code.Write(" // ");
		right();
		code.Write("))");

		if (!divide)
		{
			code.Write(")");
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Python's integers are unbounded, so <c>~</c> or <c>-</c> on an unsigned integer gives a
	/// negative number where the C family gives a large positive one (#351, #373, #479). The result is masked
	/// back to the operand's width. On a signed integer both already match two's complement and are
	/// left as they are.
	/// </remarks>
	protected override void GenerateUnary(UnaryExpression unary, CodeBlocker code)
	{
		Ensure.NotNull(unary);
		Ensure.NotNull(code);

		if (unary.Operator is UnaryOperator.BitwiseNot or UnaryOperator.Negate
			&& IntegerWidthOf(StaticType(unary.Operand)) is IntegerWidth width
			&& IsUnsigned(width))
		{
			WriteWrapped(width, code, () => base.GenerateUnary(unary, code));
			return;
		}

		base.GenerateUnary(unary, code);
	}

	/// <summary>
	/// The fixed-width integer types whose overflow Python's unbounded integers do not reproduce.
	/// </summary>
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

		/// <summary><c>int</c>.</summary>
		Signed32,

		/// <summary><c>uint</c>.</summary>
		Unsigned32,

		/// <summary><c>long</c>.</summary>
		Signed64,

		/// <summary><c>ulong</c>.</summary>
		Unsigned64,
	}

	private static IntegerWidth? IntegerWidthOf(TypeReference? type) =>
		type is { IsArray: false, Indirection: TypeIndirection.None, TypeArguments.Count: 0 }
			? type.Name switch
			{
				"sbyte" => IntegerWidth.Signed8,
				"byte" => IntegerWidth.Unsigned8,
				"short" => IntegerWidth.Signed16,
				"ushort" => IntegerWidth.Unsigned16,
				"int" => IntegerWidth.Signed32,
				"uint" => IntegerWidth.Unsigned32,
				"long" => IntegerWidth.Signed64,
				"ulong" => IntegerWidth.Unsigned64,
				_ => null,
			}
			: null;

	private static bool IsUnsigned(IntegerWidth width) =>
		width is IntegerWidth.Unsigned8 or IntegerWidth.Unsigned16 or IntegerWidth.Unsigned32 or IntegerWidth.Unsigned64;

	private static int BitsOf(IntegerWidth width) => width switch
	{
		IntegerWidth.Signed8 or IntegerWidth.Unsigned8 => 8,
		IntegerWidth.Signed16 or IntegerWidth.Unsigned16 => 16,
		IntegerWidth.Signed32 or IntegerWidth.Unsigned32 => 32,
		_ => 64,
	};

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
	/// to its type, so both are wrapped here (#479). Signed <c>int</c> and <c>long</c> overflow is
	/// undefined behaviour in C and C++, so there is no single answer to reproduce and they are left
	/// as Python computes them.
	/// </remarks>
	private IntegerWidth? WrappedArithmeticWidth(BinaryExpression binary) =>
		binary.Operator is BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply
			&& IntegerWidthOf(StaticType(binary)) is IntegerWidth width
			&& (IsUnsigned(width) || BitsOf(width) < 32)
			? width
			: null;

	/// <summary>
	/// Writes a value wrapped to a fixed width, the way the C family's arithmetic wraps it.
	/// </summary>
	/// <param name="width">The width to wrap to.</param>
	/// <param name="code">The writer to emit into.</param>
	/// <param name="value">Writes the unbounded value, which is read once.</param>
	/// <remarks>
	/// An unsigned value is masked to its width. A signed one is offset by half the range, masked, and
	/// offset back, which keeps the low bits and reads the top one as the sign.
	/// </remarks>
	private static void WriteWrapped(IntegerWidth width, CodeBlocker code, Action value)
	{
		int bits = BitsOf(width);
		string mask = "0x" + new string('F', bits / 4);
		if (IsUnsigned(width))
		{
			code.Write("(");
			value();
			code.Write($" & {mask})");
			return;
		}

		string half = "0x8" + new string('0', (bits / 4) - 1);
		code.Write("(((");
		value();
		code.Write($" + {half}) & {mask}) - {half})");
	}

	private static bool IsReadTwiceSafely(Expression operand) =>
		operand is VariableReference
			or LiteralExpression<int>
			or LiteralExpression<long>
			or LiteralExpression<float>
			or LiteralExpression<double>;

	/// <summary>
	/// Maps a binary operator to its Python spelling.
	/// </summary>
	/// <param name="op">The operator to map.</param>
	/// <returns>The operator's source spelling.</returns>
	/// <remarks>Only the logical operators differ from the C-family set: Python spells them as words.</remarks>
	protected override string GetOperatorSpelling(BinaryOperator op) => op switch
	{
		BinaryOperator.LogicalAnd => "and",
		BinaryOperator.LogicalOr => "or",
		_ => GetBinaryOperator(op)
	};

	/// <summary>
	/// Maps a unary operator to its Python spelling.
	/// </summary>
	/// <param name="op">The operator to map.</param>
	/// <returns>The operator's source spelling.</returns>
	/// <remarks>
	/// Only logical negation differs from the C-family set: Python spells it as a word. The emitter
	/// supplies the separating space, so this returns the bare keyword.
	/// </remarks>
	protected override string GetUnaryOperatorSpelling(UnaryOperator op) => op switch
	{
		UnaryOperator.LogicalNot => "not",
		_ => GetUnaryOperator(op)
	};
}
