namespace Folio.Scripting.Native;

internal sealed partial class JavaScriptEvaluator
{
    // The `super` binding inside a class method. Calling it (`super(...)`) runs the parent part of construction;
    // reading a member (`super.has`) looks the name up from the parent of the method's home prototype, and a call
    // through it runs with the current `this` (Call swaps the receiver), as [[HomeObject]]-based super references do.
    internal sealed class SuperReference(object thisValue, IReadOnlyDictionary<string, object?>? home, Func<IReadOnlyList<object?>, object?> construct)
        : NativeJavaScriptEngine.INativeCallable
    {
        internal object This => thisValue;

        public object? Invoke(IReadOnlyList<object?> args) => construct(args);

        public bool TryGetProperty(string name, out object? value)
        {
            var properties = home is not null && home.TryGetValue("__proto__", out var parent) ? parent as IReadOnlyDictionary<string, object?> : null;
            for (var depth = 0; properties is not null && depth < MaxPrototypeDepth; depth++)
            {
                if (properties.TryGetValue(name, out value))
                {
                    value = value switch
                    {
                        NativeJavaScriptEngine.NativePropertyAccessor accessor => accessor.Get(thisValue),
                        NativeJavaScriptEngine.NativePropertyGetter getter => getter.Get(),
                        _ => value,
                    };
                    return true;
                }
                properties = properties.TryGetValue("__proto__", out var next) ? next as IReadOnlyDictionary<string, object?> : null;
            }
            value = null;
            return false;
        }

        public IEnumerable<string> GetPropertyNames() => [];
    }
}
