using Folio.Scripting.Jint;
using Folio.Scripting.Native;

namespace Folio.Scripting.Tests;

// Primitive conversions in the native engine checked against Jint as the oracle: StringToNumber (7.1.4.1.1),
// Number::toString (6.1.6.1.20) and the string case of IsLessThan (7.2.13).
public sealed class NativeConversionDifferentialTests
{
    private static void AssertSameAsOracle(string script)
    {
        using var native = new NativeJavaScriptEngine();
        using var oracle = new JintScriptEngine();
        var expected = oracle.Evaluate($"String({script})").AsString();
        var actual = native.Evaluate($"String({script})").AsString();
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("Number('')")]
    [InlineData("Number('   ')")]
    [InlineData("Number(' \\n\\t 12 \\r\\n')")]
    [InlineData("Number('\\u00a0 7 \\ufeff')")]
    [InlineData("+''")]
    [InlineData("'' * 1")]
    [InlineData("'5' - ''")]
    [InlineData("Number('0x10')")]
    [InlineData("Number('0XfF')")]
    [InlineData("Number('0b101')")]
    [InlineData("Number('0o17')")]
    [InlineData("Number('-0x10')")]
    [InlineData("Number('0x')")]
    [InlineData("Number('0xg')")]
    [InlineData("Number('Infinity')")]
    [InlineData("Number('-Infinity')")]
    [InlineData("Number('+Infinity')")]
    [InlineData("Number('infinity')")]
    [InlineData("Number('∞')")]
    [InlineData("Number('NaN')")]
    [InlineData("Number('1e3')")]
    [InlineData("Number('.5')")]
    [InlineData("Number('5.')")]
    [InlineData("Number('+.5e-2')")]
    [InlineData("Number('1,000')")]
    [InlineData("Number('12px')")]
    [InlineData("Number('1_000')")]
    [InlineData("Number('00012')")]
    [InlineData("Number('-0')")]
    [InlineData("1 / Number('-0')")]
    [InlineData("Number('1e400')")]
    [InlineData("Number('$1')")]
    public void StringToNumberMatchesTheSpec(string script) => AssertSameAsOracle(script);

    [Fact]
    public void HexStringsBeyondTwoToTheFiftyThreeRoundToTheNearestDouble()
    {
        // Jint answers NaN here; V8 and SpiderMonkey round the exact value (2^57 - 15) to the nearest double.
        using var native = new NativeJavaScriptEngine();
        Assert.Equal("144115188075855860", native.Evaluate("String(Number('0x1fffffffffffff1'))").AsString());
    }

    [Theory]
    [InlineData("0.1 + 0.2")]
    [InlineData("1 / 3")]
    [InlineData("2 / 3")]
    [InlineData("-0")]
    [InlineData("123456789012345680000")]
    [InlineData("1e21")]
    [InlineData("1.5e21")]
    [InlineData("1e-6")]
    [InlineData("1e-7")]
    [InlineData("1.5e-7")]
    [InlineData("0.000001234")]
    [InlineData("123e-20")]
    [InlineData("Number.MAX_VALUE")]
    [InlineData("Number.MIN_VALUE")]
    [InlineData("9007199254740991")]
    [InlineData("2 ** 53 + 2")]
    [InlineData("-1.5")]
    [InlineData("100")]
    [InlineData("1e20")]
    [InlineData("4.35")]
    [InlineData("0.1 * 3")]
    [InlineData("Math.PI")]
    [InlineData("-Math.E")]
    [InlineData("1/0")]
    [InlineData("-1/0")]
    [InlineData("0/0")]
    [InlineData("[0.1 + 0.2, 1e21].join()")]
    [InlineData("`${0.1 + 0.2}`")]
    [InlineData("'' + (0.1 + 0.2)")]
    [InlineData("(0.1 + 0.2).toString()")]
    [InlineData("JSON.stringify([0.1 + 0.2, 1e21, 1e-7])")]
    public void NumberToStringIsShortestRoundTrip(string script) => AssertSameAsOracle(script);

    [Theory]
    [InlineData("'a' < 'b'")]
    [InlineData("'b' > 'a'")]
    [InlineData("'10' < '9'")]
    [InlineData("'10' < 9")]
    [InlineData("'abc' <= 'abc'")]
    [InlineData("'abc' >= 'abd'")]
    [InlineData("'Z' < 'a'")]
    [InlineData("'' < 'a'")]
    [InlineData("'a' < 'aa'")]
    [InlineData("'\\u00e9' > 'z'")]
    [InlineData("'\\ud83d\\ude00' > '\\uffff'")]
    [InlineData("'a' < 1")]
    [InlineData("'a' >= 1")]
    [InlineData("null < 'a'")]
    [InlineData("[2] > [10]")]
    [InlineData("({ toString(){ return 'b'; } }) > 'a'")]
    [InlineData("['b', 'a', 'c'].sort((x, y) => x < y ? -1 : x > y ? 1 : 0).join()")]
    public void RelationalComparisonOfStringsIsByCodeUnits(string script) => AssertSameAsOracle(script);
}
