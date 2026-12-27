using Retro96.Engine.Vbs;
using Xunit;

namespace RetroTests;

/// <summary>White-box tests for the unboxed VbsVariant representation:
/// inline numeric payload (long _raw), exact Single round-trips, no boxing
/// for numbers, and the exact-subtype preservation Integer/Long/Double that
/// the tiered engine relies on.</summary>
public sealed class VbsVariantTests
{
    private static VbsVariant Eval(string expr)
    {
        var host = new SandboxedVbsHost();
        using var session = VbsSession.Create(
            "Function E\n  E = " + expr + "\nEnd Function", host);
        return session.Call("E");
    }

    [Fact]
    public void IntegralSubtypesStayExactThroughMath()
    {
        Assert.Equal(VbVarType.Integer, Eval("1 + 2").Type);
        Assert.Equal((short)3, Eval("1 + 2").AsInt16());

        // Integer + Integer overflow promotes to Long (not Double).
        var big = Eval("30000 + 30000");
        Assert.Equal(VbVarType.Long, big.Type);
        Assert.Equal(60000, big.AsInt32());

        // Long * Long overflow raises error 6, not precision loss.
        var host = new SandboxedVbsHost();
        using var session = VbsSession.Create(
            "Function E\n  E = 2000000000 + 2000000000\nEnd Function", host);
        var ex = Assert.Throws<VbsRuntimeException>(() => session.Call("E"));
        Assert.Equal(6, ex.Number);
    }

    [Fact]
    public void SingleRoundTripsExactly()
    {
        float[] samples = { 0.1f, 1e-30f, 3.4028235E38f, -12345.678f, float.Epsilon };
        foreach (float f in samples)
        {
            var v = VbsVariant.Of(f);
            Assert.Equal(VbVarType.Single, v.Type);
            Assert.Equal(f, v.AsSingle());
            // bitwise round trip through the raw payload
            var back = VbsVariant.Of(v.AsSingle());
            Assert.Equal(v.Raw, back.Raw);
        }
        // Single arithmetic returns Single
        Assert.Equal(VbVarType.Single, Eval("CSng(0.5) * CSng(2.5)").Type);
    }

    [Fact]
    public void DoubleRoundTripsExactly()
    {
        foreach (double d in new[] { 0.1, 1e300, -12345.6789, double.MaxValue })
        {
            var v = VbsVariant.Of(d);
            Assert.Equal(VbVarType.Double, v.Type);
            Assert.Equal(d, v.AsDouble());
            Assert.Equal(d, v.RawDouble);
        }
    }

    [Fact]
    public void LongBoundaryValuesSurvive()
    {
        // values near Int32 boundaries keep exact Long identity
        Assert.Equal(int.MaxValue, VbsVariant.Of((long)int.MaxValue).AsInt32());
        Assert.Equal(int.MinValue, VbsVariant.Of((long)int.MinValue).AsInt32());
        // script-visible: 2^31-1 stays Long
        var v = Eval("2147483646 + 1");
        Assert.Equal(VbVarType.Long, v.Type);
        Assert.Equal(int.MaxValue, v.AsInt32());
    }

    [Fact]
    public void BooleanIsInline()
    {
        var t = VbsVariant.Of(true);
        var f = VbsVariant.Of(false);
        Assert.Equal(VbVarType.Boolean, t.Type);
        Assert.True(t.AsBoolean());
        Assert.False(f.AsBoolean());
        // Boolean in arithmetic reads as -1/0
        Assert.Equal(-1L, t.IntegralValue());
        Assert.Equal(0L, f.IntegralValue());
        Assert.Equal(-1.0, t.ToDoubleMath());
    }

    [Fact]
    public void EmptyAndNullAndNothingAreDistinct()
    {
        Assert.Equal(VbVarType.Empty, default(VbsVariant).Type);
        Assert.Equal(VbVarType.Null, VbsVariant.Null.Type);
        Assert.Equal(VbVarType.Object, VbsVariant.Nothing.Type);
        Assert.Null(VbsVariant.Nothing.AsObject());
        // Empty is falsy, Null is falsy, Nothing compares by identity
        Assert.False(default(VbsVariant).IsConditionTrue());
        Assert.False(VbsVariant.Null.IsConditionTrue());
        Assert.True(VbsOps.IsOp(VbsVariant.Nothing, VbsVariant.Nothing).AsBoolean());
    }

    [Fact]
    public void NumbersDoNotAllocateBoxedPayloads()
    {
        // The box field is only observable through the boxed subtypes; the
        // invariant we can test: constructing/using numeric variants must
        // not allocate (verified by allocation delta over many operations).
        long before = GC.GetAllocatedBytesForCurrentThread();
        VbsVariant acc = VbsVariant.Of((short)0);
        for (int i = 0; i < 100_000; i++)
        {
            var a = VbsVariant.Of((short)i);
            var b = VbsVariant.Of((long)i);
            acc = VbsOps.Add(a, b);
            acc = VbsOps.Compare(acc, b, "<");
            acc = VbsVariant.Of(i * 0.5);
        }
        long delta = GC.GetAllocatedBytesForCurrentThread() - before;
        // Before the unboxing change this loop allocated ~5 MB of boxed
        // payloads; now it must be far under 1 MB (loop machinery only).
        Assert.True(delta < 1_000_000, $"numeric ops allocated {delta} bytes");
        _ = acc;
    }

    [Fact]
    public void SubtypeVisibleThroughVarTypeAndTypeName()
    {
        Assert.Equal(2, Eval("5").VarTypeOf());
        Assert.Equal(3, Eval("70000").VarTypeOf());
        Assert.Equal(5, Eval("1.5").VarTypeOf());
        Assert.Equal(4, Eval("CSng(1.5)").VarTypeOf());
        Assert.Equal(11, Eval("True").VarTypeOf());
        Assert.Equal(8, Eval("\"x\"").VarTypeOf());
        Assert.Equal("Integer", Eval("5").TypeNameOf());
        Assert.Equal("Long", Eval("70000").TypeNameOf());
        Assert.Equal("Double", Eval("1.5").TypeNameOf());
        Assert.Equal("Single", Eval("CSng(1.5)").TypeNameOf());
        Assert.Equal("Boolean", Eval("True").TypeNameOf());
    }

    [Fact]
    public void CurrencyStaysCurrency()
    {
        var v = Eval("CCur(\"1.25\") + CCur(\"2.50\")");
        Assert.Equal(VbVarType.Currency, v.Type);
        Assert.Equal(3.75m, v.AsDecimal());
    }

    [Fact]
    public void IntegralCompareUsesExactLongMath()
    {
        // VBScript Longs are 32-bit, so double rounding could never bite in
        // script-visible values; this pins the fast path's exactness anyway.
        long a = int.MaxValue - 1L, b = int.MaxValue;
        var va = VbsVariant.Of(a);
        var vb = VbsVariant.Of(b);
        Assert.True(VbsOps.Compare(vb, va, ">").AsBoolean());
        Assert.False(VbsOps.Compare(vb, va, "=").AsBoolean());
        Assert.True(VbsOps.Compare(va, vb, "<").AsBoolean());
        // mixed with Empty (0)
        Assert.True(VbsOps.Compare(va, default, ">").AsBoolean());
    }
}
