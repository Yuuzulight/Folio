using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;
using System.Numerics;

namespace Folio.Scripting.Native;

/// <summary>Bounded evaluator for the expression AST; the full VM will replace this staged implementation.</summary>
internal sealed partial class JavaScriptEvaluator
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IList<object?>, Dictionary<string, object?>> ArrayProperties = new();

    internal static bool TryGetArrayProperty(IList<object?> array, string name, out object? value)
    {
        if (name == "length")
        {
            value = (double)array.Count;
            return true;
        }
        if (TryArrayIndex(name, out var index) && (uint)index < (uint)array.Count)
        {
            value = array[index];
            return true;
        }
        value = null;
        return ArrayProperties.TryGetValue(array, out var properties) && properties.TryGetValue(name, out value);
    }

    private static readonly ConditionalWeakTable<object, Dictionary<string, object?>> CallableProperties = new();

    internal static void SetCallableProperty(object callable, string name, object? value) => CallableProperties.GetOrCreateValue(callable)[name] = value;
    internal static bool TryGetCallableProperty(object callable, string name, out object? value)
    {
        if (CallableProperties.TryGetValue(callable, out var properties) && properties.TryGetValue(name, out value)) return true;
        value = null;
        return false;
    }
    // The target of a script function's delegate: a call through InvokeFunction supplies the receiver, a plain call has none.
    // (A table keyed by the delegate did this before, and cost a GC handle and a lock per function created.)
    private sealed class ReceiverBinding(Func<object?, IReadOnlyList<object?>, object?> invoke)
    {
        internal object? Invoke(object? receiver, IReadOnlyList<object?> args) => invoke(receiver, args);
        internal object? InvokeWithoutReceiver(IReadOnlyList<object?> args) => invoke(null, args);
    }
    private readonly IDictionary<string, object?> _bindings;
    private readonly IDictionary<string, object?>? _parentBindings;
    private IDictionary<string, object?>? _varBindings;
    private readonly JavaScriptEvaluator? _parentEvaluator;
    private readonly IReadOnlyList<IDictionary<string, object?>> _withScopes;
    private readonly int _maxSteps;
    private readonly bool _preserveUndefined;
    private readonly Func<bool>? _deadlineExceeded;
    private readonly List<object?>? _yieldValues;
    private int _steps;

    internal JavaScriptEvaluator(IDictionary<string, object?>? bindings = null, int maxSteps = 100_000, IDictionary<string, object?>? parentBindings = null, JavaScriptEvaluator? parentEvaluator = null, bool preserveUndefined = false, IReadOnlyList<IDictionary<string, object?>>? withScopes = null, Func<bool>? deadlineExceeded = null, List<object?>? yieldValues = null)
    {
        _bindings = bindings ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        _parentBindings = parentBindings;
        _parentEvaluator = parentEvaluator;
        _preserveUndefined = preserveUndefined;
        _withScopes = withScopes ?? Array.Empty<IDictionary<string, object?>>();
        _deadlineExceeded = deadlineExceeded ?? parentEvaluator?._deadlineExceeded;
        _yieldValues = yieldValues;
        if (maxSteps <= 0) throw new ArgumentOutOfRangeException(nameof(maxSteps));
        _maxSteps = maxSteps;
    }

    internal object? Evaluate(JavaScriptExpression expression)
    {
        NativeExecutionBudget.EnsureStack();
        ThrowIfExpired();
        if (++_steps > _maxSteps) throw new InvalidOperationException("The script exceeded its evaluation step limit.");
        return expression switch
        {
            JavaScriptLiteralExpression literal => Literal(literal),
            JavaScriptTemplateExpression template => Template(template.Text),
            JavaScriptTaggedTemplateArguments tagged => Template(tagged.Text),
            JavaScriptRegexExpression regex => RegexValue.Create(regex.Text),
            JavaScriptIdentifierExpression identifier => Lookup(identifier.Name),
            JavaScriptAwaitExpression awaited => UnwrapAwait(Evaluate(awaited.Operand)),
            JavaScriptYieldExpression yielded => EvaluateYield(yielded),
            JavaScriptUnaryExpression unary => Unary(unary),
            JavaScriptUpdateExpression update => Update(update),
            JavaScriptBinaryExpression binary => Binary(binary),
            JavaScriptConditionalExpression conditional => Truth(Evaluate(conditional.Condition)) ? Evaluate(conditional.WhenTrue) : Evaluate(conditional.WhenFalse),
            JavaScriptMemberExpression member => Member(member),
            JavaScriptCallExpression call => Call(call),
            JavaScriptArrayExpression array => EvaluateArray(array),
            JavaScriptSpreadExpression spread => Evaluate(spread.Operand),
            JavaScriptIndexExpression index => Index(index),
            JavaScriptObjectExpression objectExpression => Object(objectExpression),
            JavaScriptFunctionExpression function => Function(function),
            JavaScriptClassExpression @class => Class(@class),
            _ => throw new InvalidDataException("Unknown JavaScript expression node."),
        };
    }

    private static object? UnwrapAwait(object? value)
    {
        var unwrapped = NativeJavaScriptEngine.UnwrapAwait(value);
        return unwrapped is NativeJavaScriptEngine.RejectedPromiseValue rejected
            ? throw new JavaScriptThrownException(rejected.Value)
            : unwrapped;
    }

    private sealed record TemplatePart(string? Literal, IReadOnlyList<JavaScriptStatement>? Statements);
    private static readonly BoundedScriptCache<string, TemplatePart[]> TemplatePartsCache = new(256, 128 * 1024);

    private static TemplatePart[] ParseTemplateParts(string text)
    {
        var list = new List<TemplatePart>();
        for (var offset = 0; offset < text.Length;)
        {
            var marker = text.IndexOf("${", offset, StringComparison.Ordinal);
            if (marker < 0) { list.Add(new TemplatePart(text[offset..], null)); break; }
            if (marker > offset) list.Add(new TemplatePart(text[offset..marker], null));
            var depth = 1;
            var end = marker + 2;
            while (end < text.Length && depth > 0)
            {
                if (text[end] == '{') depth++;
                else if (text[end] == '}') depth--;
                end++;
            }
            if (depth != 0) { list.Add(new TemplatePart(text[marker..], null)); break; }
            var exprText = text[(marker + 2)..(end - 1)];
            var parsed = new JavaScriptParser(exprText).ParseProgram();
            list.Add(new TemplatePart(null, parsed));
            offset = end;
        }
        return list.ToArray();
    }

    private object Template(string text)
    {
        var parts = TemplatePartsCache.GetOrAdd(text, text.Length, ParseTemplateParts);
        if (parts.Length == 1 && parts[0].Literal is { } singleLit)
            return singleLit;
        var result = new System.Text.StringBuilder();
        foreach (var part in parts)
        {
            if (part.Literal is { } lit) result.Append(lit);
            else if (part.Statements is { } statements) result.Append(StringValue(Execute(statements)));
        }
        return result.ToString();
    }

    // tag`M${x},${y}` calls tag(["M", ",", ""], x, y); the strings array carries `raw` (the lexer has already decoded
    // escapes, so raw matches the cooked strings).
    private object?[] TaggedTemplateArguments(string text)
    {
        var parts = TemplatePartsCache.GetOrAdd(text, text.Length, ParseTemplateParts);
        var strings = new List<object?>();
        var substitutions = new List<object?>();
        var literal = string.Empty;
        foreach (var part in parts)
        {
            if (part.Literal is { } lit) literal += lit;
            else if (part.Statements is { } statements)
            {
                strings.Add(literal);
                literal = string.Empty;
                substitutions.Add(Execute(statements));
            }
        }
        strings.Add(literal);
        SetArrayProperty(strings, "raw", strings.ToList());
        return [strings, .. substitutions];
    }

    private object? EvaluateArray(JavaScriptArrayExpression array)
    {
        var result = new List<object?>();
        foreach (var element in array.Elements)
        {
            if (element is not JavaScriptSpreadExpression spread)
            {
                result.Add(Evaluate(element));
                continue;
            }

            var value = NativeJavaScriptEngine.Backing(Evaluate(spread.Operand));
            if (value is NativeJavaScriptEngine.NativeSet set) result.AddRange(set.Values());
            else if (value is NativeJavaScriptEngine.NativeMap map) result.AddRange(map.Entries());
            else if (value is string text) result.AddRange(text.EnumerateRunes().Select(rune => (object?)rune.ToString()));
            else if (value is IEnumerable<object?> sequence) result.AddRange(sequence);
            else if (value is NativeJavaScriptEngine.INativeHostObject host
                && host.TryGetValue("length", out var length))
            {
                for (var index = 0; index < Math.Max(0, (int)Number(length)); index++)
                    if (host.TryGetIndex(index, out var item)) result.Add(item);
            }
        }
        return result;
    }

    internal object? Execute(IReadOnlyList<JavaScriptStatement> statements)
    {
        HoistVariables(statements);
        var result = ExecuteCore(statements);
        return TakeReturn(out var returned) ? returned : result;
    }

    internal object? ExecuteFunctionBody(IReadOnlyList<JavaScriptStatement> statements, string[]? hoisted = null)
    {
        if (hoisted is null) HoistVariables(statements);
        else foreach (var name in hoisted) _bindings.TryAdd(name, UndefinedValue.Instance);
        ExecuteCore(statements);
        return TakeReturn(out var returned) ? returned : UndefinedOrNull();
    }

    // return, break and continue are completions (ECMA-262 §6.2.4) kept on the evaluator, not exceptions: a .NET
    // throw per return cost a callback-heavy page a fifth of its load. A statement that completes abruptly sets one;
    // statement lists stop there, loops, switch and labels take the ones that are theirs, and a function body (or a
    // program) turns a return into its value.
    private enum CompletionKind : byte { Normal, Return, Break, Continue }

    private CompletionKind _completion;
    private string? _completionLabel;
    private object? _completionValue;

    private bool Abrupt => _completion != CompletionKind.Normal;

    private void Complete(CompletionKind kind, string? label = null, object? value = null) =>
        (_completion, _completionLabel, _completionValue) = (kind, label, value);

    private void ClearCompletion() => Complete(CompletionKind.Normal);

    // A child scope's abrupt completion belongs to the statement that made the scope.
    private void TakeCompletion(JavaScriptEvaluator scope)
    {
        if (ReferenceEquals(scope, this) || !scope.Abrupt) return;
        (_completion, _completionLabel, _completionValue) = (scope._completion, scope._completionLabel, scope._completionValue);
        scope.ClearCompletion();
    }

    // The end of a function body or program: a return gives its value; a break or continue with no loop to take it
    // leaves as it did before, as the signal exception.
    private bool TakeReturn(out object? value)
    {
        var (kind, label) = (_completion, _completionLabel);
        value = _completionValue;
        ClearCompletion();
        return kind switch
        {
            CompletionKind.Return => true,
            CompletionKind.Break => throw new BreakSignal(label),
            CompletionKind.Continue => throw new ContinueSignal(label),
            _ => false,
        };
    }

    // After a loop body: true when the loop goes on (a continue for it is taken), false when it ends (a break for it
    // is taken; any other abrupt completion stays for an enclosing statement).
    private bool ContinueLoop(string? loopLabel)
    {
        if (_completion == CompletionKind.Continue && (_completionLabel is null || _completionLabel == loopLabel))
            ClearCompletion();
        if (_completion == CompletionKind.Break && (_completionLabel is null || _completionLabel == loopLabel))
        {
            ClearCompletion();
            return false;
        }
        return !Abrupt;
    }

    private void HoistVariables(IReadOnlyList<JavaScriptStatement> statements)
    {
        foreach (var name in CollectHoistedNames(statements)) _bindings.TryAdd(name, UndefinedValue.Instance);
    }

    // The names `var` declarations (and non-lexical for-each bindings, catch parameters) in a statement list hoist to the
    // enclosing function, in source order. Depends only on the syntax tree, so a function caches it.
    internal static string[] CollectHoistedNames(IReadOnlyList<JavaScriptStatement> statements)
    {
        var names = new List<string>();
        CollectHoisted(statements, names);
        return names.Count == 0 ? Array.Empty<string>() : names.ToArray();
    }

    private static void CollectHoisted(IReadOnlyList<JavaScriptStatement> statements, List<string> names)
    {
        NativeExecutionBudget.EnsureStack();
        for (var i = 0; i < statements.Count; i++) CollectHoisted(statements[i], names);
    }

    private static void CollectHoisted(JavaScriptStatement statement, List<string> names)
    {
        switch (statement)
        {
            case JavaScriptVariableStatement variable when !variable.Lexical:
                CollectHoistedBinding(variable.Name, names);
                break;
            case JavaScriptBlockStatement block:
                CollectHoisted(block.Statements, names);
                break;
            case JavaScriptIfStatement conditional:
                CollectHoistedNested(conditional.Then, names);
                if (conditional.Else is { } alternative) CollectHoistedNested(alternative, names);
                break;
            case JavaScriptWhileStatement loop:
                CollectHoistedNested(loop.Body, names);
                break;
            case JavaScriptDoWhileStatement loop:
                CollectHoistedNested(loop.Body, names);
                break;
            case JavaScriptForStatement loop:
                if (loop.Initializer is { } initializer) CollectHoistedNested(initializer, names);
                CollectHoistedNested(loop.Body, names);
                break;
            case JavaScriptForEachStatement each:
                if (!each.Lexical) CollectHoistedBinding(each.Name, names);
                CollectHoistedNested(each.Body, names);
                break;
            case JavaScriptLabeledStatement labeled:
                CollectHoistedNested(labeled.Body, names);
                break;
            case JavaScriptWithStatement with:
                CollectHoistedNested(with.Body, names);
                break;
            case JavaScriptTryStatement guarded:
                CollectHoisted(guarded.Body.Statements, names);
                if (guarded.CatchName is { } catchName) CollectHoistedBinding(catchName, names);
                if (guarded.CatchBody is { } catchBody) CollectHoisted(catchBody.Statements, names);
                if (guarded.FinallyBody is { } finallyBody) CollectHoisted(finallyBody.Statements, names);
                break;
            case JavaScriptSwitchStatement selection:
                foreach (var @case in selection.Cases) CollectHoisted(@case.Statements, names);
                break;
        }
    }

    // A single nested statement is walked as a one-statement list was before (including the stack check).
    private static void CollectHoistedNested(JavaScriptStatement statement, List<string> names)
    {
        NativeExecutionBudget.EnsureStack();
        CollectHoisted(statement, names);
    }

    private static void CollectHoistedBinding(string name, List<string> names)
    {
        if (name.StartsWith("[", StringComparison.Ordinal) && name.EndsWith("]", StringComparison.Ordinal))
        {
            foreach (var item in SplitBindingItems(name[1..^1], keepEmpty: true))
                if (!item.StartsWith("...", StringComparison.Ordinal)) CollectHoistedBinding(item.Trim(), names);
            return;
        }
        if (name.StartsWith("{", StringComparison.Ordinal) && name.EndsWith("}", StringComparison.Ordinal))
        {
            foreach (var item in SplitBindingItems(name[1..^1]))
            {
                var parts = item.Split(':', 2);
                var binding = (parts.Length == 2 ? parts[1] : parts[0]).Trim();
                if (!binding.StartsWith("...", StringComparison.Ordinal)) CollectHoistedBinding(binding, names);
            }
            return;
        }
        if (name.Length != 0) names.Add(name);
    }

    private JavaScriptEvaluator CreateLexicalScope(IDictionary<string, object?>? bindings = null) =>
        new(bindings ?? new Dictionary<string, object?>(StringComparer.Ordinal), Math.Max(1, _maxSteps - _steps),
            _bindings, this, _preserveUndefined, _withScopes, _deadlineExceeded, _yieldValues)
        { _varBindings = _varBindings ?? _bindings };

    private void ExecuteLexicalFor(JavaScriptForStatement loop, ref object? lastResult)
    {
        var scope = CreateLexicalScope();
        try
        {
            scope.ExecuteStatement(loop.Initializer!, ref lastResult);
            while (loop.Condition is null || Truth(scope.Evaluate(loop.Condition)))
            {
                scope.ThrowIfExpired();
                if (++scope._steps > scope._maxSteps) throw new InvalidOperationException("The script exceeded its evaluation step limit.");
                scope.ExecuteStatement(loop.Body, ref lastResult);
                if (!scope.ContinueLoop(loop.Label))
                {
                    TakeCompletion(scope);
                    break;
                }
                // The update belongs to the next iteration's environment. A
                // closure from the completed body must retain its old value.
                var bindings = new Dictionary<string, object?>(scope._bindings, StringComparer.Ordinal);
                _steps += scope._steps;
                scope._steps = 0;
                scope = CreateLexicalScope(bindings);
                if (loop.Update is not null) scope.Evaluate(loop.Update);
            }
        }
        finally { _steps += scope._steps; }
    }

    private object? ExecuteCore(IReadOnlyList<JavaScriptStatement> statements)
    {
        NativeExecutionBudget.EnsureStack();
        ThrowIfExpired();
        for (var i = 0; i < statements.Count; i++)
        {
            if (statements[i] is JavaScriptFunctionDeclarationStatement declaration)
                _bindings[declaration.Name] = Evaluate(declaration.Function);
        }
        object? lastResult = UndefinedValue.Instance;
        for (var i = 0; i < statements.Count && !Abrupt; i++)
        {
            ExecuteStatement(statements[i], ref lastResult);
        }
        return lastResult is UndefinedValue ? UndefinedOrNull() : lastResult;
    }

    private void ExecuteStatement(JavaScriptStatement statement, ref object? lastResult)
    {
        ThrowIfExpired();
        if (++_steps > _maxSteps) throw new InvalidOperationException("The script exceeded its evaluation step limit.");
        switch (statement)
        {
            case JavaScriptExpressionStatement expression: lastResult = Evaluate(expression.Expression); break;
            case JavaScriptVariableStatement variable:
            {
                var declarationBindings = variable.Lexical ? _bindings : _varBindings ?? _bindings;
                // `var x;` only declares: it must not reset a value the (hoisted) binding already holds, as in minified
                // `if (!(n = re.exec(s))) throw ...; var n; return n[1];`.
                if (!variable.Lexical && variable.Initializer is null && variable.BindingDefaults is null
                    && !variable.Name.StartsWith('[') && !variable.Name.StartsWith('{'))
                {
                    if (!declarationBindings.ContainsKey(variable.Name)) declarationBindings[variable.Name] = UndefinedOrNull();
                    break;
                }
                var value = variable.Initializer is null ? UndefinedOrNull() : Evaluate(variable.Initializer);
                if (variable.BindingDefaults is { } bindingDefaults)
                {
                    BindParameter(declarationBindings, variable.Name, value, bindingDefaults);
                    break;
                }
                if (variable.Name.StartsWith("[", StringComparison.Ordinal) && variable.Name.EndsWith("]", StringComparison.Ordinal))
                {
                    var names = SplitBindingItems(variable.Name[1..^1], keepEmpty: true);
                    for (var index = 0; index < names.Length; index++)
                    {
                        if (string.IsNullOrEmpty(names[index])) continue;
                        if (names[index].StartsWith("...", StringComparison.Ordinal))
                        {
                            var rest = value is IReadOnlyList<object?> readOnly
                                ? readOnly.Skip(index).ToList()
                                : new List<object?>();
                            declarationBindings[names[index][3..]] = rest;
                            break;
                        }
                        var item = value is IList<object?> list && index < list.Count ? list[index] : value is IReadOnlyList<object?> values && index < values.Count ? values[index] : UndefinedValue.Instance;
                        if (names[index].StartsWith("[", StringComparison.Ordinal) || names[index].StartsWith("{", StringComparison.Ordinal)) BindPattern(names[index], item);
                        else declarationBindings[names[index]] = item;
                    }
                }
                else if (variable.Name.StartsWith("{", StringComparison.Ordinal) && variable.Name.EndsWith("}", StringComparison.Ordinal))
                {
                    var entries = SplitBindingItems(variable.Name[1..^1]);
                    var excluded = entries.Where(entry => !entry.StartsWith("...", StringComparison.Ordinal))
                        .Select(entry => entry.Split(':', 2)[0].Trim()).ToHashSet(StringComparer.Ordinal);
                    foreach (var entry in entries)
                    {
                        if (entry.StartsWith("...", StringComparison.Ordinal))
                        {
                            var rest = new Dictionary<string, object?>(StringComparer.Ordinal);
                            if (value is IReadOnlyDictionary<string, object?> map)
                                foreach (var pair in map)
                                    if (!excluded.Contains(pair.Key)) rest[pair.Key] = pair.Value;
                            declarationBindings[entry[3..].Trim()] = rest;
                            continue;
                        }
                        var parts = entry.Split(':', 2);
                        var property = parts[0];
                        var local = parts.Length == 2 ? parts[1] : property;
                        var propertyValue = MemberValue(value, property);
                        var targetValue = propertyValue is UndefinedValue ? UndefinedValue.Instance : propertyValue;
                        if (local.StartsWith("[", StringComparison.Ordinal) || local.StartsWith("{", StringComparison.Ordinal)) BindPattern(local, targetValue);
                        else declarationBindings[local] = targetValue;
                    }
                }
                else declarationBindings[variable.Name] = value;
                break;
            }
            case JavaScriptFunctionDeclarationStatement function: _bindings[function.Name] = Evaluate(function.Function); break;
            case JavaScriptClassDeclarationStatement @class: _bindings[@class.Name] = Evaluate(@class.Class); break;
            case JavaScriptBlockStatement block:
            {
                if (!block.CreatesScope || !block.DeclaresNames)
                {
                    lastResult = ExecuteCore(block.Statements);
                    break;
                }
                var scope = CreateLexicalScope();
                try { lastResult = scope.ExecuteCore(block.Statements); }
                finally { _steps += scope._steps; }
                TakeCompletion(scope);
                break;
            }
            case JavaScriptWithStatement with:
            {
                var scope = Evaluate(with.Scope);
                IDictionary<string, object?>? properties = scope switch
                {
                    IDictionary<string, object?> map => map,
                    IReadOnlyDictionary<string, object?> readOnly => readOnly.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                    _ => null,
                };
                if (properties is null)
                    throw new InvalidDataException("The with scope must be an object.");
                var scoped = new JavaScriptEvaluator(_bindings, Math.Max(1, _maxSteps - _steps), _parentBindings, _parentEvaluator, _preserveUndefined, [.. _withScopes, properties], _deadlineExceeded);
                var scopedResult = with.Body is JavaScriptBlockStatement scopedBlock
                    ? scoped.ExecuteCore(scopedBlock.Statements)
                    : scoped.ExecuteStatementWithResult(with.Body);
                _steps += scoped._steps;
                TakeCompletion(scoped);
                break;
            }
            case JavaScriptIfStatement conditional:
                if (Truth(Evaluate(conditional.Condition))) ExecuteStatement(conditional.Then, ref lastResult);
                else if (conditional.Else is { } alternative) ExecuteStatement(alternative, ref lastResult);
                break;
            case JavaScriptWhileStatement loop:
                while (Truth(Evaluate(loop.Condition)))
                {
                    ThrowIfExpired();
                    if (++_steps > _maxSteps) throw new InvalidOperationException("The script exceeded its evaluation step limit.");
                    ExecuteStatement(loop.Body, ref lastResult);
                    if (!ContinueLoop(loop.Label)) break;
                }
                break;
            case JavaScriptDoWhileStatement loop:
                do
                {
                    ThrowIfExpired();
                    if (++_steps > _maxSteps) throw new InvalidOperationException("The script exceeded its evaluation step limit.");
                    ExecuteStatement(loop.Body, ref lastResult);
                    if (!ContinueLoop(loop.Label)) break;
                }
                while (Truth(Evaluate(loop.Condition)));
                break;
            case JavaScriptBreakStatement breakStatement: Complete(CompletionKind.Break, breakStatement.Label); break;
            case JavaScriptContinueStatement continueStatement: Complete(CompletionKind.Continue, continueStatement.Label); break;
            case JavaScriptForStatement loop:
                if (loop.Initializer is JavaScriptVariableStatement { Lexical: true }
                    or JavaScriptBlockStatement { CreatesScope: false, Statements: [JavaScriptVariableStatement { Lexical: true }, ..] })
                {
                    ExecuteLexicalFor(loop, ref lastResult);
                    break;
                }
                if (loop.Initializer is not null) ExecuteStatement(loop.Initializer, ref lastResult);
                while (loop.Condition is null || Truth(Evaluate(loop.Condition)))
                {
                    ThrowIfExpired();
                    if (++_steps > _maxSteps) throw new InvalidOperationException("The script exceeded its evaluation step limit.");
                    ExecuteStatement(loop.Body, ref lastResult);
                    if (!ContinueLoop(loop.Label)) break;
                    if (loop.Update is not null) Evaluate(loop.Update);
                }
                break;
            case JavaScriptForEachStatement each:
                ExecuteForEach(each, ref lastResult);
                break;
            case JavaScriptLabeledStatement labeled:
                ExecuteStatement(labeled.Body, ref lastResult);
                if (_completion == CompletionKind.Break && _completionLabel == labeled.Label) ClearCompletion();
                break;
            case JavaScriptThrowStatement thrown: throw new JavaScriptThrownException(Evaluate(thrown.Expression));
            case JavaScriptTryStatement guarded:
                object? tryResult = UndefinedValue.Instance;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo? pending = null;
                try
                {
                    try { tryResult = ExecuteStatementWithResult(guarded.Body); }
                    catch (Exception error) when (guarded.CatchBody is not null && error is JavaScriptThrownException or WebIdlException)
                    {
                        var thrown = error as JavaScriptThrownException ?? (JavaScriptThrownException)ConvertHostException((WebIdlException)error);
                        if (guarded.CatchName is not null) _bindings[guarded.CatchName] = thrown.Value;
                        tryResult = ExecuteStatementWithResult(guarded.CatchBody);
                    }
                }
                catch (Exception error) when (guarded.FinallyBody is not null)
                {
                    pending = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);
                }
                if (guarded.FinallyBody is not null)
                {
                    // The finally block runs whole whatever completed the try, a throw included. An abrupt completion
                    // of its own (a return, break or continue) replaces that one, the throw too; otherwise it stands.
                    var (kind, label, value) = (_completion, _completionLabel, _completionValue);
                    ClearCompletion();
                    ExecuteStatementWithResult(guarded.FinallyBody);
                    if (Abrupt) pending = null;
                    else Complete(kind, label, value);
                }
                pending?.Throw();
                lastResult = tryResult;
                break;
            case JavaScriptSwitchStatement selection:
                var switchValue = Evaluate(selection.Expression);
                var activeCase = false;
                foreach (var @case in selection.Cases)
                {
                    if (!activeCase && (@case.Test is null || Equals(switchValue, Evaluate(@case.Test)))) activeCase = true;
                    if (activeCase)
                    {
                        for (var i = 0; i < @case.Statements.Count && !Abrupt; i++)
                            ExecuteStatement(@case.Statements[i], ref lastResult);
                    }
                    if (Abrupt) break;
                }
                if (_completion == CompletionKind.Break && _completionLabel is null) ClearCompletion();
                break;
            case JavaScriptReturnStatement returned:
                Complete(CompletionKind.Return, value: returned.Expression is null ? UndefinedOrNull() : Evaluate(returned.Expression));
                break;
            case JavaScriptYieldStatement yielded:
                if (_yieldValues is null) throw new InvalidDataException("yield is only valid inside a generator.");
                AddYield(yielded.Expression is null ? UndefinedOrNull() : Evaluate(yielded.Expression), yielded.Delegate);
                break;
            default: throw new InvalidDataException("Unknown JavaScript statement node.");
        }
    }

    // Its own method so the lambda over `host` below does not make every ExecuteStatement call allocate a closure.
    private void ExecuteForEach(JavaScriptForEachStatement each, ref object? lastResult)
    {
        var source = Evaluate(each.Iterable);
        // for-of over a Map or Set (or an instance of a subclass of one) walks its entries or values.
        if (!each.Keys)
            source = NativeJavaScriptEngine.Backing(source) switch
            {
                NativeJavaScriptEngine.NativeMap map => map.Entries(),
                NativeJavaScriptEngine.NativeSet set => set.Values(),
                _ => source,
            };
        var items = each.Keys && source is IReadOnlyDictionary<string, object?> dictionary
            ? dictionary.Keys.Cast<object?>().ToList()
            : source is NativeJavaScriptEngine.NativeArrayIterator iterator ? (IEnumerable<object?>)iterator
            : source is IReadOnlyList<object?> array ? (each.Keys ? Enumerable.Range(0, array.Count).Cast<object?>().ToList() : array.ToList())
            : source is NativeJavaScriptEngine.INativeHostObject host && host.TryGetValue("length", out var hostLength)
                ? Enumerable.Range(0, Math.Max(0, (int)Number(hostLength)))
                    .Select(index => host.TryGetIndex(index, out var value) ? value : UndefinedOrNull()).ToList()
                : new List<object?>();
        {
            foreach (var item in items)
            {
                ThrowIfExpired();
                if (++_steps > _maxSteps) throw new InvalidOperationException("The script exceeded its evaluation step limit.");
                var iteration = new JavaScriptEvaluator(new Dictionary<string, object?>(StringComparer.Ordinal), Math.Max(1, _maxSteps - _steps), _bindings, this, _preserveUndefined, _withScopes, _deadlineExceeded)
                    { _varBindings = _varBindings ?? _bindings };
                var iterationBindings = each.Lexical ? iteration._bindings : _varBindings ?? _bindings;
                if (each.Name.StartsWith("[", StringComparison.Ordinal) && each.Name.EndsWith("]", StringComparison.Ordinal))
                {
                    var names = each.Name[1..^1].Split(',', StringSplitOptions.None);
                    var values = item as IReadOnlyList<object?>;
                    for (var index = 0; index < names.Length; index++) if (!string.IsNullOrEmpty(names[index])) iterationBindings[names[index]] = values is not null && index < values.Count ? values[index] : null;
                }
                else iterationBindings[each.Name] = item;
                try { iteration.ExecuteStatement(each.Body, ref lastResult); }
                finally { if (!ReferenceEquals(iteration, this)) _steps += iteration._steps; }
                TakeCompletion(iteration);
                if (!ContinueLoop(each.Label)) break;
            }
        }
    }

    private object? ExecuteStatementWithResult(JavaScriptStatement statement)
    {
        object? result = UndefinedValue.Instance;
        ExecuteStatement(statement, ref result);
        return result is UndefinedValue ? UndefinedOrNull() : result;
    }

    private object? EvaluateYield(JavaScriptYieldExpression yielded)
    {
        var value = yielded.Expression is null ? UndefinedOrNull() : Evaluate(yielded.Expression);
        if (_yieldValues is null) throw new InvalidDataException("yield is only valid inside a generator.");
        AddYield(value, yielded.Delegate);
        return value;
    }

    private void AddYield(object? value, bool delegated)
    {
        if (_yieldValues is null) throw new InvalidDataException("yield is only valid inside a generator.");
        if (delegated && value is IEnumerable<object?> sequence) _yieldValues.AddRange(sequence);
        else _yieldValues.Add(value);
    }

    private object? Literal(JavaScriptLiteralExpression literal)
    {
        if (literal.Kind == JavaScriptTokenKind.String) return literal.Text;
        if (literal.CachedValue is not null) return literal.CachedValue;
        if (literal.Kind == JavaScriptTokenKind.Number)
        {
            var textNum = literal.Text.Replace("_", string.Empty, StringComparison.Ordinal);
            if (textNum.EndsWith('n'))
            {
                textNum = textNum[..^1];
                return System.Numerics.BigInteger.Parse(textNum, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture);
            }
            if (textNum.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return Convert.ToDouble(Convert.ToInt64(textNum[2..], 16), System.Globalization.CultureInfo.InvariantCulture);
            if (textNum.StartsWith("0b", StringComparison.OrdinalIgnoreCase)) return Convert.ToDouble(Convert.ToInt64(textNum[2..], 2), System.Globalization.CultureInfo.InvariantCulture);
            if (textNum.StartsWith("0o", StringComparison.OrdinalIgnoreCase)) return Convert.ToDouble(Convert.ToInt64(textNum[2..], 8), System.Globalization.CultureInfo.InvariantCulture);
            return double.Parse(textNum, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
        }
        return literal.Text switch { "true" => true, "false" => false, "undefined" => UndefinedOrNull(), _ => null };
    }

    private object? Unary(JavaScriptUnaryExpression unary)
    {
        if (unary.Operator == "typeof")
        {
            var typeValue = Evaluate(unary.Operand);
            return typeValue switch
            {
                null or UndefinedValue => "undefined",
                bool => "boolean",
                string => "string",
                BigInteger => "bigint",
                double or float or int or long or decimal => "number",
                Func<IReadOnlyList<object?>, object?> or NativeJavaScriptEngine.INativeCallable => "function",
                _ => "object",
            };
        }
        if (unary.Operator == "void") { Evaluate(unary.Operand); return UndefinedOrNull(); }
        if (unary.Operator == "new")
        {
            if (unary.Operand is JavaScriptCallExpression constructorCall) return Construct(constructorCall);
            return Construct(new JavaScriptCallExpression(unary.Operand, []));
        }
        if (unary.Operator == "delete") return Delete(unary.Operand);
        var value = Evaluate(unary.Operand);
        if (value is System.Numerics.BigInteger bigInteger && unary.Operator is "+" or "-")
            return unary.Operator == "-" ? -bigInteger : bigInteger;
        if (value is double d)
        {
            return unary.Operator switch
            {
                "!" => Box(d == 0 || double.IsNaN(d)),
                "+" => d,
                "-" => -d,
                "~" => (double)~ToInt32(d),
                _ => throw new NotSupportedException($"Unsupported unary operator '{unary.Operator}'."),
            };
        }
        return unary.Operator switch
        {
            "!" => Box(!Truth(value)),
            "+" => Number(value),
            "-" => -Number(value),
            "~" => (double)~ToInt32(Number(value)),
            _ => throw new NotSupportedException($"Unsupported unary operator '{unary.Operator}'."),
        };
    }

    private object Delete(JavaScriptExpression operand)
    {
        switch (operand)
        {
            case JavaScriptMemberExpression member when Evaluate(member.Target) is NativeJavaScriptEngine.INativeHostObject host:
                return host.TryDeleteValue(member.Name);
            case JavaScriptMemberExpression member when Evaluate(member.Target) is IDictionary<string, object?> properties:
                return properties.Remove(member.Name);
            case JavaScriptIndexExpression index when Evaluate(index.Target) is IList<object?> values:
                var position = (int)Number(Evaluate(index.Index));
                if (position < 0 || position >= values.Count) return true;
                values[position] = null;
                return true;
            default:
                Evaluate(operand);
                return true;
        }
    }

    private object? Construct(JavaScriptCallExpression call)
    {
        // `new Ctor(args).member` is parsed as a member call whose target is the
        // constructor call. Construct the target first, then apply the member
        // access; treating the whole member expression as the constructor makes
        // the evaluator reject otherwise valid Web APIs such as `new URL(...).href`.
        if (call.Callee is JavaScriptMemberExpression member && member.Target is JavaScriptCallExpression targetCall)
        {
            var receiver = Construct(targetCall);
            var property = MemberValue(receiver, member.Name);
            // The parser represents both `new Ctor().value` and
            // `new Ctor().method()` as this shape. Invoke callable members so
            // the latter keeps JavaScript's construction/member precedence;
            // ordinary properties (such as URL.href) are returned directly.
            return property is Func<IReadOnlyList<object?>, object?> or NativeJavaScriptEngine.INativeCallable or NativeJavaScriptEngine.NativeReceiverFunction
                ? InvokeWithReceiver(property!, receiver, call.Arguments.Select(Evaluate).ToList())
                : property;
        }
        if (call.Callee is JavaScriptMemberExpression memberChain
            && memberChain.Target is JavaScriptMemberExpression nestedMember
            && nestedMember.Target is JavaScriptCallExpression chainedConstructor)
        {
            var receiver = Construct(chainedConstructor);
            var intermediate = MemberValue(receiver, nestedMember.Name);
            var property = MemberValue(intermediate, memberChain.Name);
            return property is Func<IReadOnlyList<object?>, object?> or NativeJavaScriptEngine.INativeCallable or NativeJavaScriptEngine.NativeReceiverFunction
                ? InvokeWithReceiver(property!, intermediate, call.Arguments.Select(Evaluate).ToList())
                : property;
        }
        var constructor = call.Callee is JavaScriptIdentifierExpression identifier ? Lookup(identifier.Name) : Evaluate(call.Callee);
        var arguments = call.Arguments.Select(Evaluate).ToList();
        var instance = new Dictionary<string, object?>(7, StringComparer.Ordinal) { ["__constructor"] = constructor };
        if (TryGetPrototype(constructor, out var prototype))
            instance["__proto__"] = prototype;
        object? result = constructor switch
        {
            NativeJavaScriptEngine.NativeReceiverFunction receiverFunction => InvokeWithReceiver(receiverFunction, instance, arguments),
            NativeJavaScriptEngine.INativeCallable callable => InvokeWithReceiver(callable, instance, arguments),
            Func<IReadOnlyList<object?>, object?> function => InvokeWithReceiver(function, instance, arguments),
            _ => throw new NotSupportedException($"Constructor is not callable (callee: {call.Callee})."),
        };
        return result is null or UndefinedValue ? instance : result;
    }

    private static bool TryGetPrototype(object? constructor, out IReadOnlyDictionary<string, object?> prototype)
    {
        if (constructor is NativeJavaScriptEngine.INativeCallable callable && callable.TryGetProperty("prototype", out var nativePrototype) && nativePrototype is IReadOnlyDictionary<string, object?> nativeProperties)
        {
            prototype = nativeProperties;
            return true;
        }
        if (constructor is Func<IReadOnlyList<object?>, object?> function && CallableProperties.TryGetValue(function, out var properties) && properties.TryGetValue("prototype", out var functionPrototype) && functionPrototype is IReadOnlyDictionary<string, object?> functionProperties)
        {
            prototype = functionProperties;
            return true;
        }
        prototype = null!;
        return false;
    }

    private object? Update(JavaScriptUpdateExpression update)
    {
        if (update.Operand is JavaScriptIdentifierExpression identifier)
        {
            if (_withScopes.Count == 0 && _bindings.TryGetValue(identifier.Name, out var existing) && existing is double d)
            {
                var nextVal = update.Operator == "++" ? d + 1 : d - 1;
                _bindings[identifier.Name] = nextVal;
                return update.Prefix ? nextVal : d;
            }
            var oldValue = Evaluate(identifier);
            var next = (oldValue is double num ? num : Number(oldValue)) + (update.Operator == "++" ? 1 : -1);
            Assign(identifier.Name, next);
            return update.Prefix ? next : oldValue;
        }
        var complexOld = Evaluate(update.Operand);
        var complexNext = (complexOld is double cd ? cd : Number(complexOld)) + (update.Operator == "++" ? 1 : -1);
        AssignValue(update.Operand, complexNext);
        return update.Prefix ? complexNext : complexOld;
    }

    // One boxed true and one boxed false: a comparison used to allocate a new box for every result.
    private static readonly object True = true, False = false;
    private static object Box(bool value) => value ? True : False;

    private object? Binary(JavaScriptBinaryExpression binary)
    {
        switch (binary.Op)
        {
            case JavaScriptBinaryOp.Comma:
                Evaluate(binary.Left);
                return Evaluate(binary.Right);
            case JavaScriptBinaryOp.LogicalAndAssign:
            case JavaScriptBinaryOp.LogicalOrAssign:
            case JavaScriptBinaryOp.NullishAssign:
            {
                var current = Evaluate(binary.Left);
                var takeRight = binary.Op switch
                {
                    JavaScriptBinaryOp.LogicalAndAssign => Truth(current),
                    JavaScriptBinaryOp.LogicalOrAssign => !Truth(current),
                    _ => current is null or UndefinedValue,
                };
                if (!takeRight) return current;
                var assigned = Evaluate(binary.Right);
                AssignValue(binary.Left, assigned);
                return assigned;
            }
            case JavaScriptBinaryOp.Assign:
            case JavaScriptBinaryOp.AddAssign:
            case JavaScriptBinaryOp.SubAssign:
            case JavaScriptBinaryOp.MulAssign:
            case JavaScriptBinaryOp.DivAssign:
            case JavaScriptBinaryOp.ModAssign:
            case JavaScriptBinaryOp.AndAssign:
            case JavaScriptBinaryOp.OrAssign:
            case JavaScriptBinaryOp.XorAssign:
            case JavaScriptBinaryOp.ShlAssign:
            case JavaScriptBinaryOp.ShrAssign:
            case JavaScriptBinaryOp.UshrAssign:
            {
                var assigned = binary.Op == JavaScriptBinaryOp.Assign ? Evaluate(binary.Right) : ApplyCompound(binary.Operator, binary.Left, binary.Right);
                if (binary.Op == JavaScriptBinaryOp.Assign && binary.Left is JavaScriptObjectExpression pattern)
                    AssignObjectPattern(pattern, assigned);
                else
                    AssignValue(binary.Left, assigned);
                return assigned;
            }
            case JavaScriptBinaryOp.LogicalAnd:
            {
                var leftVal = Evaluate(binary.Left);
                return Truth(leftVal) ? Evaluate(binary.Right) : leftVal;
            }
            case JavaScriptBinaryOp.LogicalOr:
            {
                var leftVal = Evaluate(binary.Left);
                return Truth(leftVal) ? leftVal : Evaluate(binary.Right);
            }
            case JavaScriptBinaryOp.Nullish:
            {
                var leftVal = Evaluate(binary.Left);
                return leftVal is null or UndefinedValue ? Evaluate(binary.Right) : leftVal;
            }
            case JavaScriptBinaryOp.InstanceOf:
            {
                var leftVal = Evaluate(binary.Left);
                var constructor = Evaluate(binary.Right);
                return IsInstanceOf(leftVal, constructor) ||
                    binary.Right is JavaScriptIdentifierExpression identifier && IsInstanceOf(leftVal, identifier.Name);
            }
            case JavaScriptBinaryOp.In:
            {
                var leftVal = Evaluate(binary.Left);
                var rightVal = Evaluate(binary.Right);
                return ContainsProperty(leftVal, rightVal);
            }
        }

        var left = Evaluate(binary.Left);
        var right = Evaluate(binary.Right);
        if (left is double ld && right is double rd)
        {
            return binary.Op switch
            {
                JavaScriptBinaryOp.Add => ld + rd,
                JavaScriptBinaryOp.Sub => ld - rd,
                JavaScriptBinaryOp.Mul => ld * rd,
                JavaScriptBinaryOp.Div => ld / rd,
                JavaScriptBinaryOp.Mod => rd == 0 ? double.NaN : ld % rd,
                JavaScriptBinaryOp.LessThan => Box(ld < rd),
                JavaScriptBinaryOp.GreaterThan => Box(ld > rd),
                JavaScriptBinaryOp.LessEqual => Box(ld <= rd),
                JavaScriptBinaryOp.GreaterEqual => Box(ld >= rd),
                JavaScriptBinaryOp.Equal or JavaScriptBinaryOp.StrictEqual => Box(ld == rd),
                JavaScriptBinaryOp.NotEqual or JavaScriptBinaryOp.StrictNotEqual => Box(ld != rd),
                JavaScriptBinaryOp.Power => Math.Pow(ld, rd),
                JavaScriptBinaryOp.ShiftLeft => (double)(ToInt32(ld) << (ToInt32(rd) & 31)),
                JavaScriptBinaryOp.ShiftRight => (double)(ToInt32(ld) >> (ToInt32(rd) & 31)),
                JavaScriptBinaryOp.UnsignedShiftRight => (double)((uint)ToInt32(ld) >> (ToInt32(rd) & 31)),
                JavaScriptBinaryOp.BitwiseAnd => (double)(ToInt32(ld) & ToInt32(rd)),
                JavaScriptBinaryOp.BitwiseXor => (double)(ToInt32(ld) ^ ToInt32(rd)),
                JavaScriptBinaryOp.BitwiseOr => (double)(ToInt32(ld) | ToInt32(rd)),
                _ => throw new NotSupportedException($"Unsupported binary operator '{binary.Operator}'."),
            };
        }
        if (binary.Op is JavaScriptBinaryOp.LessThan or JavaScriptBinaryOp.GreaterThan or JavaScriptBinaryOp.LessEqual or JavaScriptBinaryOp.GreaterEqual)
        {
            // IsLessThan (7.2.13): two strings (after ToPrimitive with hint number) compare by UTF-16 code units.
            left = ToPrimitive(left, PrimitiveHint.Number);
            right = ToPrimitive(right, PrimitiveHint.Number);
            if (left is string leftText && right is string rightText)
            {
                var order = string.CompareOrdinal(leftText, rightText);
                return Box(binary.Op switch
                {
                    JavaScriptBinaryOp.LessThan => order < 0,
                    JavaScriptBinaryOp.GreaterThan => order > 0,
                    JavaScriptBinaryOp.LessEqual => order <= 0,
                    _ => order >= 0,
                });
            }
        }
        if (binary.Op == JavaScriptBinaryOp.Add && (!IsPrimitive(left) || !IsPrimitive(right)))
        {
            // The + operator converts objects with no hint (valueOf before toString) before choosing concatenation.
            left = ToPrimitive(left, PrimitiveHint.Default);
            right = ToPrimitive(right, PrimitiveHint.Default);
        }
        if (binary.Op == JavaScriptBinaryOp.Add && (left is string || right is string)) return StringValue(left) + StringValue(right);
        var l = Number(left); var r = Number(right);
        return binary.Op switch
        {
            JavaScriptBinaryOp.Add => l + r,
            JavaScriptBinaryOp.Sub => l - r,
            JavaScriptBinaryOp.Mul => l * r,
            JavaScriptBinaryOp.Power => Math.Pow(l, r),
            JavaScriptBinaryOp.Div => l / r,
            JavaScriptBinaryOp.Mod => r == 0 ? double.NaN : l % r,
            JavaScriptBinaryOp.LessThan => Box(l < r),
            JavaScriptBinaryOp.GreaterThan => Box(l > r),
            JavaScriptBinaryOp.LessEqual => Box(l <= r),
            JavaScriptBinaryOp.GreaterEqual => Box(l >= r),
            JavaScriptBinaryOp.Equal => Box(JavaScriptNullishEquals(left, right) ?? Equals(left, right)),
            JavaScriptBinaryOp.StrictEqual => Box(Equals(left, right)),
            JavaScriptBinaryOp.NotEqual => Box(!(JavaScriptNullishEquals(left, right) ?? Equals(left, right))),
            JavaScriptBinaryOp.StrictNotEqual => Box(!Equals(left, right)),
            JavaScriptBinaryOp.ShiftLeft => (double)(ToInt32(l) << (ToInt32(r) & 31)),
            JavaScriptBinaryOp.ShiftRight => (double)(ToInt32(l) >> (ToInt32(r) & 31)),
            JavaScriptBinaryOp.UnsignedShiftRight => (double)((uint)ToInt32(l) >> (ToInt32(r) & 31)),
            JavaScriptBinaryOp.BitwiseAnd => (double)(ToInt32(l) & ToInt32(r)),
            JavaScriptBinaryOp.BitwiseXor => (double)(ToInt32(l) ^ ToInt32(r)),
            JavaScriptBinaryOp.BitwiseOr => (double)(ToInt32(l) | ToInt32(r)),
            _ => throw new NotSupportedException($"Unsupported binary operator '{binary.Operator}'."),
        };
    }

    private void AssignObjectPattern(JavaScriptObjectExpression pattern, object? source)
    {
        if (source is null or UndefinedValue)
            throw WebIdlException.TypeError("Cannot destructure null or undefined.");
        var entries = pattern.Properties;
        var excluded = entries.Count > 0 && entries[^1].Name == "..." ? new HashSet<string>(StringComparer.Ordinal) : null;
        for (var i = 0; i < entries.Count; i++)
        {
            var (name, target) = entries[i];
            if (name == "...")
            {
                if (i != entries.Count - 1 || target is not (JavaScriptIdentifierExpression or JavaScriptMemberExpression or JavaScriptIndexExpression))
                    throw new InvalidDataException("The object rest assignment requires a final assignment target.");
                var rest = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (source is IReadOnlyDictionary<string, object?> own)
                    foreach (var key in own.Keys)
                        if (!excluded!.Contains(key) && key is not ("__proto__" or "__constructor"))
                            rest[key] = MemberValue(source, key);
                AssignValue(target, rest);
                return;
            }
            if (target is JavaScriptComputedPropertyExpression computed)
            {
                name = StringValue(Evaluate(computed.Key));
                target = computed.Value;
            }
            excluded?.Add(name);
            var value = MemberValue(source, name);
            if (target is JavaScriptBinaryExpression { Op: JavaScriptBinaryOp.Assign } initializer)
            {
                if (value is UndefinedValue) value = Evaluate(initializer.Right);
                target = initializer.Left;
            }
            if (target is JavaScriptObjectExpression nested)
                AssignObjectPattern(nested, value);
            else
                AssignValue(target, value);
        }
    }

    // `[a, b] = value`, `[a = 1, ...rest] = value`, `[x.y, [z]] = value` (minifiers emit swaps such as `[e, u] = [u, e]`).
    private void AssignArrayPattern(JavaScriptArrayExpression pattern, object? source)
    {
        var items = NativeJavaScriptEngine.Backing(source) switch
        {
            null or UndefinedValue => throw WebIdlException.TypeError("Cannot destructure null or undefined."),
            string text => text.EnumerateRunes().Select(rune => (object?)rune.ToString()).ToList(),
            NativeJavaScriptEngine.NativeSet set => set.Values(),
            NativeJavaScriptEngine.NativeMap map => map.Entries(),
            IEnumerable<object?> sequence => sequence.ToList(),
            _ => throw WebIdlException.TypeError("The value is not iterable."),
        };
        for (var i = 0; i < pattern.Elements.Count; i++)
        {
            var target = pattern.Elements[i];
            object? value;
            if (target is JavaScriptSpreadExpression rest)
            {
                if (i != pattern.Elements.Count - 1)
                    throw new InvalidDataException("The array rest assignment must be the last element.");
                value = items.Skip(i).ToList();
                target = rest.Operand;
            }
            else
            {
                value = i < items.Count ? items[i] : UndefinedValue.Instance;
                if (target is JavaScriptBinaryExpression { Op: JavaScriptBinaryOp.Assign } initializer)
                {
                    if (value is UndefinedValue) value = Evaluate(initializer.Right);
                    target = initializer.Left;
                }
            }
            if (target is JavaScriptObjectExpression nested) AssignObjectPattern(nested, value);
            else AssignValue(target, value);
        }
    }

    private void AssignValue(JavaScriptExpression target, object? assigned)
    {
        // The target is evaluated once (a chain of `when` guards used to evaluate it again for every case it did not match).
        switch (target)
        {
            case JavaScriptIdentifierExpression identifier:
                Assign(identifier.Name, assigned);
                return;
            case JavaScriptArrayExpression arrayPattern:
                AssignArrayPattern(arrayPattern, assigned);
                return;
            case JavaScriptMemberExpression member:
            {
                var owner = Evaluate(member.Target);
                switch (owner)
                {
                    case NativeJavaScriptEngine.INativeHostObject host:
                        if (!host.TrySetSetValue(member.Name, assigned) && !host.TrySetPrototypeValue(member.Name, assigned))
                            throw new InvalidDataException($"Host property '{member.Name}' is read-only.");
                        return;
                    case RegexValue regex when member.Name == "lastIndex":
                        regex.LastIndex = Math.Max(0, (int)Number(assigned));
                        return;
                    case IDictionary<string, object?> properties:
                        SetDictionaryProperty(properties, member.Name, assigned);
                        return;
                    case IList<object?> values:
                        SetArrayProperty(values, member.Name, assigned);
                        return;
                    case NativeJavaScriptEngine.NativeFunction function:
                        function.SetProperty(member.Name, assigned);
                        return;
                    case NativeJavaScriptEngine.NativeReceiverFunction receiverFunction:
                        receiverFunction.SetProperty(member.Name, assigned);
                        return;
                    case Func<IReadOnlyList<object?>, object?> callable:
                        CallableProperties.GetOrCreateValue(callable)[member.Name] = assigned;
                        return;
                }
                break;
            }
            case JavaScriptIndexExpression index:
            {
                var owner = Evaluate(index.Target);
                switch (owner)
                {
                    case IList<object?> values:
                        SetArrayProperty(values, StringValue(Evaluate(index.Index)), assigned);
                        return;
                    case IDictionary<string, object?> indexedProperties:
                        SetDictionaryProperty(indexedProperties, StringValue(Evaluate(index.Index)), assigned);
                        return;
                    case NativeJavaScriptEngine.INativeBuffer buffer:
                        var bufferPosition = (int)Number(Evaluate(index.Index));
                        if (!buffer.TrySetIndex(bufferPosition, assigned)) throw new IndexOutOfRangeException();
                        return;
                    case NativeJavaScriptEngine.INativeHostObject host:
                        if (!host.TrySetSetValue(StringValue(Evaluate(index.Index)), assigned))
                            throw new InvalidDataException("Host indexed property is read-only.");
                        return;
                    case NativeJavaScriptEngine.NativeFunction function:
                        function.SetProperty(StringValue(Evaluate(index.Index)), assigned);
                        return;
                    case NativeJavaScriptEngine.NativeReceiverFunction receiverFunction:
                        receiverFunction.SetProperty(StringValue(Evaluate(index.Index)), assigned);
                        return;
                    case Func<IReadOnlyList<object?>, object?> callable:
                        CallableProperties.GetOrCreateValue(callable)[StringValue(Evaluate(index.Index))] = assigned;
                        return;
                }
                break;
            }
        }
        throw new InvalidDataException($"Only lexical, object-property, and array-index assignment is supported (target: {target}).");
    }

    internal static void SetArrayProperty(IList<object?> array, string name, object? value)
    {
        if (name == "length")
        {
            var length = (int)Number(value);
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(value), "Invalid array length.");
            while (array.Count > length) array.RemoveAt(array.Count - 1);
            while (array.Count < length) array.Add(UndefinedValue.Instance);
        }
        else if (TryArrayIndex(name, out var index))
        {
            if (index < array.Count)
                array[index] = value;
            else
            {
                while (array.Count < index) array.Add(null);
                array.Add(value);
            }
        }
        else
        {
            ArrayProperties.GetOrCreateValue(array)[name] = value;
        }
    }

    private static bool TryArrayIndex(string name, out int index) =>
        int.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out index) &&
        (name.Length == 1 || name[0] != '0');

    private static void SetDictionaryProperty(IDictionary<string, object?> receiver, string name, object? assigned)
    {
        if (!receiver.TryGetValue(name, out var existing) &&
            receiver.TryGetValue("__proto__", out var parent) && parent is IReadOnlyDictionary<string, object?> prototype &&
            !prototype.TryGetValue(name, out existing) &&
            prototype.TryGetValue("__proto__", out var ancestor) && ancestor is IReadOnlyDictionary<string, object?> inherited)
        {
            var visited = new HashSet<IReadOnlyDictionary<string, object?>>(ReferenceEqualityComparer.Instance) { prototype };
            for (var current = inherited; current is not null && visited.Add(current);)
            {
                if (current.TryGetValue(name, out existing))
                    break;
                current = current.TryGetValue("__proto__", out var next) ? next as IReadOnlyDictionary<string, object?> : null;
            }
        }
        if (existing is NativeJavaScriptEngine.NativePropertyAccessor accessor)
        {
            if (!accessor.Set(receiver, assigned))
                throw new InvalidDataException($"Property '{name}' is read-only.");
            return;
        }
        receiver[name] = assigned;
    }

    private object? ApplyCompound(string op, JavaScriptExpression leftExpression, JavaScriptExpression rightExpression)
    {
        var left = Evaluate(leftExpression);
        var right = Evaluate(rightExpression);
        var operation = op[..^1];
        if (operation == "&" || operation == "|" || operation == "^")
            return operation switch { "&" => (double)(ToInt32(Number(left)) & ToInt32(Number(right))), "|" => (double)(ToInt32(Number(left)) | ToInt32(Number(right))), _ => (double)(ToInt32(Number(left)) ^ ToInt32(Number(right))) };
        if (operation is "<<" or ">>")
            return operation == "<<" ? (double)(ToInt32(Number(left)) << (ToInt32(Number(right)) & 31)) : (double)(ToInt32(Number(left)) >> (ToInt32(Number(right)) & 31));
        if (operation == ">>>") return (double)((uint)ToInt32(Number(left)) >> (ToInt32(Number(right)) & 31));
        if (operation == "+" && (!IsPrimitive(left) || !IsPrimitive(right)))
        {
            left = ToPrimitive(left, PrimitiveHint.Default);
            right = ToPrimitive(right, PrimitiveHint.Default);
        }
        if (operation == "+" && (left is string || right is string))
            return StringValue(left) + StringValue(right);
        var l = Number(left); var r = Number(right);
        return operation switch { "+" => l + r, "-" => l - r, "*" => l * r, "/" => l / r, "%" => r == 0 ? double.NaN : l % r, _ => throw new NotSupportedException($"Unsupported compound operator '{op}'.") };
    }

    private static bool ContainsProperty(object? key, object? target) => target switch
    {
        IReadOnlyDictionary<string, object?> properties => properties.ContainsKey(StringValue(key)),
        IReadOnlyList<object?> values when int.TryParse(StringValue(key), out var index) => index >= 0 && index < values.Count,
        string text => StringValue(key) is var property && property == "length",
        _ => false,
    };

    private static bool IsInstanceOf(object? value, object? constructor)
    {
        if (constructor is string name)
        {
            if (name == "Array") return value is IReadOnlyList<object?>;
            if (name == "Object") return value is IReadOnlyDictionary<string, object?>;
            if (name == "Function") return value is Func<IReadOnlyList<object?>, object?> or NativeJavaScriptEngine.INativeCallable;
            // Every built-in error is an Error; the specific ones also match their own constructor.
            if (value is NativeJavaScriptEngine.NativeError error)
                return name == "Error" || error.TryGetValue("name", out var errorName) && string.Equals(errorName as string, name, StringComparison.Ordinal);
            if (value is NativeJavaScriptEngine.INativeBuffer buffer && string.Equals(buffer.TypeName, name, StringComparison.Ordinal)) return true;
            if (value is IReadOnlyDictionary<string, object?> named
                && named.TryGetValue("__constructor", out var constructorName)
                && string.Equals(constructorName as string, name, StringComparison.Ordinal)) return true;
            if (value is NativeJavaScriptEngine.NativeHostValue hostValue)
            {
                for (var template = hostValue.Template; template is not null; template = template.PrototypeTemplate)
                    if (string.Equals(template.Name, name, StringComparison.Ordinal)) return true;
            }
        }
        if (value is NativeJavaScriptEngine.NativeHostValue host
            && TryGetCallableName(constructor, out var hostConstructorName))
        {
            for (var template = host.Template; template is not null; template = template.PrototypeTemplate)
                if (string.Equals(template.Name, StringValue(hostConstructorName), StringComparison.Ordinal)) return true;
        }
        if (value is IReadOnlyDictionary<string, object?> constructed
            && constructed.TryGetValue("__constructor", out var marker)
            && (ReferenceEquals(marker, constructor)
                || (marker is string markerName && TryGetCallableName(constructor, out var markerConstructorName)
                    && string.Equals(markerName, StringValue(markerConstructorName), StringComparison.Ordinal)))) return true;
        if (value is IReadOnlyDictionary<string, object?> instance && TryGetPrototype(constructor, out var prototype))
        {
            var current = instance.TryGetValue("__proto__", out var first) ? first as IReadOnlyDictionary<string, object?> : null;
            for (var depth = 0; current is not null && depth < MaxPrototypeDepth; depth++)
            {
                if (ReferenceEquals(current, prototype)) return true;
                current = current.TryGetValue("__proto__", out var next) ? next as IReadOnlyDictionary<string, object?> : null;
            }
        }
        return false;
    }

    private static bool TryGetCallableName(object? constructor, out object? name)
    {
        if (constructor is NativeJavaScriptEngine.NativeFunction function
            && function.TryGetProperty("name", out name)) return true;
        if (constructor is NativeJavaScriptEngine.NativeReceiverFunction receiver
            && receiver.TryGetProperty("name", out name)) return true;
        if (constructor is Func<IReadOnlyList<object?>, object?> callable
            && (TryGetCallableProperty(callable, "__folio_template", out name)
                || TryGetCallableProperty(callable, "name", out name))) return true;
        name = null;
        return false;
    }

    private object? Call(JavaScriptCallExpression call)
    {
        object? receiver = null;
        object? target;
        if (call.Callee is JavaScriptMemberExpression memberCallee)
        {
            receiver = Evaluate(memberCallee.Target);
            target = MemberValue(receiver, memberCallee.Name);
            if (receiver is SuperReference superMember) receiver = superMember.This;
        }
        else if (call.Callee is JavaScriptIndexExpression indexCallee)
        {
            receiver = Evaluate(indexCallee.Target);
            target = IndexValue(receiver, Evaluate(indexCallee.Index));
            if (receiver is SuperReference superIndex) receiver = superIndex.This;
        }
        else
        {
            target = call.Callee is JavaScriptIdentifierExpression identifier
                ? Lookup(identifier.Name)
                : Evaluate(call.Callee);
        }
        if (target is not Func<IReadOnlyList<object?>, object?>
            && target is not NativeJavaScriptEngine.INativeCallable
            && target is not NativeJavaScriptEngine.NativeReceiverFunction)
            throw WebIdlException.TypeError($"{call.Callee} is not a function (resolved to {target?.GetType().Name ?? "null"}).");
        object?[] arguments;
        var argCount = call.Arguments.Count;
        if (argCount == 0)
        {
            arguments = Array.Empty<object?>();
        }
        else if (argCount == 1 && call.Arguments[0] is JavaScriptTaggedTemplateArguments tagged)
        {
            arguments = TaggedTemplateArguments(tagged.Text);
        }
        else
        {
            var hasSpread = false;
            for (var i = 0; i < argCount; i++)
                if (call.Arguments[i] is JavaScriptSpreadExpression) { hasSpread = true; break; }
            if (!hasSpread)
            {
                arguments = new object?[argCount];
                for (var i = 0; i < argCount; i++)
                    arguments[i] = Evaluate(call.Arguments[i]);
            }
            else
            {
                var expanded = new List<object?>();
                for (var i = 0; i < argCount; i++)
                {
                    var arg = call.Arguments[i];
                    var val = Evaluate(arg is JavaScriptSpreadExpression sp ? sp.Operand : arg);
                    if (arg is JavaScriptSpreadExpression) val = NativeJavaScriptEngine.Backing(val);
                    if (arg is JavaScriptSpreadExpression && val is string spreadText) expanded.AddRange(spreadText.EnumerateRunes().Select(rune => (object?)rune.ToString()));
                    else if (arg is JavaScriptSpreadExpression && val is NativeJavaScriptEngine.NativeSet spreadSet) expanded.AddRange(spreadSet.Values());
                    else if (arg is JavaScriptSpreadExpression && val is NativeJavaScriptEngine.NativeMap spreadMap) expanded.AddRange(spreadMap.Entries());
                    else if (arg is JavaScriptSpreadExpression && val is IEnumerable<object?> seq) expanded.AddRange(seq);
                    else expanded.Add(val);
                }
                arguments = expanded.ToArray();
            }
        }
        return target switch
        {
            NativeJavaScriptEngine.NativeReceiverFunction receiverCallable => InvokeWithReceiver(receiverCallable, receiver, arguments),
            NativeJavaScriptEngine.INativeCallable callable => InvokeWithReceiver(callable, receiver, arguments),
            _ => InvokeWithReceiver((Func<IReadOnlyList<object?>, object?>)target, receiver, arguments),
        };
    }

    private object? Index(JavaScriptIndexExpression index) =>
        IndexValue(Evaluate(index.Target), Evaluate(index.Index));

    private object? IndexValue(object? target, object? key)
    {
        if (key is double keyNum && keyNum >= 0 && keyNum <= int.MaxValue && (double)(int)keyNum == keyNum)
        {
            var pos = (int)keyNum;
            if (target is IReadOnlyList<object?> values)
            {
                return (uint)pos < (uint)values.Count ? values[pos] : UndefinedOrNull();
            }
            if (target is string text)
            {
                return (uint)pos < (uint)text.Length ? CharString(text[pos]) : UndefinedOrNull();
            }
            if (target is NativeJavaScriptEngine.INativeBuffer buffer && buffer.TryGetIndex(pos, out var bVal))
                return bVal;
            if (target is NativeJavaScriptEngine.INativeHostObject host && host.TryGetIndex(pos, out var hVal))
                return hVal;
        }
        if (target is NativeJavaScriptEngine.INativeHostObject namedHost
            && namedHost.TryGetValue(StringValue(key), out var namedValue)) return namedValue;
        if (target is IReadOnlyDictionary<string, object?> dictionary)
            return PrototypeMemberValue(dictionary, StringValue(key), target);
        if (target is IList<object?> iterable)
        {
            var name = StringValue(key);
            if (TryArrayIndex(name, out var indexValue))
                return (uint)indexValue < (uint)iterable.Count ? iterable[indexValue] : UndefinedOrNull();
            return MemberValue(iterable, name);
        }
        var keyName = StringValue(key);
        if (!TryArrayIndex(keyName, out var position))
            return target is null or UndefinedValue ? UndefinedOrNull() : MemberValue(target, keyName);
        return target switch
        {
            NativeJavaScriptEngine.INativeHostObject host when host.TryGetIndex(position, out var value) => value,
            NativeJavaScriptEngine.INativeBuffer buffer when buffer.TryGetIndex(position, out var bufferValue) => bufferValue,
            IReadOnlyList<object?> values when position < values.Count => values[position],
            string text when position < text.Length => CharString(text[position]),
            _ => UndefinedOrNull(),
        };
    }

    private object? Member(JavaScriptMemberExpression member)
    {
        var target = Evaluate(member.Target);
        return member.Optional && target is null or UndefinedValue
            ? UndefinedValue.Instance
            : MemberValue(target, member.Name);
    }

    private object? MemberValue(object? target, string name)
    {
        if (target is NativeJavaScriptEngine.INativeHostObject host)
        {
            if (host.TryGetValue(name, out var hostValue)) return NativeJavaScriptEngine.ReadProperty(hostValue);
            if (host.TryGetPrototypeValue(name, out var prototypeValue)) return prototypeValue;
        }
        // Lambdas live in the helpers below: a lambda capturing this method's parameter or pattern variables would make the
        // compiler allocate a closure object on every member read, whichever branch runs.
        if (target is IReadOnlyDictionary<string, object?> dictionary && name == "hasOwnProperty" && !dictionary.ContainsKey(name))
            return HasOwnPropertyMethod(dictionary);
        if (target is IReadOnlyDictionary<string, object?> ownProperties && name == "prototype" && ownProperties.TryGetValue("prototype", out var ownPrototype))
            return ownPrototype;
        if (target is NativeJavaScriptEngine.NativeReceiverFunction receiverFunction)
        {
            if (name == "prototype")
            {
                if (!receiverFunction.TryGetProperty("prototype", out var prototype))
                {
                    prototype = new Dictionary<string, object?>(StringComparer.Ordinal);
                    receiverFunction.SetProperty("prototype", prototype);
                }
                return prototype;
            }
            if (name is "bind" or "call" or "apply") return ReceiverFunctionMethod(receiverFunction, name);
        }
        if (target is NativeJavaScriptEngine.INativeCallable callable && callable.TryGetProperty(name, out var callableValue)) return callableValue;
        if (target is NativeJavaScriptEngine.NativeFunction nativeFunction)
        {
            if (name == "prototype")
            {
                if (!nativeFunction.TryGetProperty("prototype", out var prototype))
                {
                    prototype = new Dictionary<string, object?>(StringComparer.Ordinal);
                    nativeFunction.SetProperty("prototype", prototype);
                }
                return prototype;
            }
            if (name is "bind" or "call" or "apply") return NativeFunctionMethod(nativeFunction, name);
        }
        if (target is NativeJavaScriptEngine.INativePromise promise && promise.TryGetProperty(name, out var promiseValue)) return promiseValue;
        if (target is NativeJavaScriptEngine.NativeDate date)
        {
            if (name is "getTime" or "valueOf" or "toISOString") return DateMethod(date, name);
        }
        if (target is IList<object?> values)
        {
            if (TryGetArrayProperty(values, name, out var property)) return property;
            if (name == "Symbol.iterator") return ArrayIteratorMethod(values);
            if (TryArrayMethod(values, name, out var arrayMethod)) return arrayMethod;
        }
        if (target is double or int or long && name is "toString" or "toFixed" or "toExponential" or "toPrecision" or "toLocaleString")
            return NumberMethod(target, name);
        if (target is string stringValue && TryStringMethod(stringValue, name, out var stringMethod)) return stringMethod;
        if (target is string iteratedText && name == "Symbol.iterator")
            return StringIteratorMethod(iteratedText);
        if (target is RegexValue regex && regex.TryGetProperty(name, out var regexMethod)) return regexMethod;
        if (target is NativeJavaScriptEngine.NativeWeakMap weakMap && weakMap.TryGetProperty(name, out var weakMapMethod)) return weakMapMethod;
        if (target is NativeJavaScriptEngine.NativeWeakSet weakSet && weakSet.TryGetProperty(name, out var weakSetMethod)) return weakSetMethod;
        if (target is NativeJavaScriptEngine.NativeSet set && set.TryGetProperty(name, out var setMethod)) return setMethod;
        if (target is NativeJavaScriptEngine.NativeMap map && map.TryGetProperty(name, out var mapMethod)) return mapMethod;
        if (name == "length")
        {
            if (target is IReadOnlyList<object?> array) return (double)array.Count;
            if (target is string text) return (double)text.Length;
        }
        if (target is NativeJavaScriptEngine.INativeBuffer buffer && buffer.TryGetProperty(name, out var bufferValue)) return bufferValue;

        if (target is Func<IReadOnlyList<object?>, object?> delegateValue)
        {
            if (name is "bind" or "call" or "apply") return DelegateMethod(delegateValue, name);
            // Read without creating the property table: most members read off a function are never set on it.
            if (CallableProperties.TryGetValue(delegateValue, out var delegateProperties)
                && delegateProperties.TryGetValue(name, out var delegateProperty)) return delegateProperty;
            if (name == "prototype") return CallableProperties.GetOrCreateValue(delegateValue)[name] = new Dictionary<string, object?>(StringComparer.Ordinal);
        }
        if (target is IReadOnlyDictionary<string, object?> properties)
            return PrototypeMemberValue(properties, name, target);
        return UndefinedOrNull();
    }

    private static NativeJavaScriptEngine.NativeReceiverFunction HasOwnPropertyMethod(IReadOnlyDictionary<string, object?> dictionary) =>
        new((receiver, args) => args.Count > 0 && NativeJavaScriptEngine.HasOwnProperty(receiver ?? dictionary, StringValue(args[0])));

    private static object? ReceiverFunctionMethod(NativeJavaScriptEngine.NativeReceiverFunction receiverFunction, string name) => name switch
    {
        "bind" => (Func<IReadOnlyList<object?>, object?>)(args =>
        {
            var boundReceiver = args.Count > 0 ? args[0] : null;
            var boundArguments = args.Count > 1 ? args.Skip(1).ToArray() : Array.Empty<object?>();
            return (Func<IReadOnlyList<object?>, object?>)(callArgs => receiverFunction.Invoke(boundReceiver, [.. boundArguments, .. callArgs]));
        }),
        "call" => (Func<IReadOnlyList<object?>, object?>)(args => receiverFunction.Invoke(args.Count > 0 ? args[0] : null, args.Count > 1 ? args.Skip(1).ToList() : [])),
        _ => (Func<IReadOnlyList<object?>, object?>)(args => receiverFunction.Invoke(args.Count > 0 ? args[0] : null, args.Count > 1 && args[1] is IReadOnlyList<object?> callArgs ? callArgs : [])),
    };

    private static object? NativeFunctionMethod(NativeJavaScriptEngine.NativeFunction nativeFunction, string name) => name switch
    {
        "bind" => (Func<IReadOnlyList<object?>, object?>)(args =>
        {
            var boundArguments = args.Count > 1 ? args.Skip(1).ToArray() : Array.Empty<object?>();
            return (Func<IReadOnlyList<object?>, object?>)(callArgs => nativeFunction.Invoke([.. boundArguments, .. callArgs]));
        }),
        "call" => (Func<IReadOnlyList<object?>, object?>)(args => nativeFunction.Invoke(args.Count > 1 ? args.Skip(1).ToList() : [])),
        _ => (Func<IReadOnlyList<object?>, object?>)(args => nativeFunction.Invoke(args.Count > 1 && args[1] is IReadOnlyList<object?> callArgs ? callArgs : [])),
    };

    private static object? DelegateMethod(Func<IReadOnlyList<object?>, object?> delegateValue, string name) => name switch
    {
        "bind" => (Func<IReadOnlyList<object?>, object?>)(args =>
        {
            var boundReceiver = args.Count > 0 ? args[0] : null;
            var boundArguments = args.Count > 1 ? args.Skip(1).ToArray() : Array.Empty<object?>();
            return (Func<IReadOnlyList<object?>, object?>)(callArgs =>
                InvokeFunction(delegateValue, boundReceiver, [.. boundArguments, .. callArgs]));
        }),
        "call" => (Func<IReadOnlyList<object?>, object?>)(args => InvokeFunction(delegateValue, args.Count > 0 ? args[0] : null, args.Count > 1 ? args.Skip(1).ToList() : new List<object?>())),
        _ => (Func<IReadOnlyList<object?>, object?>)(args => InvokeFunction(delegateValue, args.Count > 0 ? args[0] : null, args.Count > 1 && args[1] is IReadOnlyList<object?> callArgs ? callArgs : new List<object?>())),
    };

    private static object? DateMethod(NativeJavaScriptEngine.NativeDate date, string name) => name == "toISOString"
        ? (Func<IReadOnlyList<object?>, object?>)(_ => double.IsNaN(date.Milliseconds)
            ? FormatDateInvalid()
            : DateTimeOffset.FromUnixTimeMilliseconds((long)date.Milliseconds).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture))
        : (Func<IReadOnlyList<object?>, object?>)(_ => date.Milliseconds);

    private static object? ArrayIteratorMethod(IList<object?> values) =>
        (Func<IReadOnlyList<object?>, object?>)(_ => NativeJavaScriptEngine.CreateArrayIterator(values));

    private static object? StringIteratorMethod(string iteratedText) =>
        (Func<IReadOnlyList<object?>, object?>)(_ => NativeJavaScriptEngine.CreateArrayIterator(
            iteratedText.EnumerateRunes().Select(rune => (object?)rune.ToString()).ToList()));

    private static object? NumberMethod(object? target, string name) => name switch
    {
        "toString" => (Func<IReadOnlyList<object?>, object?>)(args =>
        {
            var number = Number(target);
            var radix = args.Count == 0 ? 10 : (int)Number(args[0]);
            if (radix == 10) return StringValue(number);
            if (radix is < 2 or > 36) throw WebIdlException.RangeError("Number radix must be between 2 and 36.");
            if (double.IsNaN(number) || double.IsInfinity(number)) return StringValue(number);
            if (number == Math.Truncate(number)) return Convert.ToString((long)number, radix) ?? string.Empty;
            return number.ToString(CultureInfo.InvariantCulture);
        }),
        "toFixed" => (Func<IReadOnlyList<object?>, object?>)(args =>
        {
            var digits = args.Count > 0 ? Math.Clamp((int)Number(args[0]), 0, 100) : 0;
            return Number(target).ToString($"F{digits}", CultureInfo.InvariantCulture);
        }),
        "toExponential" => (Func<IReadOnlyList<object?>, object?>)(args =>
        {
            var number = Number(target);
            if (double.IsNaN(number) || double.IsInfinity(number)) return StringValue(number);
            var digits = args.Count == 0 ? 15 : Math.Clamp((int)Number(args[0]), 0, 100);
            var formatted = number.ToString($"E{digits}", CultureInfo.InvariantCulture);
            var separator = formatted.IndexOf('E');
            if (separator < 0) return formatted;
            var exponent = int.Parse(formatted.AsSpan(separator + 1), CultureInfo.InvariantCulture);
            var mantissa = formatted[..separator].TrimEnd('0').TrimEnd('.');
            return $"{mantissa}e{(exponent >= 0 ? "+" : string.Empty)}{exponent}";
        }),
        "toPrecision" => (Func<IReadOnlyList<object?>, object?>)(args =>
        {
            var number = Number(target);
            if (args.Count == 0 || args[0] is UndefinedValue) return StringValue(number);
            var precision = Math.Clamp((int)Number(args[0]), 1, 100);
            return number.ToString($"G{precision}", CultureInfo.InvariantCulture);
        }),
        _ => (Func<IReadOnlyList<object?>, object?>)(args =>
        {
            var number = Number(target);
            return number.ToString(number == Math.Truncate(number) ? "N0" : "N", CultureInfo.InvariantCulture);
        }),
    };

    private object? PrototypeMemberValue(IReadOnlyDictionary<string, object?> properties, string name, object receiver)
    {
        if (properties.TryGetValue(name, out var value))
        {
            return value switch
            {
                NativeJavaScriptEngine.NativePropertyAccessor accessor => accessor.Get(receiver),
                NativeJavaScriptEngine.NativePropertyGetter getter => getter.Get(),
                NativeJavaScriptEngine.NativeReceiverFunction method => method,
                _ => NativeJavaScriptEngine.ReadProperty(value),
            };
        }
        if (properties.TryGetValue("__proto__", out var parent))
            return parent is IReadOnlyDictionary<string, object?> parentProperties
                ? PrototypeMemberValue(parentProperties, name, receiver) : UndefinedOrNull();
        // A chain that ends without an explicit null __proto__ ends at Object.prototype.
        if (name is "toString" or "hasOwnProperty" or "valueOf" or "isPrototypeOf" or "propertyIsEnumerable" or "toLocaleString"
            && ObjectPrototype() is { } objectPrototype && !ReferenceEquals(objectPrototype, properties)
            && objectPrototype.TryGetValue(name, out var inherited))
            return inherited;
        return UndefinedOrNull();
    }

    private IReadOnlyDictionary<string, object?>? ObjectPrototype() =>
        Lookup("Object") is NativeJavaScriptEngine.INativeCallable constructor
            && constructor.TryGetProperty("prototype", out var prototype) ? prototype as IReadOnlyDictionary<string, object?> : null;

    private object Object(JavaScriptObjectExpression expression)
    {
        var result = new Dictionary<string, object?>(expression.Properties.Count, StringComparer.Ordinal);
        foreach (var property in expression.Properties)
        {
            if (property.Value is JavaScriptComputedPropertyExpression computed)
            {
                var key = StringValue(Evaluate(computed.Key));
                result[key] = computed.Value is JavaScriptFunctionExpression function
                    ? ObjectMethod(function)
                    : Evaluate(computed.Value);
                continue;
            }
            if (property.Name == "...")
            {
                var spread = Evaluate(property.Value);
                if (spread is IReadOnlyDictionary<string, object?> spreadDictionary)
                    foreach (var key in spreadDictionary.Keys.ToList())
                        if (spreadDictionary.TryGetValue(key, out var value))
                            result[key] = value is NativeJavaScriptEngine.NativePropertyAccessor accessor
                                ? accessor.Get(spread) : value;
                continue;
            }
            if (property.Value is JavaScriptObjectAccessorExpression declaration)
            {
                var name = StringValue(Evaluate(declaration.Key));
                var accessor = result.TryGetValue(name, out var existing) && existing is NativeJavaScriptEngine.NativePropertyAccessor previous
                    ? previous : new NativeJavaScriptEngine.NativePropertyAccessor(null, null);
                result[name] = ObjectAccessor(accessor, declaration);
            }
            else if (property.Name.StartsWith("__folio_method__", StringComparison.Ordinal) && property.Value is JavaScriptFunctionExpression method)
            {
                var name = property.Name[16..];
                result[name] = ObjectMethod(method);
            }
            else
            {
                result[property.Name] = property.Value is JavaScriptFunctionExpression function
                    ? ObjectMethod(function)
                    : Evaluate(property.Value);
            }
        }
        return result;
    }

    // The lambdas are here, not in Object(): there they would allocate a closure for every property of every object literal.
    private NativeJavaScriptEngine.NativeReceiverFunction ObjectMethod(JavaScriptFunctionExpression function) =>
        new((receiver, args) => ExecuteFunctionWithThis(function, receiver, args));

    private object ObjectAccessor(NativeJavaScriptEngine.NativePropertyAccessor accessor, JavaScriptObjectAccessorExpression declaration) =>
        declaration.IsSetter
            ? accessor.WithSetter((receiver, value) => ExecuteFunctionWithThis(declaration.Function, receiver, [value]))
            : accessor.WithGetter(receiver => ExecuteFunctionWithThis(declaration.Function, receiver, []));

    private object? ExecuteFunctionWithThis(JavaScriptFunctionExpression function, object? receiver, IReadOnlyList<object?> arguments)
    {
        using var callScope = NativeExecutionBudget.EnterCall();
        var local = new Dictionary<string, object?>(function.Parameters.Count + 3, StringComparer.Ordinal)
        {
            ["this"] = receiver,
            ["arguments"] = arguments.ToList(),
        };
        var parameterEvaluator = new JavaScriptEvaluator(local, Math.Max(1, _maxSteps - _steps), _bindings, this, _preserveUndefined, _withScopes, _deadlineExceeded);
        for (var i = 0; i < function.Parameters.Count; i++)
        {
            var parameter = function.Parameters[i];
            if (parameter.StartsWith("...", StringComparison.Ordinal))
            {
                BindParameter(local, parameter[3..], arguments.Skip(i).ToList());
                break;
            }
            var value = i < arguments.Count ? arguments[i] : UndefinedOrNull();
            var defaultValue = function.DefaultValues is { } values && i < values.Count ? values[i] : null;
            if ((i >= arguments.Count || value is UndefinedValue) && defaultValue is not null) value = parameterEvaluator.Evaluate(defaultValue);
            parameterEvaluator.BindParameter(local, parameter, value, function.BindingDefaults);
        }
        if (function.IsGenerator)
        {
            var values = new List<object?>();
            new JavaScriptEvaluator(local, Math.Max(1, _maxSteps - _steps), _bindings, this, _preserveUndefined, _withScopes, _deadlineExceeded, values).ExecuteFunctionBody(function.Body);
            return values;
        }
        return parameterEvaluator.ExecuteFunctionBody(function.Body);
    }

    internal sealed class RegexValue
    {
        private readonly Regex _regex;
        internal string Source { get; }
        internal string Flags { get; }
        internal int LastIndex { get; set; }
        private readonly string[] _namedGroupNames;
        private RegexValue(Regex regex, string source, string flags)
        {
            _regex = regex;
            Source = source;
            Flags = CanonicalFlags(flags);
            var groupNames = regex.GetGroupNames();
            var namedList = new List<string>();
            for (var i = 0; i < groupNames.Length; i++)
            {
                var n = groupNames[i];
                if (!int.TryParse(n, out _))
                    namedList.Add(n);
            }
            _namedGroupNames = namedList.ToArray();
        }
        private static string CanonicalFlags(string flags)
        {
            const string order = "dgimsuvy";
            return string.Concat(order.Where(flags.Contains));
        }
        internal IReadOnlyDictionary<string, object?>? NamedGroups(Match match)
        {
            if (_namedGroupNames.Length == 0) return null;
            var groups = new Dictionary<string, object?>(_namedGroupNames.Length, StringComparer.Ordinal);
            for (var i = 0; i < _namedGroupNames.Length; i++)
            {
                var name = _namedGroupNames[i];
                groups[name] = match.Groups[name].Success ? match.Groups[name].Value : JavaScriptEvaluator.UndefinedValue.Instance;
            }
            return groups;
        }
        private static readonly BoundedScriptCache<(string Pattern, RegexOptions Options), Regex> CompiledCache = new(128, 64 * 1024);

        internal static RegexValue Create(string source)
        {
            var slash = source.LastIndexOf('/');
            var pattern = slash > 0 ? source[1..slash] : source;
            var flags = slash > 0 ? source[(slash + 1)..] : string.Empty;
            var options = RegexOptions.None;
            if (flags.Contains('i')) options |= RegexOptions.IgnoreCase;
            if (flags.Contains('m')) options |= RegexOptions.Multiline;
            if (flags.Contains('s')) options |= RegexOptions.Singleline;
            var translated = TranslatePattern(pattern, multiline: flags.Contains('m'));
            var regex = CompiledCache.GetOrAdd((translated, options), translated.Length, static key => new Regex(key.Pattern, key.Options, TimeSpan.FromMilliseconds(100)));
            return new RegexValue(regex, pattern, flags);
        }

        // ponytail: rewrites only the JS/.NET differences that change meaning or fail to parse;
        // `.` and `\b`/`\s` keep .NET's Unicode behaviour.
        internal static string TranslatePattern(string pattern, bool multiline)
        {
            var output = new System.Text.StringBuilder(pattern.Length + 8);
            var inClass = false;
            for (var i = 0; i < pattern.Length; i++)
            {
                var c = pattern[i];
                if (c == '\\' && i + 1 < pattern.Length)
                {
                    var next = pattern[++i];
                    switch (next)
                    {
                        case 'd': output.Append(inClass ? "0-9" : "[0-9]"); break;
                        case 'D' when !inClass: output.Append("[^0-9]"); break;
                        case 'w': output.Append(inClass ? "a-zA-Z0-9_" : "[a-zA-Z0-9_]"); break;
                        case 'W' when !inClass: output.Append("[^a-zA-Z0-9_]"); break;
                        case 'u' when i + 1 < pattern.Length && pattern[i + 1] == '{':
                            var close = pattern.IndexOf('}', i + 2);
                            if (close > i + 2 && int.TryParse(pattern.AsSpan(i + 2, close - i - 2), System.Globalization.NumberStyles.HexNumber, null, out var code) && code <= 0x10FFFF)
                            {
                                foreach (var unit in char.ConvertFromUtf32(code)) output.Append("\\u").Append(((int)unit).ToString("X4"));
                                i = close;
                            }
                            else output.Append("\\u");
                            break;
                        default: output.Append('\\').Append(next); break;
                    }
                    continue;
                }
                if (inClass)
                {
                    if (c == ']') inClass = false;
                    else if (c == '[') { output.Append("\\["); continue; }
                    output.Append(c);
                    continue;
                }
                if (c == '[')
                {
                    if (string.CompareOrdinal(pattern, i, "[^]", 0, 3) == 0) { output.Append(@"[\s\S]"); i += 2; continue; }
                    if (string.CompareOrdinal(pattern, i, "[]", 0, 2) == 0) { output.Append("(?!)"); i += 1; continue; }
                    inClass = true;
                    output.Append(c);
                    if (i + 1 < pattern.Length && pattern[i + 1] == '^') output.Append(pattern[++i]);
                    continue;
                }
                if (c == '$' && !multiline) { output.Append(@"\z"); continue; }
                output.Append(c);
            }
            return output.ToString();
        }
        internal bool TryGetProperty(string name, out object? value)
        {
            value = name switch
            {
                "source" => Source,
                "flags" => Flags,
                "global" => Flags.Contains('g'),
                "lastIndex" => (double)LastIndex,
                "ignoreCase" => Flags.Contains('i'),
                "multiline" => Flags.Contains('m'),
                "dotAll" => Flags.Contains('s'),
                "unicode" => Flags.Contains('u'),
                "sticky" => Flags.Contains('y'),
                "test" => (Func<IReadOnlyList<object?>, object?>)(args =>
                {
                    if (args.Count == 0) return false;
                    try { return Execute(StringValue(args[0])) is not null; }
                    catch (RegexMatchTimeoutException) { return false; }
                }),
                "exec" => (Func<IReadOnlyList<object?>, object?>)(args =>
                {
                    if (args.Count == 0) return null;
                    try
                    {
                        var match = Execute(StringValue(args[0]));
                        return match is not null ? match.Groups.Cast<Group>().Select(GroupValue).ToList() : null;
                    }
                    catch (RegexMatchTimeoutException) { return null; }
                }),
                _ => null,
            };
            return value is not null;
        }
        private Match? Execute(string input)
        {
            var stateful = Flags.Contains('g') || Flags.Contains('y');
            var start = stateful ? Math.Clamp(LastIndex, 0, input.Length) : 0;
            var match = _regex.Match(input, start);
            if (Flags.Contains('y') && match.Success && match.Index != start)
            {
                LastIndex = 0;
                return null;
            }
            if (stateful)
                LastIndex = match.Success ? match.Index + match.Length : 0;
            return match.Success ? match : null;
        }
        internal object? Match(string input)
        {
            try
            {
                if (Flags.Contains('g'))
                    return _regex.Matches(input).Cast<Match>().Select(match => (object?)match.Value).ToList();
                var match = _regex.Match(input);
                return match.Success ? match.Groups.Cast<Group>().Select(GroupValue).ToList() : null;
            }
            catch (RegexMatchTimeoutException) { return null; }
        }
        internal List<object?> MatchAll(string input)
        {
            try
            {
                return _regex.Matches(input)
                    .Cast<Match>()
                    .Select(match => (object?)match.Groups.Cast<Group>().Select(GroupValue).ToList())
                    .ToList();
            }
            catch (RegexMatchTimeoutException) { return []; }
        }
        internal int Search(string input)
        {
            try
            {
                var match = _regex.Match(input);
                return match.Success ? match.Index : -1;
            }
            catch (RegexMatchTimeoutException) { return -1; }
        }
        internal string Replace(string input, MatchEvaluator replacement, bool all)
        {
            try { return all ? _regex.Replace(input, replacement) : _regex.Replace(input, replacement, 1); }
            catch (RegexMatchTimeoutException) { return input; }
        }
        internal string Replace(string input, string replacement, bool all)
        {
            try { return all ? _regex.Replace(input, replacement) : _regex.Replace(input, replacement, 1); }
            catch (RegexMatchTimeoutException) { return input; }
        }
        internal string[] Split(string input)
        {
            try { return _regex.Split(input); }
            catch (RegexMatchTimeoutException) { return [input]; }
        }
    }

    private static bool TryArrayMethod(IList<object?> values, string name, out object? method)
    {
        method = name switch
        {
            "join" => (Func<IReadOnlyList<object?>, object?>)(args => ArrayJoin(values, args.Count > 0 ? StringValue(args[0]) : ",")),
            "toString" => (Func<IReadOnlyList<object?>, object?>)(_ => ArrayJoin(values, ",")),
            "keys" => (Func<IReadOnlyList<object?>, object?>)(_ => NativeJavaScriptEngine.CreateArrayIterator(values, NativeJavaScriptEngine.ArrayIteratorKind.Keys)),
            "values" => (Func<IReadOnlyList<object?>, object?>)(_ => NativeJavaScriptEngine.CreateArrayIterator(values)),
            "entries" => (Func<IReadOnlyList<object?>, object?>)(_ => NativeJavaScriptEngine.CreateArrayIterator(values, NativeJavaScriptEngine.ArrayIteratorKind.Entries)),
            "indexOf" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0) return -1d;
                var start = RelativeArrayIndex(args.Count > 1 ? args[1] : null, values.Count, 0);
                return (double)Enumerable.Range(start, Math.Max(0, values.Count - start)).FirstOrDefault(index => Equals(values[index], args[0]), -1);
            }),
            "lastIndexOf" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0) return -1d;
                var start = args.Count > 1 && args[1] is not null and not JavaScriptEvaluator.UndefinedValue
                    ? (int)Number(args[1])
                    : values.Count - 1;
                if (start < 0) start += values.Count;
                start = Math.Min(start, values.Count - 1);
                for (var index = start; index >= 0; index--)
                    if (Equals(values[index], args[0])) return (double)index;
                return -1d;
            }),
            "at" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var index = args.Count == 0 ? 0 : (int)Number(args[0]);
                if (index < 0) index += values.Count;
                return index < 0 || index >= values.Count ? JavaScriptEvaluator.UndefinedValue.Instance : values[index];
            }),
            "includes" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0) return values.Count > 0 && values.Any(item => item is null or JavaScriptEvaluator.UndefinedValue);
                var start = RelativeArrayIndex(args.Count > 1 ? args[1] : null, values.Count, 0);
                return values.Skip(start).Any(item => SameValueZero(item, args[0]));
            }),
            "push" => (Func<IReadOnlyList<object?>, object?>)(args => { foreach (var value in args) values.Add(value); return (double)values.Count; }),
            "pop" => (Func<IReadOnlyList<object?>, object?>)(_ => values.Count == 0 ? JavaScriptEvaluator.UndefinedValue.Instance : Pop(values)),
            "shift" => (Func<IReadOnlyList<object?>, object?>)(_ => values.Count == 0 ? JavaScriptEvaluator.UndefinedValue.Instance : Shift(values)),
            "unshift" => (Func<IReadOnlyList<object?>, object?>)(args => { for (var i = args.Count - 1; i >= 0; i--) values.Insert(0, args[i]); return (double)values.Count; }),
            "splice" => (Func<IReadOnlyList<object?>, object?>)(args => Splice(values, args)),
            "reverse" => (Func<IReadOnlyList<object?>, object?>)(_ =>
            {
                for (int left = 0, right = values.Count - 1; left < right; left++, right--)
                    (values[left], values[right]) = (values[right], values[left]);
                return values;
            }),
            "fill" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var item = args.Count > 0 ? args[0] : JavaScriptEvaluator.UndefinedValue.Instance;
                var start = RelativeArrayIndex(args.Count > 1 ? args[1] : null, values.Count, 0);
                var end = RelativeArrayIndex(args.Count > 2 ? args[2] : null, values.Count, values.Count);
                for (var i = start; i < end; i++) values[i] = item;
                return values;
            }),
            "copyWithin" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var target = RelativeArrayIndex(args.Count > 0 ? args[0] : null, values.Count, 0);
                var start = RelativeArrayIndex(args.Count > 1 ? args[1] : null, values.Count, 0);
                var end = RelativeArrayIndex(args.Count > 2 ? args[2] : null, values.Count, values.Count);
                var copied = values.Skip(start).Take(Math.Max(0, end - start)).ToList();
                for (var i = 0; i < copied.Count && target + i < values.Count; i++) values[target + i] = copied[i];
                return values;
            }),
            "with" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var index = args.Count == 0 ? 0 : (int)Number(args[0]);
                if (index < 0) index += values.Count;
                if (index < 0 || index >= values.Count) throw WebIdlException.RangeError("Array.prototype.with index is out of range.");
                var copy = values.ToList();
                copy[index] = args.Count > 1 ? args[1] : JavaScriptEvaluator.UndefinedValue.Instance;
                return copy;
            }),
            "toSpliced" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var copy = values.ToList();
                Splice(copy, args);
                return copy;
            }),
            "map" => (Func<IReadOnlyList<object?>, object?>)(args => Map(values, args, filter: false)),
            "flatMap" => (Func<IReadOnlyList<object?>, object?>)(args => FlatMap(values, args)),
            "flat" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var depth = args.Count == 0 ? 1 : Number(args[0]);
                return Flatten(values, double.IsPositiveInfinity(depth) ? int.MaxValue : Math.Max(0, (int)depth));
            }),
            "filter" => (Func<IReadOnlyList<object?>, object?>)(args => Map(values, args, filter: true)),
            "forEach" => (Func<IReadOnlyList<object?>, object?>)(args => { _ = Map(values, args, filter: false, discard: true); return null; }),
            "reduce" => (Func<IReadOnlyList<object?>, object?>)(args => Reduce(values, args)),
            "reduceRight" => (Func<IReadOnlyList<object?>, object?>)(args => ReduceRight(values, args)),
            "find" => (Func<IReadOnlyList<object?>, object?>)(args => Find(values, args, mode: "find")),
            "findIndex" => (Func<IReadOnlyList<object?>, object?>)(args => Find(values, args, mode: "findIndex")),
            "findLast" => (Func<IReadOnlyList<object?>, object?>)(args => Find(values, args, mode: "findLast")),
            "findLastIndex" => (Func<IReadOnlyList<object?>, object?>)(args => Find(values, args, mode: "findLastIndex")),
            "some" => (Func<IReadOnlyList<object?>, object?>)(args => Find(values, args, mode: "some")),
            "every" => (Func<IReadOnlyList<object?>, object?>)(args => Find(values, args, mode: "every")),
            "sort" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                // Array.prototype.sort mutates the receiver and returns it.  Keep the
                // comparison bounded and deterministic for the native engine; this is
                // also required by the conformance corpus' interactive table artifact.
                var callArgs = new object?[2];
                Comparison<object?> comparison = (left, right) =>
                {
                    if (args.Count > 0 && NativeJavaScriptEngine.IsCallable(args[0]))
                    {
                        callArgs[0] = left;
                        callArgs[1] = right;
                        var result = NativeJavaScriptEngine.InvokeCallable(args[0], callArgs);
                        var number = result switch
                        {
                            double value => value,
                            int value => value,
                            long value => value,
                            _ when double.TryParse(StringValue(result), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
                            _ => 0,
                        };
                        return double.IsNaN(number) ? 0 : Math.Clamp((int)Math.Sign(number), -1, 1);
                    }

                    return string.Compare(StringValue(left), StringValue(right), StringComparison.Ordinal);
                };
                if (values is List<object?> list)
                {
                    list.Sort(comparison);
                    return values;
                }
                var sorted = values.ToList();
                sorted.Sort(comparison);
                for (var i = 0; i < sorted.Count; i++) values[i] = sorted[i];
                return values;
            }),
            "toReversed" => (Func<IReadOnlyList<object?>, object?>)(args => values.Reverse().ToList()),
            "toSorted" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var copy = values.ToList();
                var comparison = args.Count > 0 && IsCallable(args[0])
                    ? new Comparison<object?>((left, right) =>
                    {
                        TryInvoke(args[0], [left, right], out var result);
                        var number = result switch { double d => d, int i => i, long l => l, _ => Number(result) };
                        return double.IsNaN(number) ? 0 : Math.Clamp((int)Math.Sign(number), -1, 1);
                    })
                    : (left, right) => string.Compare(StringValue(left), StringValue(right), StringComparison.Ordinal);
                copy.Sort(comparison);
                return copy.ToList();
            }),
            "slice" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var start = RelativeArrayIndex(args.Count > 0 ? args[0] : null, values.Count, 0);
                var end = RelativeArrayIndex(args.Count > 1 ? args[1] : null, values.Count, values.Count);
                if (end < start) end = start;
                return values.Skip(start).Take(end - start).ToList();
            }),
            "concat" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var result = new List<object?>(values);
                foreach (var arg in args)
                    if (arg is IReadOnlyList<object?> items) result.AddRange(items); else result.Add(arg);
                return result.ToList();
            }),
            _ => null,
        };
        return method is not null;
    }

    private static string ArrayJoin(IList<object?> values, string separator)
    {
        if (values.Count == 0) return string.Empty;
        if (values.Count == 1)
        {
            var item = values[0];
            return item is null or JavaScriptEvaluator.UndefinedValue ? string.Empty : StringValue(item);
        }
        var initialCap = values.Count * (separator.Length + (values[0] is string s0 ? s0.Length : 16));
        var sb = new StringBuilder(Math.Max(16, Math.Min(initialCap, 1024 * 1024)));
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0) sb.Append(separator);
            var item = values[i];
            if (item is not null and not JavaScriptEvaluator.UndefinedValue)
                sb.Append(StringValue(item));
        }
        return sb.ToString();
    }

    internal static int RelativeArrayIndex(object? value, int length, int defaultIndex)
    {
        if (value is null or JavaScriptEvaluator.UndefinedValue) return defaultIndex;
        var number = Number(value);
        if (double.IsNaN(number)) return 0;
        if (double.IsNegativeInfinity(number)) return 0;
        if (double.IsPositiveInfinity(number)) return length;
        var integer = (int)Math.Truncate(number);
        return integer < 0 ? Math.Max(length + integer, 0) : Math.Min(integer, length);
    }

    private static bool SameValueZero(object? left, object? right) =>
        left is double leftNumber && right is double rightNumber
            ? leftNumber == rightNumber || (double.IsNaN(leftNumber) && double.IsNaN(rightNumber))
            : Equals(left, right);

    private static object? Pop(IList<object?> values)
    {
        var index = values.Count - 1;
        var value = values[index];
        values.RemoveAt(index);
        return value;
    }

    private static object? Shift(IList<object?> values)
    {
        var value = values[0];
        values.RemoveAt(0);
        return value;
    }

    private static List<object?> Splice(IList<object?> values, IReadOnlyList<object?> args)
    {
        var requestedStart = args.Count > 0 ? (int)Number(args[0]) : 0;
        var start = requestedStart < 0 ? Math.Max(values.Count + requestedStart, 0) : Math.Min(requestedStart, values.Count);
        var deleteCount = args.Count > 1 ? Math.Clamp((int)Number(args[1]), 0, values.Count - start) : values.Count - start;
        var removed = values.Skip(start).Take(deleteCount).ToList();
        for (var i = 0; i < deleteCount; i++) values.RemoveAt(start);
        for (var i = 2; i < args.Count; i++) values.Insert(start + i - 2, args[i]);
        return removed;
    }

    private static object? Map(IList<object?> values, IReadOnlyList<object?> args, bool filter, bool discard = false)
    {
        RequireCallable(args, "Array callback must be callable.");
        var result = discard ? null : new List<object?>(filter ? Math.Min(values.Count, 16) : values.Count);
        var callbackArgs = new object?[3];
        callbackArgs[2] = values;
        for (var i = 0; i < values.Count; i++)
        {
            callbackArgs[0] = values[i];
            callbackArgs[1] = (double)i;
            var mapped = InvokeWithReceiver(args[0]!, args.Count > 1 ? args[1] : null, callbackArgs);
            if (!discard)
            {
                if (!filter || Truth(mapped)) result!.Add(filter ? values[i] : mapped);
            }
        }
        return discard ? new List<object?>() : result!;
    }

    private static List<object?> FlatMap(IList<object?> values, IReadOnlyList<object?> args)
    {
        RequireCallable(args, "Array callback must be callable.");
        var result = new List<object?>();
        for (var i = 0; i < values.Count; i++)
        {
            var mapped = InvokeWithReceiver(args[0]!, args.Count > 1 ? args[1] : null, [values[i], (double)i, values]);
            if (mapped is IEnumerable<object?> nested) result.AddRange(nested);
            else result.Add(mapped);
        }
        return result.ToList();
    }

    private static List<object?> Flatten(IEnumerable<object?> values, int depth)
    {
        using var callScope = NativeExecutionBudget.EnterCall();
        var result = new List<object?>();
        foreach (var value in values)
        {
            NativeExecutionBudget.Step();
            if (depth > 0 && value is IEnumerable<object?> nested)
                result.AddRange(Flatten(nested, depth == int.MaxValue ? int.MaxValue : depth - 1));
            else
                result.Add(value);
        }
        return result.ToList();
    }

    private static object? Reduce(IList<object?> values, IReadOnlyList<object?> args)
    {
        if (args.Count == 0 || !IsCallable(args[0])) throw WebIdlException.TypeError("Array.prototype.reduce callback must be callable.");
        if (args.Count < 2 && values.Count == 0) throw WebIdlException.TypeError("Reduce of empty array with no initial value.");
        var index = args.Count > 1 ? 0 : 1;
        object? accumulator = args.Count > 1 ? args[1] : values[0];
        for (; index < values.Count; index++) TryInvoke(args[0], [accumulator, values[index], (double)index, values], out accumulator);
        return accumulator;
    }

    private static object? ReduceRight(IList<object?> values, IReadOnlyList<object?> args)
    {
        if (args.Count == 0 || !IsCallable(args[0])) throw WebIdlException.TypeError("Array.prototype.reduceRight callback must be callable.");
        if (args.Count < 2 && values.Count == 0) throw WebIdlException.TypeError("Reduce of empty array with no initial value.");
        var index = args.Count > 1 ? values.Count - 1 : values.Count - 2;
        object? accumulator = args.Count > 1 ? args[1] : values[^1];
        for (; index >= 0; index--) TryInvoke(args[0], [accumulator, values[index], (double)index, values], out accumulator);
        return accumulator;
    }

    private static object? Find(IList<object?> values, IReadOnlyList<object?> args, string mode)
    {
        RequireCallable(args, "Array callback must be callable.");
        var reverse = mode is "findLast" or "findLastIndex";
        var first = reverse ? values.Count - 1 : 0;
        var last = reverse ? -1 : values.Count;
        var step = reverse ? -1 : 1;
        var callbackArgs = new object?[3];
        callbackArgs[2] = values;
        for (var i = first; i != last; i += step)
        {
            callbackArgs[0] = values[i];
            callbackArgs[1] = (double)i;
            var callbackResult = InvokeWithReceiver(args[0]!, args.Count > 1 ? args[1] : null, callbackArgs);
            var matched = Truth(callbackResult);
            if (mode == "find" && matched) return values[i];
            if (mode == "findIndex" && matched) return (double)i;
            if (mode == "findLast" && matched) return values[i];
            if (mode == "findLastIndex" && matched) return (double)i;
            if (mode == "some" && matched) return true;
            if (mode == "every" && !matched) return false;
        }
        return mode switch { "find" or "findLast" or "findIndex" or "findLastIndex" => mode is "find" or "findLast" ? UndefinedValue.Instance : -1d, "some" => false, _ => true };
    }

    internal static bool IsCallable(object? value) => value is Func<IReadOnlyList<object?>, object?> or NativeJavaScriptEngine.INativeCallable;
    private static void RequireCallable(IReadOnlyList<object?> args, string message)
    {
        if (args.Count == 0 || !IsCallable(args[0])) throw WebIdlException.TypeError(message);
    }
    private static bool TryInvoke(object? value, IReadOnlyList<object?> args, out object? result)
    {
        switch (value)
        {
            case Func<IReadOnlyList<object?>, object?> function:
                result = function(args); return true;
            case NativeJavaScriptEngine.INativeCallable callable:
                result = callable.Invoke(args); return true;
            default:
                result = null; return false;
        }
    }

    private static bool TryStringMethod(string value, string name, out object? method)
    {
        method = name switch
        {
            "toUpperCase" => (Func<IReadOnlyList<object?>, object?>)(_ => value.ToUpperInvariant()),
            "toLowerCase" => (Func<IReadOnlyList<object?>, object?>)(_ => value.ToLowerInvariant()),
            "toLocaleUpperCase" => (Func<IReadOnlyList<object?>, object?>)(_ => value.ToUpperInvariant()),
            "toLocaleLowerCase" => (Func<IReadOnlyList<object?>, object?>)(_ => value.ToLowerInvariant()),
            "concat" => (Func<IReadOnlyList<object?>, object?>)(args => value + string.Concat(args.Select(StringValue))),
            "toString" => (Func<IReadOnlyList<object?>, object?>)(_ => value),
            "valueOf" => (Func<IReadOnlyList<object?>, object?>)(_ => value),
            "includes" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0) return false;
                var needle = StringValue(args[0]);
                var start = Math.Clamp(args.Count > 1 ? (int)Number(args[1]) : 0, 0, value.Length);
                return value.IndexOf(needle, start, StringComparison.Ordinal) >= 0;
            }),
            "startsWith" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0) return false;
                var needle = StringValue(args[0]);
                var start = Math.Clamp(args.Count > 1 ? (int)Number(args[1]) : 0, 0, value.Length);
                return start + needle.Length <= value.Length && value.AsSpan(start, needle.Length).SequenceEqual(needle.AsSpan());
            }),
            "endsWith" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0) return false;
                var needle = StringValue(args[0]);
                var end = Math.Clamp(args.Count > 1 ? (int)Number(args[1]) : value.Length, 0, value.Length);
                return needle.Length <= end && value.AsSpan(end - needle.Length, needle.Length).SequenceEqual(needle.AsSpan());
            }),
            "localeCompare" => (Func<IReadOnlyList<object?>, object?>)(args => (double)string.Compare(value, args.Count > 0 ? StringValue(args[0]) : string.Empty, StringComparison.CurrentCulture)),
            "replace" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count < 2) return value;
                if (args[0] is RegexValue regex)
                    return IsCallable(args[1])
                        ? regex.Replace(value, match => StringValue(NativeJavaScriptEngine.InvokeCallable(args[1], ReplacementCallbackArgs(regex, match, value))), regex.Flags.Contains('g'))
                        : regex.Replace(value, match => ExpandReplacement(StringValue(args[1]), match, value), regex.Flags.Contains('g'));
                if (IsCallable(args[1]))
                {
                    var needle = StringValue(args[0]);
                    var index = value.IndexOf(needle, StringComparison.Ordinal);
                    return index < 0 ? value : value[..index] + StringValue(NativeJavaScriptEngine.InvokeCallable(args[1], [needle, (double)index, value])) + value[(index + needle.Length)..];
                }
                var literalNeedle = StringValue(args[0]);
                var position = value.IndexOf(literalNeedle, StringComparison.Ordinal);
                return position < 0
                    ? value
                    : value[..position] + ExpandReplacement(StringValue(args[1]), literalNeedle, position, value) + value[(position + literalNeedle.Length)..];
            }),
            "replaceAll" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count < 2) return value;
                if (args[0] is RegexValue regex)
                {
                    if (!regex.Flags.Contains('g'))
                        throw WebIdlException.TypeError("String.prototype.replaceAll requires a global regular expression.");
                    return IsCallable(args[1])
                        ? regex.Replace(value, match => StringValue(NativeJavaScriptEngine.InvokeCallable(args[1], ReplacementCallbackArgs(regex, match, value))), all: true)
                        : regex.Replace(value, match => ExpandReplacement(StringValue(args[1]), match, value), all: true);
                }
                if (IsCallable(args[1]))
                {
                    var needle = StringValue(args[0]);
                    var builder = new System.Text.StringBuilder(value.Length);
                    if (needle.Length == 0)
                    {
                        for (var index = 0; index <= value.Length; index++)
                        {
                            builder.Append(StringValue(NativeJavaScriptEngine.InvokeCallable(args[1], [string.Empty, (double)index, value])));
                            if (index < value.Length) builder.Append(value[index]);
                        }
                        return builder.ToString();
                    }
                    for (var start = 0; start < value.Length;)
                    {
                        var index = value.IndexOf(needle, start, StringComparison.Ordinal);
                        if (index < 0) { builder.Append(value, start, value.Length - start); break; }
                        builder.Append(value, start, index - start);
                        builder.Append(StringValue(NativeJavaScriptEngine.InvokeCallable(args[1], [needle, (double)index, value])));
                        start = index + needle.Length;
                    }
                    return builder.ToString();
                }
                var allNeedle = StringValue(args[0]);
                var allReplacement = StringValue(args[1]);
                var allBuilder = new System.Text.StringBuilder(value.Length);
                if (allNeedle.Length == 0)
                {
                    for (var index = 0; index <= value.Length; index++)
                    {
                        allBuilder.Append(ExpandReplacement(allReplacement, string.Empty, index, value));
                        if (index < value.Length) allBuilder.Append(value[index]);
                    }
                    return allBuilder.ToString();
                }
                for (var allStart = 0; allStart < value.Length;)
                {
                    var allIndex = value.IndexOf(allNeedle, allStart, StringComparison.Ordinal);
                    if (allIndex < 0) { allBuilder.Append(value, allStart, value.Length - allStart); break; }
                    allBuilder.Append(value, allStart, allIndex - allStart);
                    allBuilder.Append(ExpandReplacement(allReplacement, allNeedle, allIndex, value));
                    allStart = allIndex + allNeedle.Length;
                }
                return allBuilder.ToString();
            }),
            "match" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0) return null;
                if (args[0] is RegexValue regex) return regex.Match(value);
                var needle = StringValue(args[0]);
                var index = value.IndexOf(needle, StringComparison.Ordinal);
                return index < 0 ? null : new object?[] { needle };
            }),
            "search" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0) return (double)value.IndexOf("undefined", StringComparison.Ordinal);
                if (args[0] is RegexValue regex)
                    return (double)regex.Search(value);
                return (double)value.IndexOf(StringValue(args[0]), StringComparison.Ordinal);
            }),
            "matchAll" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0) return new List<object?>();
                if (args[0] is RegexValue regex)
                {
                    if (!regex.Flags.Contains('g'))
                        throw WebIdlException.TypeError("String.prototype.matchAll requires a global regular expression.");
                    return regex.MatchAll(value);
                }
                var literal = RegexValue.Create($"/{Regex.Escape(StringValue(args[0]))}/g");
                return literal.MatchAll(value);
            }),
            "split" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0 || args[0] is UndefinedValue) return new List<object?> { value };
                var limit = args.Count > 1 ? Math.Max(0, (int)Number(args[1])) : int.MaxValue;
                if (limit == 0) return new List<object?>();
                if (args[0] is RegexValue regex)
                {
                    var regexParts = regex.Split(value);
                    var regexCount = Math.Min(regexParts.Length, limit);
                    var regexResult = new List<object?>(regexCount);
                    for (var i = 0; i < regexCount; i++) regexResult.Add(regexParts[i]);
                    return regexResult;
                }
                var separator = StringValue(args[0]);
                if (separator.Length == 0)
                {
                    var charCount = Math.Min(value.Length, limit);
                    var charResult = new List<object?>(charCount);
                    for (var i = 0; i < charCount; i++) charResult.Add(value[i].ToString());
                    return charResult;
                }
                var parts = value.Split(separator, StringSplitOptions.None);
                var count = Math.Min(parts.Length, limit);
                var result = new List<object?>(count);
                for (var i = 0; i < count; i++) result.Add(parts[i]);
                return result;
            }),
            "trim" => (Func<IReadOnlyList<object?>, object?>)(_ => value.Trim()),
            "trimStart" => (Func<IReadOnlyList<object?>, object?>)(_ => value.TrimStart()),
            "trimEnd" => (Func<IReadOnlyList<object?>, object?>)(_ => value.TrimEnd()),
            "normalize" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var form = args.Count == 0 ? "NFC" : StringValue(args[0]);
                var normalization = form switch
                {
                    "NFC" => NormalizationForm.FormC,
                    "NFD" => NormalizationForm.FormD,
                    "NFKC" => NormalizationForm.FormKC,
                    "NFKD" => NormalizationForm.FormKD,
                    _ => throw WebIdlException.RangeError("The normalization form is invalid.")
                };
                return value.Normalize(normalization);
            }),
            "padStart" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var target = args.Count == 0 ? value.Length : Math.Max(0, (int)Number(args[0]));
                if (target <= value.Length) return value;
                var fill = args.Count > 1 ? StringValue(args[1]) : " ";
                if (fill.Length == 0) return value;
                NativeExecutionBudget.CheckAllocation(6L * target + 2L * fill.Length + 128);
                return string.Concat(string.Concat(Enumerable.Repeat(fill, (target - value.Length + fill.Length - 1) / fill.Length))[..(target - value.Length)], value);
            }),
            "padEnd" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var target = args.Count == 0 ? value.Length : Math.Max(0, (int)Number(args[0]));
                if (target <= value.Length) return value;
                var fill = args.Count > 1 ? StringValue(args[1]) : " ";
                if (fill.Length == 0) return value;
                NativeExecutionBudget.CheckAllocation(6L * target + 2L * fill.Length + 128);
                return value + string.Concat(Enumerable.Repeat(fill, (target - value.Length + fill.Length - 1) / fill.Length))[..(target - value.Length)];
            }),
            "repeat" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var requested = args.Count == 0 ? 0 : Number(args[0]);
                var integer = double.IsNaN(requested) ? 0 : Math.Truncate(requested);
                if (!double.IsFinite(integer) || integer < 0 || integer > int.MaxValue)
                    throw WebIdlException.RangeError("Invalid count value.");
                var count = (int)integer;
                if (value.Length == 0 || count == 0) return string.Empty;
                if ((long)count * value.Length > int.MaxValue) throw WebIdlException.RangeError("Repeated string exceeds the supported size.");
                NativeExecutionBudget.CheckAllocation(4L * count * value.Length + 128);
                return string.Concat(Enumerable.Repeat(value, count));
            }),
            "indexOf" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0) return -1d;
                var start = Math.Clamp(args.Count > 1 ? (int)Number(args[1]) : 0, 0, value.Length);
                return (double)value.IndexOf(StringValue(args[0]), start, StringComparison.Ordinal);
            }),
            "lastIndexOf" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                if (args.Count == 0) return -1d;
                var needle = StringValue(args[0]);
                var start = Math.Clamp(args.Count > 1 ? (int)Number(args[1]) : value.Length, 0, value.Length);
                return (double)value.LastIndexOf(needle, start, StringComparison.Ordinal);
            }),
            "at" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var index = args.Count == 0 ? 0 : (int)Number(args[0]);
                if (index < 0) index += value.Length;
                return index < 0 || index >= value.Length ? UndefinedValue.Instance : value[index].ToString();
            }),
            "charAt" => (Func<IReadOnlyList<object?>, object?>)(args => args.Count == 0 || (int)Number(args[0]) < 0 || (int)Number(args[0]) >= value.Length ? string.Empty : value[(int)Number(args[0])].ToString()),
            "charCodeAt" => (Func<IReadOnlyList<object?>, object?>)(args => args.Count == 0 || (int)Number(args[0]) < 0 || (int)Number(args[0]) >= value.Length ? double.NaN : (double)value[(int)Number(args[0])]),
            "codePointAt" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var index = args.Count == 0 ? 0 : (int)Number(args[0]);
                if (index < 0 || index >= value.Length) return UndefinedValue.Instance;
                if (char.IsHighSurrogate(value[index]) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                    return (double)char.ConvertToUtf32(value[index], value[index + 1]);
                return (double)value[index];
            }),
            "slice" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var start = RelativeStringIndex(args.Count > 0 ? args[0] : null, value.Length, 0);
                var end = RelativeStringIndex(args.Count > 1 ? args[1] : null, value.Length, value.Length);
                return value[start..Math.Max(start, end)];
            }),
            "substring" => (Func<IReadOnlyList<object?>, object?>)(args =>
            {
                var start = ClampStringIndex(args.Count > 0 ? args[0] : null, value.Length);
                var end = ClampStringIndex(args.Count > 1 ? args[1] : null, value.Length, value.Length);
                if (start > end) (start, end) = (end, start);
                return value[start..end];
            }),
            "substr" => (Func<IReadOnlyList<object?>, object?>)(args => Substr(value, args)),
            _ => null,
        };
        return method is not null;
    }

    internal static string Substr(string value, IReadOnlyList<object?> args)
    {
        static double ToInteger(object? value)
        {
            var number = Number(value);
            return double.IsNaN(number) ? 0 : Math.Truncate(number);
        }

        var offset = args.Count == 0 ? 0 : ToInteger(args[0]);
        var start = (int)Math.Clamp(offset < 0 ? value.Length + offset : offset, 0, value.Length);
        var remaining = value.Length - start;
        var length = args.Count < 2 || args[1] is UndefinedValue ? remaining : ToInteger(args[1]);
        return value.Substring(start, (int)Math.Clamp(length, 0, remaining));
    }

    private static int RelativeStringIndex(object? value, int length, int fallback)
    {
        var index = value is null or UndefinedValue ? fallback : (int)Number(value);
        return index < 0 ? Math.Max(length + index, 0) : Math.Min(index, length);
    }

    private static int ClampStringIndex(object? value, int length, int fallback = 0) => Math.Clamp(value is null or UndefinedValue ? fallback : (int)Number(value), 0, length);

    private object Function(JavaScriptFunctionExpression function)
    {
        var captured = _bindings;
        IReadOnlyList<IDictionary<string, object?>> capturedWithScopes = _withScopes.Count == 0 ? _withScopes : _withScopes.ToList();
        // Arrow functions capture the lexical receiver. This matters for
        // host bootstrap code such as CacheStorage, whose promise callbacks
        // intentionally close over the class instance via `this`.
        var lexicalThis = function.IsArrow && TryLookup("this", out var capturedThis) ? capturedThis : null;
        Func<IReadOnlyList<object?>, object?>? functionValue = null;
        functionValue = new ReceiverBinding(InvokeBody).InvokeWithoutReceiver;
        return functionValue;

        object? InvokeBody(object? receiver, IReadOnlyList<object?> arguments)
        {
            using var callScope = NativeExecutionBudget.EnterCall();
            // Room for the parameters, this, arguments and the body's own vars up front: growing the table was a tenth of a load.
            var hoisted = function.HoistedNames ??= CollectHoistedNames(function.Body);
            var local = new Dictionary<string, object?>(function.Parameters.Count + hoisted.Length + 3, StringComparer.Ordinal);
            JavaScriptEvaluator? bodyEvaluator = null;
            if (function.Name is { } functionName) local[functionName] = functionValue;
            for (var i = 0; i < function.Parameters.Count; i++)
            {
                var parameter = function.Parameters[i];
                if (parameter.StartsWith("...", StringComparison.Ordinal))
                {
                    BindParameter(local, parameter[3..], arguments.Skip(i).ToList());
                    break;
                }
                var value = i < arguments.Count ? arguments[i] : UndefinedOrNull();
                var defaultValue = function.DefaultValues is { } values && i < values.Count ? values[i] : null;
                if ((i >= arguments.Count || value is UndefinedValue) && defaultValue is not null)
                {
                    bodyEvaluator ??= new JavaScriptEvaluator(local, Math.Max(1, _maxSteps - _steps), captured, this, _preserveUndefined, capturedWithScopes, _deadlineExceeded);
                    value = bodyEvaluator.Evaluate(defaultValue);
                }
                if (function.BindingDefaults is { } bindingDefaults)
                {
                    bodyEvaluator ??= new JavaScriptEvaluator(local, Math.Max(1, _maxSteps - _steps), captured, this, _preserveUndefined, capturedWithScopes, _deadlineExceeded);
                    bodyEvaluator.BindParameter(local, parameter, value, bindingDefaults);
                }
                else BindParameter(local, parameter, value);
            }
            // Non-strict top-level/function calls receive the global object when
            // invoked without an explicit receiver. UMD libraries rely on this
            // for their `(function(){ ... })(this)` wrapper; method calls still
            // supply their actual receiver through ReceiverBindings.
            local["this"] = function.IsArrow ? lexicalThis : receiver ?? captured;
            local["arguments"] = arguments is IList<object?> argList ? argList : arguments.ToList();
            if (function.IsGenerator) return RunGenerator(local, function.Body);
            try
            {
                bodyEvaluator ??= new JavaScriptEvaluator(local, Math.Max(1, _maxSteps - _steps), captured, this, _preserveUndefined, capturedWithScopes, _deadlineExceeded);
                var result = bodyEvaluator.ExecuteFunctionBody(function.Body, hoisted);
                if (!function.IsAsync) return result;
                return ResolvePromise(result);
            }
            catch (Exception error) when (function.IsAsync)
            {
                return RejectPromise(error);
            }
        }

        object? ResolvePromise(object? value) => PromiseCall("resolve", value);
        object? RejectPromise(Exception error) => PromiseCall("reject", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = error is WebIdlException web ? web.Name : ThrownName(error),
            ["message"] = error is WebIdlException ? error.Message : ThrownMessage(error),
        });
        static string ThrownName(Exception error)
        {
            const string prefix = "JavaScript throw: ";
            var text = error.Message.StartsWith(prefix, StringComparison.Ordinal) ? error.Message[prefix.Length..] : string.Empty;
            var separator = text.IndexOf(':');
            return separator > 0 ? text[..separator] : "Error";
        }
        static string ThrownMessage(Exception error)
        {
            const string prefix = "JavaScript throw: ";
            var text = error.Message.StartsWith(prefix, StringComparison.Ordinal) ? error.Message[prefix.Length..] : error.Message;
            var separator = text.IndexOf(':');
            return separator > 0 ? text[(separator + 1)..].TrimStart() : text;
        }
        object? PromiseCall(string name, object? value)
        {
            if (captured.TryGetValue("Promise", out var promise)
                && promise is NativeJavaScriptEngine.INativeCallable callable
                && callable.TryGetProperty(name, out var method))
                return NativeJavaScriptEngine.InvokeCallable(method!, [value]);
            return value;
        }

        List<object?> RunGenerator(IDictionary<string, object?> local, IReadOnlyList<JavaScriptStatement> body)
        {
            var values = new List<object?>();
            new JavaScriptEvaluator(local, Math.Max(1, _maxSteps - _steps), captured, this, _preserveUndefined, capturedWithScopes, _deadlineExceeded, values).ExecuteFunctionBody(body);
            return values;
        }
    }

    private void BindParameter(IDictionary<string, object?> local, string parameter, object? value,
        IReadOnlyDictionary<string, JavaScriptExpression>? bindingDefaults = null)
    {
        if (parameter.StartsWith("{", StringComparison.Ordinal) && parameter.EndsWith("}", StringComparison.Ordinal))
        {
            var entries = SplitBindingItems(parameter[1..^1]);
            var excluded = entries.Length > 0 && entries[^1].StartsWith("...", StringComparison.Ordinal)
                ? new HashSet<string>(StringComparer.Ordinal) : null;
            foreach (var entry in entries)
            {
                if (entry.StartsWith("...", StringComparison.Ordinal))
                {
                    var rest = new Dictionary<string, object?>(StringComparer.Ordinal);
                    if (value is IReadOnlyDictionary<string, object?> source)
                        foreach (var pair in source)
                            if (excluded?.Contains(pair.Key) != true && pair.Key is not ("__proto__" or "__constructor"))
                                rest[pair.Key] = pair.Value;
                    local[entry[3..].Trim()] = rest;
                    continue;
                }
                var parts = entry.Split(':', 2);
                excluded?.Add(parts[0]);
                BindParameter(local, parts.Length == 2 ? parts[1] : parts[0], MemberValue(value, parts[0]), bindingDefaults);
            }
            return;
        }
        if (parameter.StartsWith("[", StringComparison.Ordinal) && parameter.EndsWith("]", StringComparison.Ordinal))
        {
            var values = value as IReadOnlyList<object?>;
            var names = SplitBindingItems(parameter[1..^1], keepEmpty: true);
            for (var i = 0; i < names.Length; i++)
            {
                if (string.IsNullOrEmpty(names[i])) continue;
                if (names[i].StartsWith("...", StringComparison.Ordinal))
                {
                    local[names[i][3..]] = values is null ? new List<object?>() : values.Skip(i).ToList();
                    break;
                }
                var item = values is not null && i < values.Count ? values[i] : UndefinedOrNull();
                BindParameter(local, names[i], item, bindingDefaults);
            }
            return;
        }
        local[parameter] = value is UndefinedValue && bindingDefaults is not null &&
            bindingDefaults.TryGetValue(parameter, out var initializer) ? Evaluate(initializer) : value;
    }

    private void BindPattern(string pattern, object? value)
    {
        var local = new Dictionary<string, object?>(StringComparer.Ordinal);
        BindParameter(local, pattern, value);
        foreach (var pair in local) _bindings[pair.Key] = pair.Value;
    }

    private static readonly BoundedScriptCache<(string Source, bool KeepEmpty), string[]> BindingItemsCache = new(200, 64 * 1024);

    private static string[] SplitBindingItems(string source, bool keepEmpty = false)
    {
        return BindingItemsCache.GetOrAdd((source, keepEmpty), source.Length, static key => ParseBindingItems(key.Source, key.KeepEmpty));
    }

    private static string[] ParseBindingItems(string source, bool keepEmpty)
    {
        var items = new List<string>();
        var start = 0;
        var depth = 0;
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] is '[' or '{') depth++;
            else if (source[i] is ']' or '}') depth--;
            else if (source[i] == ',' && depth == 0)
            {
                items.Add(source[start..i].Trim());
                start = i + 1;
            }
        }
        items.Add(source[start..].Trim());
        var result = keepEmpty ? items.ToArray() : items.Where(item => item.Length > 0).ToArray();
        return result;
    }

    internal static object? InvokeWithReceiver(object function, object? receiver, IReadOnlyList<object?> arguments)
    {
        return function is Func<IReadOnlyList<object?>, object?> callback ? InvokeFunction(callback, receiver, arguments) :
            function is NativeJavaScriptEngine.NativeReceiverFunction receiverCallable ? receiverCallable.Invoke(receiver, arguments) :
            function is NativeJavaScriptEngine.INativeCallable callable ? callable.Invoke(arguments) : null;
    }

    internal static Exception ConvertHostException(WebIdlException error) =>
        new JavaScriptThrownException(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = error.Name,
            ["message"] = error.Message,
        });

    private static object? InvokeFunction(Func<IReadOnlyList<object?>, object?> function, object? receiver, IReadOnlyList<object?> arguments)
        => function.Target is ReceiverBinding binding ? binding.Invoke(receiver, arguments) : function(arguments);

    private NativeJavaScriptEngine.NativeFunction Class(JavaScriptClassExpression @class)
    {
        // Computed member names (`[Symbol.toPrimitive]() {}`) are evaluated once, when the class is defined.
        var allMethods = @class.Methods.Select(method => method.ComputedKey is { } key
            ? method with { Name = StringValue(Evaluate(key)), ComputedKey = null }
            : method).ToList();
        var constructor = allMethods.FirstOrDefault(method => method.Name == "constructor" && !method.Static)?.Function;
        var methods = allMethods.Where(method => method.Name != "constructor" && !method.Static).ToList();
        var prototype = new Dictionary<string, object?>(StringComparer.Ordinal);
        var type = new NativeJavaScriptEngine.NativeFunction(arguments =>
        {
            var instance = new Dictionary<string, object?>(methods.Count + 3, StringComparer.Ordinal) { ["__constructor"] = @class.Name ?? "class" };
            instance["__proto__"] = prototype;
            foreach (var method in methods)
            {
                if (!method.Getter && !method.Setter) instance[method.Name] = (Func<IReadOnlyList<object?>, object?>)(args => ExecuteClassMethod(method.Function, instance, args, home: prototype));
            }
            if (constructor is not null)
                _ = ExecuteClassMethod(constructor, instance, arguments, @class.Parent, prototype);
            else if (@class.Parent is not null)
                // JavaScript supplies an implicit super(...arguments) when a derived
                // class omits its own constructor. Preserve that initialization for
                // DOM/CSSOM handle classes, including chains with several constructor-
                // free intermediate classes (CSSStyleRule -> CSSGroupingRule -> CSSRule).
                InitializeInheritedConstructor(@class.Parent, instance, arguments);
            foreach (var method in methods.Where(method => method.Getter))
                instance[method.Name] = new NativeJavaScriptEngine.NativePropertyAccessor(
                    receiver => ExecuteClassMethod(method.Function, receiver ?? instance, [], home: prototype),
                    null);
            return instance;
        });
        // Class instances carry their source-level name as a marker. Preserve the
        // same name on the constructor so `instanceof` can identify native class
        // instances (DOM Event subclasses and React's host checks rely on this).
        type.SetProperty("name", @class.Name ?? "class");
        type.SetProperty("prototype", prototype);
        prototype["constructor"] = type;
        // The parent is usually declared in an enclosing scope (a module function, or a global such as Map), not this one.
        if (@class.Parent is not null && TryLookup(@class.Parent, out var parentType) && TryGetPrototype(parentType, out var parentPrototype))
            prototype["__proto__"] = parentPrototype;
        foreach (var method in methods)
            if (!method.Getter && !method.Setter)
                prototype[method.Name] = new NativeJavaScriptEngine.NativeReceiverFunction((receiver, args) =>
                    ExecuteClassMethod(method.Function, receiver ?? new Dictionary<string, object?>(), args, home: prototype));
        if (constructor is not null) type.SetProperty("__classConstructor", constructor);
        if (@class.Parent is not null) type.SetProperty("__classParent", @class.Parent);
        foreach (var method in methods.Where(method => method.Getter))
            prototype[method.Name] = new NativeJavaScriptEngine.NativePropertyAccessor(
                receiver => ExecuteClassMethod(method.Function, receiver ?? new Dictionary<string, object?>(), [], home: prototype),
                null);
        foreach (var method in allMethods.Where(method => method.Static && !method.Getter && !method.Setter))
            type.SetProperty(method.Name, (Func<IReadOnlyList<object?>, object?>)(args => ExecuteClassMethod(method.Function, new Dictionary<string, object?> { ["__constructor"] = @class.Name ?? "class" }, args)));
        foreach (var method in allMethods.Where(method => method.Static && method.Getter))
            type.SetProperty(method.Name, ExecuteClassMethod(method.Function, new Dictionary<string, object?> { ["__constructor"] = @class.Name ?? "class" }, []));
        return type;
    }

    // Runs the parent part of construction: the parent class's constructor (which sees its own parent as `super`),
    // the implicit constructor of a constructor-free parent, or, for a built-in such as Map or Set, the native object
    // that the instance's inherited Map/Set methods then work on.
    private void InitializeInheritedConstructor(string parentName, object instance, IReadOnlyList<object?> arguments)
    {
        if (!TryLookup(parentName, out var parent)
            || parent is not NativeJavaScriptEngine.NativeFunction constructor)
            return;
        var grandParentName = constructor.TryGetProperty("__classParent", out var grandParent) ? grandParent as string : null;
        if (constructor.TryGetProperty("__classConstructor", out var body) && body is JavaScriptFunctionExpression function)
        {
            var home = constructor.TryGetProperty("prototype", out var parentPrototype) ? parentPrototype as IReadOnlyDictionary<string, object?> : null;
            _ = ExecuteClassMethod(function, instance, arguments, grandParentName, home);
            return;
        }
        if (grandParentName is not null)
        {
            InitializeInheritedConstructor(grandParentName, instance, arguments);
            return;
        }
        if (constructor.ConstructsBacking && instance is IDictionary<string, object?> target)
            target[NativeJavaScriptEngine.BuiltinBackingKey] = constructor.Invoke(arguments);
    }

    // `parentName` is the class whose constructor `super(...)` runs (constructors only); `home` is the prototype the
    // method was defined on, whose own prototype `super.name` reads from.
    private object? ExecuteClassMethod(JavaScriptFunctionExpression function, object instance, IReadOnlyList<object?> arguments, string? parentName = null, IReadOnlyDictionary<string, object?>? home = null)
    {
        using var callScope = NativeExecutionBudget.EnterCall();
        var local = new Dictionary<string, object?>(function.Parameters.Count + 4, StringComparer.Ordinal)
        {
            ["this"] = instance,
            ["super"] = new SuperReference(instance, home, args =>
            {
                if (parentName is not null) InitializeInheritedConstructor(parentName, instance, args);
                return instance;
            }),
            ["arguments"] = arguments.ToList(),
        };
        var parameterEvaluator = new JavaScriptEvaluator(local, Math.Max(1, _maxSteps - _steps), _bindings, this, _preserveUndefined, _withScopes, _deadlineExceeded);
            for (var i = 0; i < function.Parameters.Count; i++)
            {
                var parameter = function.Parameters[i];
                if (parameter.StartsWith("...", StringComparison.Ordinal))
                {
                    BindParameter(local, parameter[3..], arguments.Skip(i).ToList());
                    break;
                }
                var value = i < arguments.Count ? arguments[i] : UndefinedOrNull();
                var defaultValue = function.DefaultValues is { } values && i < values.Count ? values[i] : null;
                if ((i >= arguments.Count || value is UndefinedValue) && defaultValue is not null) value = parameterEvaluator.Evaluate(defaultValue);
                parameterEvaluator.BindParameter(local, parameter, value, function.BindingDefaults);
            }
        return new JavaScriptEvaluator(local, Math.Max(1, _maxSteps - _steps), _bindings, this, _preserveUndefined, _withScopes, _deadlineExceeded).ExecuteFunctionBody(function.Body);
    }

    private void ThrowIfExpired()
    {
        NativeExecutionBudget.Step();
        // Every function call starts a fresh evaluator at step 0, so polling there read the clock once per call (a
        // callback-heavy page spent a fifth of its load in it). Each evaluator polls on its 64th step instead: anything
        // unbounded still runs that many steps in some evaluator (the loop's, or the caller's for repeated calls), and the
        // shared task budget polls every 64 steps across calls.
        if ((_steps & 63) == 63 && _deadlineExceeded?.Invoke() == true)
            throw new ScriptLimitExceededException("Timeout", "The native script exceeded its execution time limit.");
    }

    private object? Lookup(string name)
    {
        if (_withScopes.Count == 0)
        {
            if (_bindings.TryGetValue(name, out var val)) return val;
            if (_parentBindings is not null && _parentBindings.TryGetValue(name, out var pval)) return pval;
        }
        return TryLookup(name, out var value) ? value : UndefinedOrNull();
    }
    private bool TryLookup(string name, out object? value)
    {
        NativeExecutionBudget.EnsureStack();
        if (_withScopes.Count != 0)
        {
            for (var i = _withScopes.Count - 1; i >= 0; i--)
                if (_withScopes[i].TryGetValue(name, out value)) return true;
        }
        if (_bindings.TryGetValue(name, out value)) return true;
        if (_parentBindings is not null && _parentBindings.TryGetValue(name, out value)) return true;
        return _parentEvaluator is not null && _parentEvaluator.TryLookup(name, out value);
    }
    private void Assign(string name, object? value)
    {
        if (_withScopes.Count == 0 && _bindings.TryGetValue(name, out var existing))
        {
            if (existing is NativeJavaScriptEngine.NativePropertyAccessor accessor)
            {
                if (!accessor.Set(_bindings, value))
                    throw new InvalidDataException($"Property '{name}' is read-only.");
                return;
            }
            _bindings[name] = value;
            return;
        }
        for (var i = _withScopes.Count - 1; i >= 0; i--)
            if (_withScopes[i].ContainsKey(name)) { SetBinding(_withScopes[i], name, value); return; }
        if (_bindings.ContainsKey(name) || _parentBindings is null) SetBinding(_bindings, name, value);
        else if (_parentBindings.ContainsKey(name)) SetBinding(_parentBindings, name, value);
        else if (_parentEvaluator is not null) _parentEvaluator.Assign(name, value);
        else SetBinding(_bindings, name, value);
    }

    private static void SetBinding(IDictionary<string, object?> bindings, string name, object? value)
    {
        if (bindings.TryGetValue(name, out var existing)
            && existing is NativeJavaScriptEngine.NativePropertyAccessor accessor)
        {
            if (!accessor.Set(bindings, value))
                throw new InvalidDataException($"Property '{name}' is read-only.");
            return;
        }
        bindings[name] = value;
    }

    internal static bool Truth(object? value) => value switch { null or UndefinedValue => false, bool boolean => boolean, double number => number != 0 && !double.IsNaN(number), BigInteger integer => !integer.IsZero, string text => text.Length != 0, _ => true };
    private static double Number(object? value) => value switch { null => 0, UndefinedValue => double.NaN, bool boolean => boolean ? 1 : 0, double number => number, int integer => integer, string text => JavaScriptNumber.FromString(text), _ when !IsPrimitive(value) => Number(ToPrimitive(value, PrimitiveHint.Number)), _ => double.NaN };
    private static int ToInt32(double value) => unchecked((int)value);

    private static bool? JavaScriptNullishEquals(object? left, object? right)
    {
        var leftUndefined = left is UndefinedValue;
        var rightUndefined = right is UndefinedValue;
        if (leftUndefined || rightUndefined || left is null || right is null)
            return (leftUndefined || left is null) && (rightUndefined || right is null);
        return null;
    }

    internal static string StringValue(object? value) => value switch { string text => text, null => "null", UndefinedValue => "undefined", bool boolean => boolean ? "true" : "false", double number => JavaScriptNumber.ToString(number), _ when !IsPrimitive(value) => StringValue(ToPrimitive(value, PrimitiveHint.String)), _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty };

    private static string ExpandReplacement(string replacement, string match, int index, string source)
    {
        if (!replacement.Contains('$')) return replacement;
        var builder = new System.Text.StringBuilder(replacement.Length);
        for (var i = 0; i < replacement.Length; i++)
        {
            if (replacement[i] != '$' || i + 1 >= replacement.Length)
            {
                builder.Append(replacement[i]);
                continue;
            }

            switch (replacement[++i])
            {
                case '$': builder.Append('$'); break;
                case '&': builder.Append(match); break;
                case '`': builder.Append(source, 0, index); break;
                case '\'': builder.Append(source, index + match.Length, source.Length - index - match.Length); break;
                default: builder.Append('$'); builder.Append(replacement[i]); break;
            }
        }
        return builder.ToString();
    }

    private static string ExpandReplacement(string replacement, System.Text.RegularExpressions.Match match, string source)
    {
        var builder = new System.Text.StringBuilder(replacement.Length);
        for (var i = 0; i < replacement.Length; i++)
        {
            if (replacement[i] != '$' || i + 1 >= replacement.Length)
            {
                builder.Append(replacement[i]);
                continue;
            }

            var next = replacement[++i];
            if (next is >= '0' and <= '9')
            {
                var end = i;
                while (end + 1 < replacement.Length && end - i < 2 && replacement[end + 1] is >= '0' and <= '9') end++;
                var groupNumber = int.Parse(replacement.AsSpan(i, end - i + 1), CultureInfo.InvariantCulture);
                if (groupNumber > 0 && groupNumber < match.Groups.Count)
                {
                    builder.Append(match.Groups[groupNumber].Value);
                    i = end;
                    continue;
                }
                builder.Append('$');
                builder.Append(replacement.AsSpan(i, end - i + 1));
                i = end;
                continue;
            }

            switch (next)
            {
                case '$': builder.Append('$'); break;
                case '&': builder.Append(match.Value); break;
                case '`': builder.Append(source, 0, match.Index); break;
                case '\'': builder.Append(source, match.Index + match.Length, source.Length - match.Index - match.Length); break;
                case '<':
                    var close = replacement.IndexOf('>', i + 1);
                    if (close > i + 1)
                    {
                        var name = replacement[(i + 1)..close];
                        builder.Append(match.Groups[name].Success ? match.Groups[name].Value : string.Empty);
                        i = close;
                    }
                    else builder.Append("$<");
                    break;
                default: builder.Append('$'); builder.Append(next); break;
            }
        }
        return builder.ToString();
    }

    private static readonly string[] AsciiCharStrings = Enumerable.Range(0, 128).Select(c => ((char)c).ToString()).ToArray();
    private static string CharString(char c) => c < 128 ? AsciiCharStrings[c] : c.ToString();

    // A capture group that did not participate in the match is undefined in JavaScript, not the empty string.
    private static object? GroupValue(Group group) => group.Success ? group.Value : UndefinedValue.Instance;

    private static object?[] ReplacementCallbackArgs(RegexValue regex, System.Text.RegularExpressions.Match match, string source)
    {
        var namedGroups = regex.NamedGroups(match);
        if (namedGroups is null && match.Groups.Count == 1)
        {
            return [match.Value, (double)match.Index, source];
        }
        var args = new object?[match.Groups.Count + 2 + (namedGroups is null ? 0 : 1)];
        args[0] = match.Value;
        for (var group = 1; group < match.Groups.Count; group++) args[group] = GroupValue(match.Groups[group]);
        args[^2] = (double)match.Index;
        args[^1] = source;
        if (namedGroups is not null) args[^1] = namedGroups;
        if (namedGroups is not null) args[^2] = source;
        if (namedGroups is not null) args[^3] = (double)match.Index;
        return args;
    }
    private static string FormatDateInvalid() => throw WebIdlException.RangeError("Invalid time value.");
    private object? UndefinedOrNull() => _preserveUndefined ? UndefinedValue.Instance : null;

    internal sealed class UndefinedValue
    {
        internal static readonly UndefinedValue Instance = new();
        private UndefinedValue() { }
    }

    private sealed class BreakSignal(string? label) : Exception
    {
        internal string? Label { get; } = label;
    }
    private sealed class ContinueSignal(string? label) : Exception
    {
        internal string? Label { get; } = label;
    }
    private sealed class JavaScriptThrownException : Exception
    {
        internal JavaScriptThrownException(object? value) : base(FormatMessage(value)) { Value = value; }
        internal object? Value { get; }
        private static string FormatMessage(object? value) => value is IReadOnlyDictionary<string, object?> properties
            && properties.TryGetValue("name", out var name) && properties.TryGetValue("message", out var message)
            ? $"JavaScript throw: {name}: {message}"
            : "JavaScript throw: " + (value?.GetType().FullName ?? "null");
    }
}
