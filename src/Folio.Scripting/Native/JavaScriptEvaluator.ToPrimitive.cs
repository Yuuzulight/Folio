using System.Globalization;
using System.Numerics;

namespace Folio.Scripting.Native;

// ECMAScript ToPrimitive (7.1.1) and OrdinaryToPrimitive (7.1.1.1) over the native engine's object representations.
// String and number conversion of an object goes through the object's own Symbol.toPrimitive, then toString/valueOf
// found along its prototype chain (class methods included), so `obj + ""`, String(obj), template literals and
// arithmetic call user code the way a browser does, and no object ever converts to its .NET type name.
internal sealed partial class JavaScriptEvaluator
{
    internal enum PrimitiveHint { Default, String, Number }

    // A cycle of __proto__ links (which the engine does not prevent) must not hang a conversion.
    private const int MaxPrototypeDepth = 1024;

    internal static bool IsPrimitive(object? value) =>
        value is null or UndefinedValue or string or bool or double or int or long or float or decimal or BigInteger;

    internal static object? ToPrimitive(object? value, PrimitiveHint hint)
    {
        if (IsPrimitive(value)) return value;
        NativeExecutionBudget.EnsureStack();
        var target = value!;
        if (TryGetObjectProperty(target, "Symbol.toPrimitive", out var exotic) && exotic is not (null or UndefinedValue))
        {
            if (!NativeJavaScriptEngine.IsCallable(exotic))
                throw WebIdlException.TypeError("Symbol.toPrimitive is not a function.");
            var hintName = hint switch { PrimitiveHint.String => "string", PrimitiveHint.Number => "number", _ => "default" };
            var result = InvokeWithReceiver(exotic!, target, [hintName]);
            return IsPrimitive(result) ? result : throw WebIdlException.TypeError("Cannot convert object to primitive value.");
        }
        // Date.prototype[Symbol.toPrimitive] treats the default hint as string; every other object treats it as number.
        if (hint == PrimitiveHint.Default) hint = target is NativeJavaScriptEngine.NativeDate ? PrimitiveHint.String : PrimitiveHint.Number;
        return OrdinaryToPrimitive(target, hint);
    }

    private static object? OrdinaryToPrimitive(object target, PrimitiveHint hint)
    {
        var first = hint == PrimitiveHint.String ? "toString" : "valueOf";
        var second = hint == PrimitiveHint.String ? "valueOf" : "toString";
        if (TryConvertWith(target, first, out var result) || TryConvertWith(target, second, out result)) return result;
        throw WebIdlException.TypeError("Cannot convert object to primitive value.");
    }

    private static bool TryConvertWith(object target, string name, out object? result)
    {
        // Host objects answer undefined for names they lack (and the engine keeps Object.prototype off most chains), so a
        // missing or undefined method falls back to the built-in one the object would inherit.
        if (TryGetObjectProperty(target, name, out var method) && method is not (null or UndefinedValue))
        {
            result = null;
            if (!NativeJavaScriptEngine.IsCallable(method)) return false;
            result = InvokeWithReceiver(method!, target, []);
            return IsPrimitive(result);
        }
        // Not found on the object or its chain: the built-in Object/Array/Error/Date/Function prototype method applies.
        return name == "toString" ? TryBuiltInToString(target, out result) : TryBuiltInValueOf(target, out result);
    }

    private static bool TryBuiltInValueOf(object target, out object? result)
    {
        result = target is NativeJavaScriptEngine.NativeDate date ? date.Milliseconds : null;
        return target is NativeJavaScriptEngine.NativeDate;
    }

    private static bool TryBuiltInToString(object target, out object? result)
    {
        result = target switch
        {
            IList<object?> values => ArrayJoin(values, ","),
            NativeJavaScriptEngine.NativeError error => ErrorToString(error),
            NativeJavaScriptEngine.NativeDate date => double.IsNaN(date.Milliseconds)
                ? "Invalid Date"
                : DateTimeOffset.FromUnixTimeMilliseconds((long)date.Milliseconds).ToString("ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'", CultureInfo.InvariantCulture),
            Func<IReadOnlyList<object?>, object?> or NativeJavaScriptEngine.INativeCallable => "function () { [native code] }",
            NativeJavaScriptEngine.INativeBuffer buffer => BufferToString(buffer),
            _ => ObjectToStringTag(target),
        };
        return true;
    }

