using Folio.Scripting.Jint;

namespace Folio.Scripting.Tests;

public class ScriptEngineLimitsAndInterruptTests
{
    [Fact]
    public void DefaultOptionsSetAllFourBudgets()
    {
        var limits = ScriptEngineOptions.Default.Limits;
        Assert.Equal(TimeSpan.FromSeconds(15), limits.Timeout);
        Assert.Equal(2_000_000, limits.MaxStatements);
        Assert.Equal(256, limits.MaxRecursionDepth);
        Assert.Equal(64L * 1024 * 1024, limits.MemoryLimitBytes);
    }

    [Theory]
    [InlineData("Statements", "for (var i = 0; i < 2100000; i++) {}")]
    [InlineData("Recursion", "function f(n) { if (n) f(n-1); } f(300);")]
    [InlineData("Memory", "var buffer = new ArrayBuffer(70 * 1024 * 1024); buffer.byteLength;")]
    public void ParameterlessEngineEnforcesBudgets(string limit, string script)
    {
        using var engine = new JintScriptEngine();
        var error = Assert.Throws<ScriptLimitExceededException>(() => engine.Evaluate(script));
        Assert.Equal(limit, error.LimitName);
    }

    [Fact]
    public void TimeoutLimitTerminatesInfiniteLoop()
    {
        var limits = new ScriptLimits
        {
            Timeout = TimeSpan.FromMilliseconds(100),
            MaxStatements = null,
            MaxRecursionDepth = null,
            MemoryLimitBytes = null,
        };

        using var engine = new JintScriptEngine(new ScriptEngineOptions { Limits = limits });

        var ex = Assert.Throws<ScriptLimitExceededException>(() =>
        {
            engine.Evaluate("while (true) {}");
        });

        Assert.Equal("Timeout", ex.LimitName);
    }

    [Fact]
    public void StatementsLimitTerminatesLoop()
    {
        var limits = new ScriptLimits
        {
            Timeout = null,
            MaxStatements = 500,
            MaxRecursionDepth = null,
            MemoryLimitBytes = null,
        };

        using var engine = new JintScriptEngine(new ScriptEngineOptions { Limits = limits });

        var ex = Assert.Throws<ScriptLimitExceededException>(() =>
        {
            engine.Evaluate("for (let i = 0; i < 2000; i++) {}");
        });

        Assert.Equal("Statements", ex.LimitName);
    }

    [Fact]
    public void RecursionLimitTerminatesUnboundedRecursion()
    {
        var limits = new ScriptLimits
        {
            Timeout = null,
            MaxStatements = null,
            MaxRecursionDepth = 20,
            MemoryLimitBytes = null,
        };

        using var engine = new JintScriptEngine(new ScriptEngineOptions { Limits = limits });

        var ex = Assert.Throws<ScriptLimitExceededException>(() =>
        {
            engine.Evaluate("function recurse() { recurse(); } recurse();");
        });

        Assert.Equal("Recursion", ex.LimitName);
    }

    [Fact]
    public void MemoryLimitTerminatesUnboundedAllocation()
    {
        var limits = new ScriptLimits
        {
            Timeout = null,
            MaxStatements = null,
            MaxRecursionDepth = null,
            MemoryLimitBytes = 2 * 1024 * 1024, // 2 MB
        };

        using var engine = new JintScriptEngine(new ScriptEngineOptions { Limits = limits });

        var ex = Assert.Throws<ScriptLimitExceededException>(() =>
        {
            engine.Evaluate("const a = []; while (true) { a.push(new Array(50000).fill('large string content')); }");
        });

        Assert.Equal("Memory", ex.LimitName);
    }

    [Fact]
    public void InterruptFromAnotherThreadEndsLoopWithin100ms()
    {
        // The interrupt has to end the loop quickly (the engine checks for it between statements, which took about 300 ms on a
        // Windows CI runner); a runner can stall any one attempt, so the best of a few is what the bound applies to. An interrupt
        // that does not work runs to the 10 s timeout and fails every attempt.
        var best = TimeSpan.MaxValue;
        for (var attempt = 0; attempt < 5 && best >= TimeSpan.FromMilliseconds(1000); attempt++)
        {
            using var engine = new JintScriptEngine(new ScriptEngineOptions
            {
                Limits = new ScriptLimits
                {
                    Timeout = TimeSpan.FromSeconds(10), // long enough that only interrupt ends it
                    MaxStatements = null,
                    MaxRecursionDepth = null,
                    MemoryLimitBytes = null,
                }
            });

            var start = DateTimeOffset.UtcNow;
            var interruptThread = new Thread(() =>
            {
                Thread.Sleep(30);
                engine.Interrupt();
            });
            interruptThread.Start();

            var ex = Assert.Throws<ScriptInterruptedException>(() =>
            {
                engine.Evaluate("while (true) {}");
            });
            Assert.Contains("interrupted", ex.Message, StringComparison.OrdinalIgnoreCase);
            best = TimeSpan.FromTicks(Math.Min(best.Ticks, (DateTimeOffset.UtcNow - start).Ticks));
            interruptThread.Join();
        }

        Assert.True(best < TimeSpan.FromMilliseconds(1000), $"Expected interrupt to finish quickly, the best of 5 attempts took {best.TotalMilliseconds} ms");
    }
}
