using System;
using System.Buffers;

namespace OneYaml.Documents;

/// <summary>A growable byte buffer on pooled arrays, used for the text of an edit and for output.</summary>
internal sealed class ByteBuffer : IBufferWriter<byte>, IDisposable
{
    private byte[] _array;
    private int _count;

    public ByteBuffer(int capacity = 256)
    {
        _array = ArrayPool<byte>.Shared.Rent(Math.Max(capacity, 16));
    }

    public int Count => _count;

    public ReadOnlySpan<byte> WrittenSpan => _array.AsSpan(0, _count);

    public byte[] Array => _array;

    public void Advance(int count) => _count += count;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _array.AsMemory(_count);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _array.AsSpan(_count);
    }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        Ensure(bytes.Length);
        bytes.CopyTo(_array.AsSpan(_count));
        _count += bytes.Length;
    }

    public void Write(byte b)
    {
        Ensure(1);
        _array[_count++] = b;
    }

    public void WriteSpaces(int n)
    {
        if (n <= 0)
        {
            return;
        }

        // Inside an edit this counts against the budget before the space is made.
        EditBudget.Indentation(n);
        Ensure(n);
        _array.AsSpan(_count, n).Fill((byte)' ');
        _count += n;
    }

    public void WriteAscii(string s)
    {
        Ensure(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            _array[_count++] = (byte)s[i];
        }
    }

    public void Truncate(int count) => _count = count;

    private void Ensure(int extra)
    {
        if (extra < 1)
        {
            extra = 1;
        }

        if (_array.Length - _count >= extra)
        {
            return;
        }

        long needed = (long)_count + extra;
        if (needed > System.Array.MaxLength)
        {
            throw new YamlException("The text is larger than the largest buffer the runtime can hold.", YamlErrorCategory.Limit, 0, 0, 0);
        }

        byte[] bigger = ArrayPool<byte>.Shared.Rent((int)Math.Min(Math.Max((long)_array.Length * 2, needed), System.Array.MaxLength));
        Buffer.BlockCopy(_array, 0, bigger, 0, _count);
        ArrayPool<byte>.Shared.Return(_array);
        _array = bigger;
    }

    public void Dispose()
    {
        byte[] a = _array;
        _array = [];
        if (a.Length != 0)
        {
            ArrayPool<byte>.Shared.Return(a);
        }
    }
}

/// <summary>
/// The budget of the edit or patch that is running on this thread. What it copies is counted against it, and so is the
/// indentation it writes: a value written at a deeper place grows by the depth on every line.
/// </summary>
internal static class EditBudget
{
    [ThreadStatic]
    private static bool t_active;

    /// <summary>The running edit's budget; a patch keeps one for all its operations.</summary>
    [ThreadStatic]
    public static AliasBudget Current;

    /// <summary>Starts the budget of an edit. Inside another edit this changes nothing, so a patch keeps its own.</summary>
    public static Scope Enter(DocState state, YamlLimits limits, int document = -1)
    {
        if (t_active)
        {
            return default;
        }

        Current = new AliasBudget(state, limits, document);
        t_active = true;
        return new Scope(true, document < 0 ? null : state.SharedBy(limits), document, Current.Left);
    }

    /// <summary>Counts indentation that is about to be written. Outside an edit there is nothing to count against.</summary>
    public static void Indentation(long bytes)
    {
        if (t_active)
        {
            Current.ChargeIndentation(bytes);
        }
    }

    public readonly struct Scope(bool started, SharedUse? use, int document, (long Nodes, long Bytes) granted) : IDisposable
    {
        /// <summary>Records what the finished edit counted, where the documents share the budget.</summary>
        public void Done()
        {
            use?.Raise(document, granted.Nodes - Current.Left.Nodes, granted.Bytes - Current.Left.Bytes);
        }

        public void Dispose()
        {
            if (started)
            {
                t_active = false;
                Current = default;
            }
        }
    }
}

/// <summary>
/// Charges the alias nodes and bytes a read expands against the limits. A read that follows an
/// alias adds the size of what the alias stands for; the budget is per operation.
/// </summary>
internal struct AliasBudget
{
    private long _nodes;
    private long _bytes;
    private readonly bool _shared;

    /// <summary>What is left, in nodes and bytes.</summary>
    public readonly (long Nodes, long Bytes) Left => (_nodes, _bytes);
    private readonly YamlLimits _limits;

    private enum Mode : byte
    {
        // One operation's own count: every alias it follows costs again.
        Operation,