    private static string ErrorToString(NativeJavaScriptEngine.NativeError error)
    {
        var name = error.TryGetValue("name", out var n) && n is not (null or UndefinedValue) ? StringValue(n) : "Error";
        var message = error.TryGetValue("message", out var m) && m is not (null or UndefinedValue) ? StringValue(m) : string.Empty;
        return name.Length == 0 ? message : message.Length == 0 ? name : $"{name}: {message}";
    }

    private static string BufferToString(NativeJavaScriptEngine.INativeBuffer buffer)
    {
        if (!buffer.TryGetProperty("length", out var length) || length is not double count) return $"[object {buffer.TypeName}]";
        var items = new List<object?>((int)Math.Min(count, 4096));
        for (var i = 0; i < count && buffer.TryGetIndex(i, out var item); i++) items.Add(item);
        return ArrayJoin(items, ",");
    }

    // Object.prototype.toString: "[object Tag]". A .NET value whose type gives itself a real string form keeps it,
    // but a type that would only print its own type name never does.
    private static string ObjectToStringTag(object target)
    {
        if (TryGetObjectProperty(target, "Symbol.toStringTag", out var tag) && tag is string text) return $"[object {text}]";
        switch (target)
        {
            case NativeJavaScriptEngine.NativeHostValue host: return $"[object {host.Template.Name}]";
            case NativeJavaScriptEngine.NativeMap: return "[object Map]";
            case NativeJavaScriptEngine.NativeSet: return "[object Set]";
            case NativeJavaScriptEngine.NativeWeakMap: return "[object WeakMap]";
            case NativeJavaScriptEngine.NativeWeakSet: return "[object WeakSet]";
            case NativeJavaScriptEngine.INativePromise: return "[object Promise]";
            case IReadOnlyDictionary<string, object?> or IEnumerable<KeyValuePair<string, object?>>: return "[object Object]";
        }
        var own = Convert.ToString(target, CultureInfo.InvariantCulture);
        return own is null || own == target.GetType().ToString() ? "[object Object]" : own;
    }

    // [[Get]] for conversion purposes: own and inherited properties, accessors invoked with the object as receiver.
    private static bool TryGetObjectProperty(object target, string name, out object? value)
    {
        switch (target)
        {
            case NativeJavaScriptEngine.INativeHostObject host:
                if (host.TryGetValue(name, out value)) { value = NativeJavaScriptEngine.ReadProperty(value); return true; }
                return host.TryGetPrototypeValue(name, out value);
            case IReadOnlyDictionary<string, object?> own:
                IReadOnlyDictionary<string, object?>? properties = own;
                for (var depth = 0; properties is not null && depth < MaxPrototypeDepth; depth++)
                {
                    if (properties.TryGetValue(name, out value))
                    {
                        value = value switch
                        {
                            NativeJavaScriptEngine.NativePropertyAccessor accessor => accessor.Get(target),
                            NativeJavaScriptEngine.NativePropertyGetter getter => getter.Get(),
                            _ => value,
                        };
                        return true;
                    }
                    properties = properties.TryGetValue("__proto__", out var parent) ? parent as IReadOnlyDictionary<string, object?> : null;
                }
                break;
            case IList<object?> list when ArrayProperties.TryGetValue(list, out var arrayProperties):
                return arrayProperties.TryGetValue(name, out value);
            case Func<IReadOnlyList<object?>, object?> function:
                return TryGetCallableProperty(function, name, out value);
            case NativeJavaScriptEngine.INativeCallable callable:
                return callable.TryGetProperty(name, out value);
            case NativeJavaScriptEngine.INativeBuffer buffer:
                return buffer.TryGetProperty(name, out value);
        }
        value = null;
        return false;
    }
}
