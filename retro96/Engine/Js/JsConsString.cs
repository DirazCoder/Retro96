using System;

namespace Retro96.Engine.Js;

/// <summary>
/// V8-style rope (cons-string) for JavaScript string concatenation.
///
/// <para>The interpreter's Add built every <c>a + b</c> result as a fresh
/// flat string — an O(left+right) copy on every <c>+=</c>, quadratic for
/// the era's incremental string building. When the combined length is over
/// <see cref="RopeThreshold"/> characters the concat instead allocates one
/// of these nodes holding (Left, Right, Length) in O(1); no character is
/// copied until the value is MATERIALIZED.</para>
///
/// <para>Flattening is strictly ITERATIVE (an explicit scratch stack, never
/// recursion — a 60k-deep left-leaning rope from <c>s += 'x'</c> loops
/// must not overflow the real stack), walks the left spine pushing right
/// subtrees, fills the result in one shot through
/// <c>string.Create</c>(Length) — exactly one allocation, no builder
/// churn — and caches the flattened string on the node so every later
/// materialization is a field read. Materialization happens exactly where
/// the old engine allocated anyway: GetString()/ToJsString(), charAt/
/// indexOf/equality, regex, and the DOM/native boundaries all flatten
/// through the same payload helper.</para>
///
/// <para>Length stays O(1) (the stored field) so <c>s.length</c> in a loop
/// never flattens. Nodes are immutable; a rope never shares a node with a
/// different logical value, so caching is sound.</para>
/// </summary>
public sealed class JsConsString
{
    /// <summary>Only concat results longer than this become ropes — short
    /// joins cost more in node overhead than the copy they avoid (V8 uses
    /// the same 16-character cutoff for ConsString creation).</summary>
    public const int RopeThreshold = 16;

    /// <summary>string or JsConsString — never null.</summary>
    public readonly object Left;
    /// <summary>string or JsConsString — never null.</summary>
    public readonly object Right;
    public readonly int Length;

    private string? _flat;

    /// <summary>Scratch stack for the iterative flatten walk, reused per
    /// thread — flattening allocates nothing except the result string.
    /// The walk is not reentrant (it never calls back into Flatten), and
    /// rope trees are immutable, so a shared per-thread stack is safe.</summary>
    [ThreadStatic] private static object[]? _walkStack;

    public JsConsString(object left, object right, int length)
    {
        Left = left;
        Right = right;
        Length = length;
    }

    /// <summary>The flattened string, computed iteratively on first use and
    /// cached on the node.</summary>
    public string Flatten()
    {
        var cached = _flat;
        if (cached is not null) return cached;

        var flat = string.Create(Length, this, static (chars, state) =>
        {
            var stack = _walkStack ??= new object[16];
            int depth = 0, pos = 0;
            object node = state;
            while (true)
            {
                // walk the left spine, pushing right subtrees
                while (node is JsConsString cons)
                {
                    if (cons._flat is { } pre)
                    {
                        // a sub-rope flattened earlier: copy it wholesale
                        pre.CopyTo(chars[pos..]);
                        pos += pre.Length;
                        goto pop;
                    }
                    if (depth == stack.Length)
                    {
                        Array.Resize(ref stack, depth * 2);
                        _walkStack = stack;
                    }
                    stack[depth++] = cons.Right;
                    node = cons.Left;
                }
                if (node is string s && s.Length > 0)
                {
                    s.CopyTo(chars[pos..]);
                    pos += s.Length;
                }
                if (depth == 0) break;
                pop:
                if (depth == 0) break;
                node = stack[--depth];
            }
        });

        _flat = flat;
        return flat;
    }

    /// <summary>The character at <paramref name="index"/> without
    /// flattening the whole rope (walks leaves until the index). Callers
    /// must have bounds-checked.</summary>
    public char CharAt(int index)
    {
        object node = this;
        var stack = _walkStack ??= new object[16];
        int depth = 0;
        while (true)
        {
            while (node is JsConsString cons)
            {
                if (cons._flat is { } pre)
                {
                    if (index < pre.Length) return pre[index];
                    index -= pre.Length;
                    goto pop;
                }
                if (depth == stack.Length)
                {
                    Array.Resize(ref stack, depth * 2);
                    _walkStack = stack;
                }
                stack[depth++] = cons.Right;
                node = cons.Left;
            }
            if (node is string s)
            {
                if (index < s.Length) return s[index];
                index -= s.Length;
            }
            if (depth == 0) break;
            pop:
            if (depth == 0) break;
            node = stack[--depth];
        }
        return '\0';   // unreachable for a bounds-checked index
    }

    /// <summary>Materialize the range [start, start+count) as ONE new flat
    /// string — substring/slice/substr on a rope never pay for a full
    /// flatten first. Callers must have clamped to [0, Length].</summary>
    public string Slice(int start, int count)
    {
        if (start == 0 && count == Length)
            return Flatten();   // and cache the flat form on the node
        return string.Create(count, (this, start), static (chars, state) =>
        {
            var (rope, skip) = state;
            var stack = _walkStack ??= new object[16];
            int depth = 0, pos = 0;
            object node = rope;
            while (true)
            {
                while (node is JsConsString cons)
                {
                    if (cons._flat is { } pre)
                    {
                        AppendLeaf(chars, pre, ref pos, ref skip);
                        goto pop;
                    }
                    if (depth == stack.Length)
                    {
                        Array.Resize(ref stack, depth * 2);
                        _walkStack = stack;
                    }
                    stack[depth++] = cons.Right;
                    node = cons.Left;
                }
                if (node is string s)
                    AppendLeaf(chars, s, ref pos, ref skip);
                if (depth == 0) break;
                pop:
                if (depth == 0) break;
                node = stack[--depth];
            }
        });
    }

    /// <summary>Copy the part of <paramref name="leaf"/> inside the window
    /// [skip, ∞) into chars at pos, advancing both.</summary>
    private static void AppendLeaf(Span<char> chars, string leaf, ref int pos, ref int skip)
    {
        int len = leaf.Length;
        if (skip >= len) { skip -= len; return; }   // leaf entirely before the window
        int take = Math.Min(len - skip, chars.Length - pos);
        if (take > 0)
            leaf.AsSpan(skip, take).CopyTo(chars[pos..]);
        pos += take;
        skip = 0;
    }

    public override string ToString() => Flatten();
}
