namespace Folio.Scripting.Native;

internal abstract record JavaScriptExpression;
internal sealed record JavaScriptLiteralExpression(string Text, JavaScriptTokenKind Kind) : JavaScriptExpression
{
    private object? _cachedValue;
    private bool _hasCached;

    internal object? CachedValue => _hasCached ? _cachedValue : ComputeValue();

    private object? ComputeValue()
    {
        _cachedValue = Kind switch
        {
            JavaScriptTokenKind.String => Text,
            JavaScriptTokenKind.Number => ParseNumber(Text),
            _ => Text switch { "true" => true, "false" => false, _ => null }
        };
        _hasCached = true;
        return _cachedValue;
    }

    private static object ParseNumber(string rawText)
    {
        var text = rawText.Replace("_", string.Empty, StringComparison.Ordinal);
        if (text.EndsWith('n')) return System.Numerics.BigInteger.Parse(text[..^1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture);
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return Convert.ToDouble(Convert.ToInt64(text[2..], 16), System.Globalization.CultureInfo.InvariantCulture);
        if (text.StartsWith("0b", StringComparison.OrdinalIgnoreCase)) return Convert.ToDouble(Convert.ToInt64(text[2..], 2), System.Globalization.CultureInfo.InvariantCulture);
        if (text.StartsWith("0o", StringComparison.OrdinalIgnoreCase)) return Convert.ToDouble(Convert.ToInt64(text[2..], 8), System.Globalization.CultureInfo.InvariantCulture);
        return double.Parse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
    }
}
internal sealed record JavaScriptTemplateExpression(string Text) : JavaScriptExpression;
// The argument list of a tagged template call, tag`a${x}b`: the call passes (strings, ...substitutions).
internal sealed record JavaScriptTaggedTemplateArguments(string Text) : JavaScriptExpression;
internal sealed record JavaScriptRegexExpression(string Text) : JavaScriptExpression;
internal sealed record JavaScriptIdentifierExpression(string Name) : JavaScriptExpression;
internal sealed record JavaScriptAwaitExpression(JavaScriptExpression Operand) : JavaScriptExpression;
internal sealed record JavaScriptYieldExpression(JavaScriptExpression? Expression, bool Delegate = false) : JavaScriptExpression;
internal sealed record JavaScriptUnaryExpression(string Operator, JavaScriptExpression Operand) : JavaScriptExpression;
internal sealed record JavaScriptUpdateExpression(string Operator, JavaScriptExpression Operand, bool Prefix) : JavaScriptExpression;
internal enum JavaScriptBinaryOp : byte
{
    Other,
    Comma,
    LogicalAndAssign, LogicalOrAssign, NullishAssign,
    Assign, AddAssign, SubAssign, MulAssign, DivAssign, ModAssign,
    AndAssign, OrAssign, XorAssign, ShlAssign, ShrAssign, UshrAssign,
    LogicalAnd, LogicalOr, Nullish,
    InstanceOf, In,
    Add, Sub, Mul, Div, Mod,
    LessThan, GreaterThan, LessEqual, GreaterEqual,
    Equal, StrictEqual, NotEqual, StrictNotEqual,
    Power, ShiftLeft, ShiftRight, UnsignedShiftRight,
    BitwiseAnd, BitwiseOr, BitwiseXor
}

internal sealed record JavaScriptBinaryExpression(string Operator, JavaScriptExpression Left, JavaScriptExpression Right) : JavaScriptExpression
{
    internal JavaScriptBinaryOp Op { get; } = Classify(Operator);

