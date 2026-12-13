using Folio.Scripting.Native;

namespace Folio.Scripting.Tests;

// ECMAScript ToPrimitive / OrdinaryToPrimitive on objects in the native engine:
// string and number conversion must call the object's own Symbol.toPrimitive,
// toString and valueOf (inherited or not), and never leak a .NET type name.
public sealed class NativeToPrimitiveTests
{
    private static string Text(string script)
    {
        using var engine = new NativeJavaScriptEngine();
        return engine.Evaluate(script).AsString() ?? "<not a string>";
    }

    private static double Number(string script)
    {
        using var engine = new NativeJavaScriptEngine();
        return engine.Evaluate(script).AsNumber();
    }

    private const string PathClass = "class P { constructor(){ this._ = 'M0,0'; } toString(){ return this._ + 'Z'; } }";

    [Theory]
    [InlineData(PathClass + " new P() + '';")]
    [InlineData(PathClass + " '' + new P();")]
    [InlineData(PathClass + " String(new P());")]
    [InlineData(PathClass + " `${new P()}`;")]
    [InlineData(PathClass + " var s = ''; s += new P(); s;")]
    [InlineData(PathClass + " [new P()].join('');")]
    [InlineData(PathClass + " class Q extends P {} new Q() + '';")]
    [InlineData("function P(){ this._ = 'M0,0'; } P.prototype.toString = function(){ return this._ + 'Z'; }; new P() + '';")]
    [InlineData("function P(){ this._ = 'M0,0'; } P.prototype = { constructor: P, toString: function(){ return this._ + 'Z'; } }; new P() + '';")]
    [InlineData("({ _: 'M0,0', toString(){ return this._ + 'Z'; } }) + '';")]
    public void StringConversionCallsToString(string script) => Assert.Equal("M0,0Z", Text(script));

    [Fact]
    public void ValueOfIsUsedForArithmeticAndDefaultHint()
    {
        const string money = "class M { constructor(c){ this.c = c; } valueOf(){ return this.c / 100; } toString(){ return '$' + this.c / 100; } }";
        Assert.Equal(3, Number(money + " new M(100) + new M(200);"));
        Assert.Equal(2, Number(money + " new M(400) - new M(200);"));
        Assert.Equal(5, Number(money + " +new M(500);"));
        Assert.Equal(5, Number(money + " Number(new M(500));"));
        Assert.Equal("1x", Text(money + " new M(100) + 'x';"));
        Assert.Equal("$1", Text(money + " String(new M(100));"));
        Assert.Equal("$1", Text(money + " `${new M(100)}`;"));
        using var engine = new NativeJavaScriptEngine();
        Assert.True(engine.Evaluate(money + " new M(100) < new M(200);").AsBoolean());
    }

    [Fact]
    public void SymbolToPrimitiveTakesPrecedenceAndReceivesTheHint()
    {
        const string hinted = "class H { [Symbol.toPrimitive](hint){ return hint === 'number' ? 42 : 'hint:' + hint; } toString(){ return 'no'; } valueOf(){ return -1; } }";
        Assert.Equal("hint:string", Text(hinted + " String(new H());"));
        Assert.Equal("hint:string", Text(hinted + " `${new H()}`;"));
        Assert.Equal("hint:default", Text(hinted + " new H() + '';"));
        Assert.Equal(42, Number(hinted + " +new H();"));
        Assert.Equal(43, Number(hinted + " new H() * 1 + 1;"));
    }

    [Fact]
    public void PlainObjectsAndInstancesWithoutToStringUseObjectPrototypeToString()
    {
        Assert.Equal("[object Object]", Text("({}) + '';"));
        Assert.Equal("[object Object]", Text("String({ a: 1 });"));
        Assert.Equal("[object Object]", Text("class A {} new A() + '';"));
        Assert.Equal("[object Object]", Text("function F(){} String(new F());"));
        Assert.DoesNotContain("System.", Text("class A { constructor(){ this.x = 1; } } `${new A()}`;"));
    }