        // Reading a document: the count is the document's, and an alias costs once.
        Reading,

        // A copy, which counts every node as it writes it, so following an alias adds nothing.
        Copying,
    }

    private readonly Mode _mode;

    private AliasBudget(YamlLimits limits, Mode mode)
    {
        _limits = limits;
        _mode = mode;
    }

    /// <summary>The budget of a read: what it follows is charged to the document, once for each alias.</summary>
    public static AliasBudget Reading(YamlLimits limits) => new(limits, Mode.Reading);

    /// <summary>For a copy that charges each node with <see cref="ChargeCopied"/> as it goes.</summary>
    public static AliasBudget Copying(YamlLimits limits) => new(limits, Mode.Copying);

    /// <summary>The budget of one edit, patch or copy.</summary>
    /// <param name="state">The document.</param>
    /// <param name="limits">The limits.</param>
    /// <param name="document">The document it works on, when its count belongs to a budget the documents share; -1 otherwise.</param>
    public AliasBudget(DocState state, YamlLimits limits, int document = -1)
    {
        _limits = limits;
        _nodes = limits.AliasNodeBudget(state.NodeCount);
        _bytes = limits.AliasByteBudget(state.Length) - state.DeclaredTagBytes;
        if (document >= 0 && state.SharedBy(limits) is { } use)
        {
            (_nodes, _bytes) = use.Grant(state, limits, document);
            _shared = true;
        }
    }

    /// <summary>
    /// Charges for one node written into a copy: the node itself and the bytes of its text. Copies count
    /// whether or not an alias stood behind them, so that repeated copies of a value, and values that
    /// expand through aliases, are bounded by the same budget.
    /// </summary>
    /// <param name="state">The document.</param>
    /// <param name="node">The node being copied.</param>
    /// <param name="viaAlias">Whether the node is reached through an alias, which changes the wording of the refusal.</param>
    public void ChargeCopied(DocState state, int node, bool viaAlias)
    {
        _nodes--;
        _bytes -= state.NodeCost(node);
        if (_nodes < 0 || _bytes < 0)
        {
            YamlException error = YamlException.Located(
                YamlErrorCategory.Limit,
                viaAlias ? _limits.AliasBudgetMessage("Expanding the aliases", perCall: !_shared) : "The patch copies more than the configured limit." + Named(),
                state.Text,
                state.NodeH(node).Start);
            throw viaAlias ? error.AsAliasBudget() : error;
        }
    }

    // Says which settings the budget comes from, the way the serializer's own limit errors do.
    private readonly string Named() =>
        $" YamlLimits: AliasNodeFactor {_limits.AliasNodeFactor}, AliasNodeFloor {_limits.AliasNodeFloor}, AliasByteFactor {_limits.AliasByteFactor}, AliasByteFloor {_limits.AliasByteFloor}."
        + (_shared ? " All documents of a file share this budget; to read more, raise AliasNodeFloor or AliasByteFloor." : "");

    /// <summary>Charges for indentation that an edit is about to write.</summary>
    /// <param name="bytes">The number of spaces.</param>
    public void ChargeIndentation(long bytes)
    {
        _bytes -= bytes;
        if (_bytes < 0)
        {
            throw new YamlException(_limits.AliasBudgetMessage("Indenting the written values", perCall: !_shared), YamlErrorCategory.Limit, 0, 0, -1).AsAliasBudget();
        }
    }

    /// <summary>
    /// Charges for following an alias: the full cost of its target, the target's own tag and anchor included, with the
    /// aliases inside it written out. Only <see cref="DocState.Follow"/> calls this.
    /// </summary>
    /// <param name="state">The document.</param>
    /// <param name="alias">The alias node.</param>
    /// <param name="target">The node it refers to.</param>
    public void Charge(DocState state, int alias, int target)
    {
        if (_mode == Mode.Reading)
        {
            state.Reads.Pay(state, alias, target, _limits);
            return;
        }

        if (_mode == Mode.Copying)
        {
            return;
        }

        (long nodes, long bytes) = state.Reads.CostOf(state, target);

        // Compared before it is taken off, so a caller that carries on after a refusal cannot wrap the count around.
        if (nodes > _nodes || bytes > _bytes)
        {
            throw YamlException.Located(YamlErrorCategory.Limit, _limits.AliasBudgetMessage("Expanding the aliases", perCall: !_shared), state.Text, state.NodeH(alias).Start).AsAliasBudget();
        }

        _nodes -= nodes;
        _bytes -= bytes;
    }
}