    private static JavaScriptBinaryOp Classify(string op) => op switch
    {
        "," => JavaScriptBinaryOp.Comma,
        "&&=" => JavaScriptBinaryOp.LogicalAndAssign,
        "||=" => JavaScriptBinaryOp.LogicalOrAssign,
        "??=" => JavaScriptBinaryOp.NullishAssign,
        "=" => JavaScriptBinaryOp.Assign,
        "+=" => JavaScriptBinaryOp.AddAssign,
        "-=" => JavaScriptBinaryOp.SubAssign,
        "*=" => JavaScriptBinaryOp.MulAssign,
        "/=" => JavaScriptBinaryOp.DivAssign,
        "%=" => JavaScriptBinaryOp.ModAssign,
        "&=" => JavaScriptBinaryOp.AndAssign,
        "|=" => JavaScriptBinaryOp.OrAssign,
        "^=" => JavaScriptBinaryOp.XorAssign,
        "<<=" => JavaScriptBinaryOp.ShlAssign,
        ">>=" => JavaScriptBinaryOp.ShrAssign,
        ">>>=" => JavaScriptBinaryOp.UshrAssign,
        "&&" => JavaScriptBinaryOp.LogicalAnd,
        "||" => JavaScriptBinaryOp.LogicalOr,
        "??" => JavaScriptBinaryOp.Nullish,
        "instanceof" => JavaScriptBinaryOp.InstanceOf,
        "in" => JavaScriptBinaryOp.In,
        "+" => JavaScriptBinaryOp.Add,
        "-" => JavaScriptBinaryOp.Sub,
        "*" => JavaScriptBinaryOp.Mul,
        "/" => JavaScriptBinaryOp.Div,
        "%" => JavaScriptBinaryOp.Mod,
        "<" => JavaScriptBinaryOp.LessThan,
        ">" => JavaScriptBinaryOp.GreaterThan,
        "<=" => JavaScriptBinaryOp.LessEqual,
        ">=" => JavaScriptBinaryOp.GreaterEqual,
        "==" => JavaScriptBinaryOp.Equal,
        "===" => JavaScriptBinaryOp.StrictEqual,
        "!=" => JavaScriptBinaryOp.NotEqual,
        "!==" => JavaScriptBinaryOp.StrictNotEqual,
        "**" => JavaScriptBinaryOp.Power,
        "<<" => JavaScriptBinaryOp.ShiftLeft,
        ">>" => JavaScriptBinaryOp.ShiftRight,
        ">>>" => JavaScriptBinaryOp.UnsignedShiftRight,
        "&" => JavaScriptBinaryOp.BitwiseAnd,
        "|" => JavaScriptBinaryOp.BitwiseOr,
        "^" => JavaScriptBinaryOp.BitwiseXor,
        _ => JavaScriptBinaryOp.Other,
    };
}
internal sealed record JavaScriptConditionalExpression(JavaScriptExpression Condition, JavaScriptExpression WhenTrue, JavaScriptExpression WhenFalse) : JavaScriptExpression;
internal sealed record JavaScriptMemberExpression(JavaScriptExpression Target, string Name, bool Optional = false) : JavaScriptExpression;
internal sealed record JavaScriptCallExpression(JavaScriptExpression Callee, IReadOnlyList<JavaScriptExpression> Arguments) : JavaScriptExpression;
internal sealed record JavaScriptArrayExpression(IReadOnlyList<JavaScriptExpression> Elements) : JavaScriptExpression;
internal sealed record JavaScriptSpreadExpression(JavaScriptExpression Operand) : JavaScriptExpression;
internal sealed record JavaScriptIndexExpression(JavaScriptExpression Target, JavaScriptExpression Index) : JavaScriptExpression;
internal sealed record JavaScriptObjectExpression(IReadOnlyList<(string Name, JavaScriptExpression Value)> Properties) : JavaScriptExpression;
internal sealed record JavaScriptComputedPropertyExpression(JavaScriptExpression Key, JavaScriptExpression Value) : JavaScriptExpression;
internal sealed record JavaScriptObjectAccessorExpression(JavaScriptExpression Key, JavaScriptFunctionExpression Function, bool IsSetter) : JavaScriptExpression;
internal sealed record JavaScriptFunctionExpression(IReadOnlyList<string> Parameters, IReadOnlyList<JavaScriptStatement> Body,
    IReadOnlyList<JavaScriptExpression?>? DefaultValues = null, bool IsGenerator = false, string? Name = null, bool IsAsync = false, bool IsArrow = false,
    IReadOnlyDictionary<string, JavaScriptExpression>? BindingDefaults = null) : JavaScriptExpression
{
    private readonly DerivedValue<string[]> _hoisted = new();

    /// <summary>The names the body's `var` declarations hoist, computed on first call (they depend only on the syntax tree).</summary>
    internal string[]? HoistedNames { get => _hoisted.Value; set => _hoisted.Value = value; }
}

/// <summary>
/// A value derived from a node's syntax and cached on it. Every holder equals every other, so the cache never makes two nodes with
/// equal syntax unequal (a record's Equals and GetHashCode include its fields).
/// </summary>
internal sealed class DerivedValue<T> where T : class
{
    internal T? Value;
    public override bool Equals(object? other) => other is DerivedValue<T>;
    public override int GetHashCode() => 0;
}
internal sealed record JavaScriptClassMethod(string Name, bool Getter, bool Setter, bool Static, JavaScriptFunctionExpression Function, JavaScriptExpression? ComputedKey = null);
internal sealed record JavaScriptClassExpression(string? Name, string? Parent, IReadOnlyList<JavaScriptClassMethod> Methods) : JavaScriptExpression;

internal abstract record JavaScriptStatement;
internal sealed record JavaScriptExpressionStatement(JavaScriptExpression Expression) : JavaScriptStatement;
internal sealed record JavaScriptVariableStatement(string Name, JavaScriptExpression? Initializer, bool Lexical = false,
    IReadOnlyDictionary<string, JavaScriptExpression>? BindingDefaults = null) : JavaScriptStatement;
internal sealed record JavaScriptFunctionDeclarationStatement(string Name, JavaScriptFunctionExpression Function) : JavaScriptStatement;
internal sealed record JavaScriptClassDeclarationStatement(string Name, JavaScriptClassExpression Class) : JavaScriptStatement;
internal sealed record JavaScriptReturnStatement(JavaScriptExpression? Expression) : JavaScriptStatement;
internal sealed record JavaScriptYieldStatement(JavaScriptExpression? Expression, bool Delegate = false) : JavaScriptStatement;
internal sealed record JavaScriptBlockStatement(IReadOnlyList<JavaScriptStatement> Statements, bool CreatesScope = true) : JavaScriptStatement
{
    private readonly DerivedValue<object> _declares = new(); // null not yet known, else a boxed bool