    [Fact]
    public void HostObjectsConvertLikeBrowserObjects()
    {
        using var document = Folio.Document.Parse("<div id='root'></div>");
        using var engine = new NativeJavaScriptEngine();
        Folio.Scripting.Dom.DomBindings.Install(engine, document);
        Assert.True(engine.Evaluate("isNaN(+document) && !(document < 1) && !(document > 1)").AsBoolean());
        var text = engine.Evaluate("String(document.getElementById('root'))").AsString();
        Assert.StartsWith("[object ", text);
        Assert.DoesNotContain("System.", text);
        Assert.DoesNotContain("Folio.", text);
    }

    [Fact]
    public void ToPrimitiveThatReturnsAnObjectThrowsTypeError()
    {
        using var engine = new NativeJavaScriptEngine();
        Assert.Equal("TypeError", engine.Evaluate("try { ({ toString(){ return {}; }, valueOf(){ return {}; } }) + ''; 'none'; } catch (e) { e.name; }").AsString());
    }

    [Fact]
    public void ToStringFallsBackToValueOfWhenToStringReturnsAnObject()
    {
        Assert.Equal("7", Text("String({ toString(){ return {}; }, valueOf(){ return 7; } });"));
    }

    [Theory]
    [InlineData("class M extends Map { has(k){ return super.has(k) || k === 'x'; } } var m = new M(); m.set('a', 1); [m.has('a'), m.has('x'), m.has('b')].join();", "true,true,false")]
    [InlineData("class M extends Map { get(k){ return super.has(k) ? super.get(k) : 0; } set(k, v){ return super.set(k, v * 2); } } var m = new M(); m.set('a', 2); [m.get('a'), m.get('b'), m.size].join();", "4,0,1")]
    [InlineData("class M extends Map { constructor(entries){ super(); for (const [k, v] of entries) this.set(k, v); } } var m = new M([['a', 1], ['b', 2]]); [m.size, m.get('b'), m instanceof Map].join();", "2,2,true")]
    [InlineData("class M extends Map { delete(k){ return super.delete(k); } } var m = new M(); m.set('a', 1); [m.delete('a'), m.size].join();", "true,0")]
    [InlineData("class S extends Set { add(v){ return super.add(String(v)); } } var s = new S(); s.add(1); s.add('1'); [s.size, s.has('1'), s.has(1)].join();", "1,true,false")]
    [InlineData("class S extends Set { has(v){ return super.has(v); } } var s = new S([1, 2]); [s.has(2), s.has(3), s.size].join();", "true,false,2")]
    public void SuperCallsResolveOnMapAndSetSubclasses(string script, string expected) => Assert.Equal(expected, Text(script));

    [Theory]
    [InlineData("class A { constructor(x){ this.x = x; } } class B extends A { constructor(x){ super(x * 2); } } class C extends B {} String(new C(1).x);", "2")]
    [InlineData("class A { constructor(x){ this.x = x; } } class B extends A {} class C extends B { constructor(){ super(5); } } String(new C().x);", "5")]
    [InlineData("class A { greet(){ return 'a'; } } class B extends A { greet(){ return super.greet() + 'b'; } } class C extends B { greet(){ return super.greet() + 'c'; } } new C().greet();", "abc")]
    [InlineData("class A { get kind(){ return 'A:' + this.n; } } class B extends A { constructor(){ super(); this.n = 1; } get kind(){ return super.kind + '/B'; } } new B().kind;", "A:1/B")]
    [InlineData("class A {} class B extends A {} class C extends B {} var c = new C(); [c instanceof C, c instanceof B, c instanceof A].join();", "true,true,true")]
    public void SuperResolvesAlongClassChains(string script, string expected) => Assert.Equal(expected, Text(script));

    [Fact]
    public void MapAndSetSubclassesKeepBuiltInBehaviour()
    {
        Assert.Equal("a=1;b=2;|a,b|1,2|2", Text("class M extends Map {} var m = new M([['a', 1], ['b', 2]]); var out = ''; for (const [k, v] of m) out += k + '=' + v + ';'; [out, [...m.keys()].join(), [...m.values()].join(), m.size].join('|');"));
        Assert.Equal("1,2|0|true", Text("class S extends Set {} var s = new S([1, 2, 2]); var a = [...s].join(); s.clear(); [a, s.size, s instanceof Set].join('|');"));
        Assert.Equal("true", Text("class M extends Map { set(k, v){ super.set(k, v); return this; } } var m = new M(); String(m.set('a', 1).set('b', 2) === m);"));
    }

