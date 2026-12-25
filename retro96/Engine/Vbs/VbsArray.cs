using System;
using System.Collections.Generic;

namespace Retro96.Engine.Vbs;

/// <summary>
/// VBScript 5 array: 0-based (LBound always 0), 1..60 dimensions, row-major
/// storage. Fixed arrays come from `Dim a(5)` (6 elements); dynamic arrays
/// from `Dim a()` + `ReDim`. Erase clears fixed arrays and deallocates
/// dynamic ones. ReDim Preserve may only change the LAST dimension.
/// </summary>
public sealed class VbsArray
{
    private const int MaxDimensions = 60;

    private int[] _lengths = Array.Empty<int>();
    private VbsVariant[] _elements = Array.Empty<VbsVariant>();

    public bool IsDynamic { get; private set; }
    public bool Erased { get; private set; }
    public int Rank => _lengths.Length;

    private VbsArray() { }

    /// <summary>Dynamic, unallocated (`Dim a()` — usable only after ReDim).</summary>
    public static VbsArray Unallocated() => new() { IsDynamic = true, Erased = true };

    public static VbsArray Allocate(bool dynamic, params int[] lengths)
    {
        ArgumentNullException.ThrowIfNull(lengths);

        if (lengths.Length == 0 || lengths.Length > MaxDimensions)
            throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                "Subscript out of range");

        long total = 1;
        try
        {
            checked
            {
                foreach (int n in lengths)
                {
                    if (n < 0)
                        throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                            "Subscript out of range");
                    total *= n;
                    if (total > int.MaxValue)
                        throw new VbsRuntimeException(VbsErrorNumbers.OutOfMemory,
                            "Out of memory");
                }
            }
        }
        catch (OverflowException)
        {
            throw new VbsRuntimeException(VbsErrorNumbers.OutOfMemory,
                "Out of memory");
        }

        return new VbsArray
        {
            IsDynamic = dynamic,
            Erased = false,
            _lengths = (int[])lengths.Clone(),
            _elements = new VbsVariant[(int)total]
        };
    }

    public int GetLength(int dim)
    {
        if (Erased || dim < 0 || dim >= Rank)
            throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                "Subscript out of range");
        return _lengths[dim];
    }

    public VbsVariant Get(int[] indices)
    {
        Validate(indices);
        return _elements[Linear(indices)];
    }

    public void Set(int[] indices, VbsVariant value)
    {
        Validate(indices);
        _elements[Linear(indices)] = value;
    }

    /// <summary>Cell view of one element — ByRef parameters passed as array
    /// elements alias this, so `arr(0)` reads the new value while the callee
    /// is still running (VBScript passes the element's storage, not a copy).</summary>
    public VbsCell CellAt(int[] indices)
    {
        Validate(indices);
        return new VbsArrayCell(this, (int[])indices.Clone());
    }

    /// <summary>For Each order (row-major).</summary>
    public IEnumerable<VbsVariant> Elements()
    {
        if (Erased) yield break;
        foreach (var e in _elements) yield return e;
    }

    /// <summary>Erase: fixed → reset every element; dynamic → deallocate.</summary>
    public void Erase()
    {
        if (IsDynamic)
        {
            Erased = true;
            _lengths = Array.Empty<int>();
            _elements = Array.Empty<VbsVariant>();
        }
        else
        {
            Array.Clear(_elements, 0, _elements.Length);
        }
    }

    /// <summary>ReDim without Preserve — fresh contents, still dynamic.</summary>
    public VbsArray Redim(int[] newLengths)
    {
        ArgumentNullException.ThrowIfNull(newLengths);
        if (!IsDynamic)
            throw new VbsRuntimeException(VbsErrorNumbers.ArrayIsFixedOrLocked,
                "This array is fixed or temporarily locked");
        return Allocate(true, newLengths);
    }

    /// <summary>ReDim Preserve — only the last dimension may change (error 10).</summary>
    public VbsArray RedimPreserve(int[] newLengths)
    {
        ArgumentNullException.ThrowIfNull(newLengths);
        if (!IsDynamic)
            throw new VbsRuntimeException(VbsErrorNumbers.ArrayIsFixedOrLocked,
                "This array is fixed or temporarily locked");
        if (Erased)
            return Allocate(true, newLengths);
        if (newLengths.Length != Rank)
            throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                "Subscript out of range");

        for (int d = 0; d < Rank - 1; d++)
        {
            if (newLengths[d] != _lengths[d])
                throw new VbsRuntimeException(VbsErrorNumbers.ArrayIsFixedOrLocked,
                    "This array is fixed or temporarily locked");
        }

        var result = Allocate(true, newLengths);

        long oldLast = _lengths[^1];
        long newLast = newLengths[^1];
        long rows = 1;
        try
        {
            checked
            {
                for (int d = 0; d < Rank - 1; d++)
                    rows *= _lengths[d];

                long copy = Math.Min(oldLast, newLast);
                for (long row = 0; row < rows; row++)
                {
                    long oldBase = row * oldLast;
                    long newBase = row * newLast;
                    for (long i = 0; i < copy; i++)
                        result._elements[newBase + i] = _elements[oldBase + i];
                }
            }
        }
        catch (OverflowException)
        {
            throw new VbsRuntimeException(VbsErrorNumbers.OutOfMemory,
                "Out of memory");
        }

        return result;
    }

    private void Validate(int[] indices)
    {
        ArgumentNullException.ThrowIfNull(indices);

        if (Erased || Rank == 0 || indices.Length != Rank)
            throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                "Subscript out of range");

        for (int dim = 0; dim < indices.Length; dim++)
        {
            int i = indices[dim];
            if (i < 0 || i >= _lengths[dim])
                throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                    "Subscript out of range");
        }
    }

    private int Linear(int[] indices)
    {
        long linear = indices[0];
        for (int d = 1; d < Rank; d++)
        {
            linear = linear * _lengths[d] + indices[d];
        }

        if (linear < 0 || linear >= _elements.Length)
            throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                "Subscript out of range");

        return (int)linear;
    }
}