    /// <summary>
    /// Whether running the block can bind a name in its own scope: a let/const/class/function declaration, a destructuring
    /// declaration, or a catch parameter, in the block or in a statement that runs in the block's scope. A block that cannot has
    /// no use for a scope of its own (it would stay empty), so the evaluator runs it in the enclosing one.
    /// </summary>
    internal bool DeclaresNames
    {
        get
        {
            return (bool)(_declares.Value ??= AnyDeclares(Statements));
        }
    }

    private static bool AnyDeclares(IReadOnlyList<JavaScriptStatement> statements)
    {
        for (var i = 0; i < statements.Count; i++)
            if (Declares(statements[i])) return true;
        return false;
    }

    private static bool LexicalInitializer(JavaScriptStatement? initializer) => initializer is JavaScriptVariableStatement { Lexical: true }
        or JavaScriptBlockStatement { CreatesScope: false, Statements: [JavaScriptVariableStatement { Lexical: true }, ..] };

    // Statements that run in the scope they are in (not in one of their own); a block that makes its own scope declares nothing outward.
    private static bool Declares(JavaScriptStatement? statement) => statement switch
    {
        null => false,
        JavaScriptVariableStatement variable => variable.Lexical || variable.Name.StartsWith('[') || variable.Name.StartsWith('{'),
        JavaScriptFunctionDeclarationStatement or JavaScriptClassDeclarationStatement => true,
        JavaScriptBlockStatement { CreatesScope: false } inline => AnyDeclares(inline.Statements),
        JavaScriptTryStatement guarded => guarded.CatchName is not null,
        JavaScriptLabeledStatement labeled => Declares(labeled.Body),
        JavaScriptIfStatement conditional => Declares(conditional.Then) || Declares(conditional.Else),
        JavaScriptWhileStatement loop => Declares(loop.Body),
        JavaScriptDoWhileStatement loop => Declares(loop.Body),
        // A lexical initializer runs in the loop's own scope (ExecuteLexicalFor), so it declares nothing outward.
        JavaScriptForStatement loop => (!LexicalInitializer(loop.Initializer) && Declares(loop.Initializer)) || Declares(loop.Body),
        JavaScriptForEachStatement each => Declares(each.Body),
        // The body runs in an evaluator that shares this scope's bindings, even when the body is a block with a scope of its own
        // (the evaluator runs that block's statements directly), so what the block declares lands here.
        JavaScriptWithStatement with => with.Body is JavaScriptBlockStatement body ? AnyDeclares(body.Statements) : Declares(with.Body),
        JavaScriptSwitchStatement selection => selection.Cases.Any(@case => AnyDeclares(@case.Statements)),
        _ => false,
    };
}
internal sealed record JavaScriptIfStatement(JavaScriptExpression Condition, JavaScriptStatement Then, JavaScriptStatement? Else) : JavaScriptStatement;
internal sealed record JavaScriptWhileStatement(JavaScriptExpression Condition, JavaScriptStatement Body, string? Label = null) : JavaScriptStatement;
internal sealed record JavaScriptDoWhileStatement(JavaScriptStatement Body, JavaScriptExpression Condition, string? Label = null) : JavaScriptStatement;
internal sealed record JavaScriptBreakStatement(string? Label = null) : JavaScriptStatement;
internal sealed record JavaScriptContinueStatement(string? Label = null) : JavaScriptStatement;
internal sealed record JavaScriptForStatement(JavaScriptStatement? Initializer, JavaScriptExpression? Condition, JavaScriptExpression? Update, JavaScriptStatement Body, string? Label = null) : JavaScriptStatement;
internal sealed record JavaScriptForEachStatement(string Name, JavaScriptExpression Iterable, JavaScriptStatement Body, bool Keys, string? Label = null, bool Lexical = false) : JavaScriptStatement;
internal sealed record JavaScriptLabeledStatement(string Label, JavaScriptStatement Body) : JavaScriptStatement;
internal sealed record JavaScriptWithStatement(JavaScriptExpression Scope, JavaScriptStatement Body) : JavaScriptStatement;
internal sealed record JavaScriptThrowStatement(JavaScriptExpression Expression) : JavaScriptStatement;
internal sealed record JavaScriptTryStatement(JavaScriptBlockStatement Body, string? CatchName, JavaScriptBlockStatement? CatchBody, JavaScriptBlockStatement? FinallyBody) : JavaScriptStatement;
internal sealed record JavaScriptSwitchCase(JavaScriptExpression? Test, IReadOnlyList<JavaScriptStatement> Statements);
internal sealed record JavaScriptSwitchStatement(JavaScriptExpression Expression, IReadOnlyList<JavaScriptSwitchCase> Cases) : JavaScriptStatement;