    [Theory]
    [InlineData("var a = 1, b = 2; [a, b] = [b, a]; [a, b].join();", "2,1")]
    [InlineData("var o = {}, r; [o.x, ...r] = [1, 2, 3]; [o.x, r.join('+')].join();", "1,2+3")]
    [InlineData("var a, b, c; [a = 5, [b], { c }] = [undefined, [7], { c: 9 }]; [a, b, c].join();", "5,7,9")]
    [InlineData("var a, b; var r = ([a, b] = 'xy'); [a, b, r].join();", "x,y,xy")]
    [InlineData("var e, u; e = 3; u = 1; var c = u < e; c && ([e, u] = [u, e]); [e, u].join();", "1,3")]
    public void ArrayDestructuringAssignment(string script, string expected) => Assert.Equal(expected, Text(script));

    [Theory]
    [InlineData("function f(){ if (!(n = /(a)?(b)/.exec('b'))) throw 1; var n; return String(n[2]); } f();", "b")]
    [InlineData("var q = 7; var q; String(q);", "7")]
    [InlineData("function g(){ for (var i = 0; i < 2; i++) { var seen; if (i === 1) return String(seen); seen = 'kept'; } } g();", "kept")]
    [InlineData("function h(){ var x; return String(x); } h();", "undefined")]
    public void VarRedeclarationWithoutInitializerKeepsTheValue(string script, string expected) => Assert.Equal(expected, Text(script));

    [Theory]
    [InlineData("var m = /^(a)?(,)$/.exec(','); [m[1] === undefined, m[2]].join();", "true,,")]
    [InlineData("var m = ','.match(/^(x)?(,)$/); String(m[1] === undefined);", "true")]
    [InlineData("'b'.replace(/(a)?(b)/, function(all, a, b){ return String(a) + '|' + b; });", "undefined|b")]
    public void UnmatchedCaptureGroupsAreUndefined(string script, string expected) => Assert.Equal(expected, Text(script));

    [Theory]
    [InlineData("function tag(s, ...v){ return s.length + ':' + s.join('|') + ':' + v.join('|'); } tag`M${1},${2}`;", "3:M|,|:1|2")]
    [InlineData("function tag(s){ return s.raw.join('|'); } tag`a${0}b`;", "a|b")]
    [InlineData("var o = { k: 'x', t(s, a){ return this.k + s[0] + a; } }; o.t`=${5}`;", "x=5")]
    [InlineData("function tag(s, ...v){ return s.length + '/' + v.length; } tag`plain`;", "1/0")]
    [InlineData("class P { constructor(){ this._ = ''; } _append(s){ this._ += s[0]; for (let i = 1; i < s.length; ++i) this._ += arguments[i] + s[i]; } moveTo(x, y){ this._append`M${+x},${+y}`; } toString(){ return this._; } } var p = new P(); p.moveTo(3, 4); p + '';", "M3,4")]
    public void TaggedTemplatesPassStringsAndSubstitutions(string script, string expected) => Assert.Equal(expected, Text(script));

    [Fact]
    public void InternMapPatternFromD3Works()
    {
        // Reduced from d3-array's InternMap, which d3.scaleBand uses for its domain index.
        const string script = """
            class InternMap extends Map {
              constructor(entries, key = k => k) {
                super();
                Object.defineProperties(this, { _intern: { value: new Map() }, _key: { value: key } });
                if (entries != null) for (const [k, v] of entries) this.set(k, v);
              }
              get(key) { return super.get(intern_get(this, key)); }
              has(key) { return super.has(intern_get(this, key)); }
              set(key, value) { return super.set(intern_set(this, key), value); }
              delete(key) { return super.delete(intern_delete(this, key)); }
            }
            function intern_get({ _intern, _key }, value) { const key = _key(value); return _intern.has(key) ? _intern.get(key) : value; }
            function intern_set({ _intern, _key }, value) { const key = _key(value); if (_intern.has(key)) return _intern.get(key); _intern.set(key, value); return value; }
            function intern_delete({ _intern, _key }, value) { const key = _key(value); if (_intern.has(key)) { value = _intern.get(key); _intern.delete(key); } return value; }
            var m = new InternMap([['a', 0], ['b', 1]]);
            [m.has('a'), m.get('b'), m.has('c'), m.size].join();
            """;
        Assert.Equal("true,1,false,2", Text(script));
    }
}
