using System;
using System.Collections.Generic;

namespace OneYaml.Documents;

/// <summary>
/// What reading a document through its aliases has cost so far. Each alias is charged once, the first time any read
/// follows it, at everything it stands for, so a program may read it again for ever and no order of calls reads more
/// than one budget for each document of the stream, or one for the whole stream where the limits say its documents
/// share it. It belongs to one state of the text and is dropped when the text
/// changes. Reads may run on several threads, so every use is locked.
/// </summary>
internal sealed class AliasReads
{
    private const long Cap = 1L << 60;

    [ThreadStatic]
    private static long t_nodesSized;

    // The cost of anchored nodes, worked out when an alias to one is first followed.
    // Inner is the source text of the targets of the aliases inside the node.
    private readonly Dictionary<int, (long Nodes, long Bytes, long Inner)> _costs = [];
    private ulong[] _paid = [];
    private ulong[] _paidSource = [];

    // What each document of the stream has been charged.
    private (long Nodes, long Bytes, long Source)[] _spent = [];

    // Scratch for working out costs, kept so that many small anchors allocate nothing each.
    private readonly Stack<int> _pending = new();
    private readonly List<int> _found = [];
    private readonly List<(int Node, int End, long Nodes, long Bytes, long Inner)> _open = [];

    /// <summary>How many nodes were looked at to work out costs on this thread; a test reads it.</summary>
    internal static long NodesSizedOnThisThread => t_nodesSized;

    /// <summary>Charges an alias, unless it was charged before.</summary>
    public void Pay(DocState s, int alias, int target, YamlLimits limits)
    {
        lock (_costs)
        {
            if (IsPaid(ref _paid, s, alias))
            {
                return;
            }

            (long nodes, long bytes) = CostOf(s, target);
            int document = DocumentOf(s, alias);
            ref (long Nodes, long Bytes, long Source) spent = ref _spent[document];
            long nodeBudget = limits.AliasNodeBudget(s.NodeCount);
            long byteBudget = limits.AliasByteBudget(s.Length) - s.DeclaredTagBytes;
            // Where the documents share the budget, what this one may count comes from the count they keep.
            bool fits = s.SharedBy(limits) is { } use
                ? use.TryRaise(s, limits, document, spent.Nodes + nodes, spent.Bytes + bytes)
                : nodes <= nodeBudget - spent.Nodes && bytes <= byteBudget - spent.Bytes;
            if (!fits)
            {
                throw Refused(s, alias, limits);
            }

            spent.Nodes += nodes;
            spent.Bytes += bytes;
            _paid[alias >> 6] |= 1UL << (alias & 63);
        }
    }

    /// <summary>
    /// Charges for handing out source text that was reached through an alias: once for each alias, the source of what
    /// it stands for, comments included, to a count of its own with the same limit. Source text is not part of the
    /// other count, so a document that loads can always be read.
    /// </summary>
    public void PaySource(DocState s, int alias, YamlLimits limits)
    {
        lock (_costs)
        {
            if (IsPaid(ref _paidSource, s, alias))
            {
                return;
            }

            var read = AliasBudget.Copying(limits);
            int target = s.Follow(alias, ref read);
            _ = CostOf(s, target);
            long source = Math.Min(s.N(target).End - s.PropStart(target) + _costs[target].Inner, Cap);
            int document = DocumentOf(s, alias);
            ref (long Nodes, long Bytes, long Source) spent = ref _spent[document];
            bool fits = s.SharedBy(limits) is { } use
                ? use.TryRaiseSource(s, limits, document, spent.Source + source)
                : source <= limits.AliasByteBudget(s.Length) - spent.Source;
            if (!fits)
            {
                throw Refused(s, alias, limits);
            }

            spent.Source += source;
            _paidSource[alias >> 6] |= 1UL << (alias & 63);
        }
    }

    private static bool IsPaid(ref ulong[] marks, DocState s, int alias)
    {
        if (marks.Length == 0)
        {
            marks = new ulong[(s.NodeCount / 64) + 1];
        }

        return (marks[alias >> 6] & (1UL << (alias & 63))) != 0;
    }

    // Which document the node stands in, with the counts of the documents made on first use.
    private int DocumentOf(DocState s, int node)
    {
        if (_spent.Length == 0)
        {
            _spent = new (long, long, long)[s.DocCount];
        }

        return s.DocumentOf(node);
    }

    private static YamlException Refused(DocState s, int alias, YamlLimits limits) =>
        YamlException.Located(YamlErrorCategory.Limit, limits.AliasBudgetMessage("Expanding the aliases"), s.Text, s.NodeH(alias).Start).AsAliasBudget();

    /// <summary>What a node stands for once the aliases inside it are written out: nodes and bytes.</summary>
    public (long Nodes, long Bytes) CostOf(DocState s, int target)
    {
        lock (_costs)
        {
            if (_costs.TryGetValue(target, out (long Nodes, long Bytes, long Inner) known))
            {
                return (known.Nodes, known.Bytes);
            }

            s.SettleNodes();

            // Aliases inside a node may name nodes whose cost is not known yet; those come first, without recursion.
            _pending.Clear();
            _pending.Push(target);
            while (_pending.Count > 0)
            {
                int node = _pending.Peek();
                if (!_costs.ContainsKey(node))
                {
                    if (PushUnknown(s, node))
                    {
                        continue;
                    }

                    Sum(s, node);
                }

                _pending.Pop();
            }

            (long nodes, long bytes, _) = _costs[target];
            return (nodes, bytes);
        }
    }

    // Pushes the targets inside the node whose costs are not known, the first in the text on top: it cannot need one
    // that stands later, so no node is looked through again for each level of nesting.
    private bool PushUnknown(DocState s, int node)
    {
        _found.Clear();
        int end = node + s.Node(node).Size;
        for (int i = node; i < end; i++)
        {
            ref readonly CstNode n = ref s.Node(i);
            t_nodesSized++;
            if (_costs.ContainsKey(i))
            {
                i += n.Size - 1;
            }
            else if (n.Kind == NodeKind.Alias)
            {
                int t = n.UnchargedTarget;
                if (t >= i || t + s.Node(t).Size > i)
                {
                    throw YamlException.At(YamlErrorCategory.Syntax, "The alias refers to an anchor that is not defined before it.", s.Text, n.Start);
                }

                if (!_costs.ContainsKey(t))
                {
                    _found.Add(t);
                }
            }
        }

        for (int i = _found.Count - 1; i >= 0; i--)
        {
            _pending.Push(_found[i]);
        }

        return _found.Count > 0;
    }

    // Adds up a node whose aliases all have known costs, and keeps the cost of every anchored node passed on the way.
    private void Sum(DocState s, int root)
    {
        _open.Clear();
        int end = root + s.Node(root).Size;
        for (int i = root; i < end; i++)
        {
            ref readonly CstNode n = ref s.Node(i);
            t_nodesSized++;
            (long Nodes, long Bytes, long Inner) cost;
            if (_costs.TryGetValue(i, out (long, long, long) known))
            {
                cost = known;
                i += n.Size - 1;
            }
            else if (n.Kind == NodeKind.Alias)
            {
                int target = n.UnchargedTarget;
                (long nodes, long bytes, long inner) = _costs[target];
                cost = (nodes, bytes, Math.Min(s.N(target).End - s.PropStart(target) + inner, Cap));
            }
            else if (n.Kind is NodeKind.Mapping or NodeKind.Sequence && n.Size > 1)
            {
                _open.Add((i, i + n.Size, 1, s.NodeCost(i), 0));
                continue;
            }
            else
            {
                cost = (1, s.NodeCost(i), 0);
                Keep(s, root, i, cost);
            }

            // The node is complete: add it to its parent, and close every collection that ends with it.
            while (_open.Count > 0)
            {
                (int node, int last, long nodes, long bytes, long inner) = _open[^1];
                nodes = Math.Min(nodes + cost.Nodes, Cap);
                bytes = Math.Min(bytes + cost.Bytes, Cap);
                inner = Math.Min(inner + cost.Inner, Cap);
                if (i + 1 < last)
                {
                    _open[^1] = (node, last, nodes, bytes, inner);
                    break;
                }

                _open.RemoveAt(_open.Count - 1);
                cost = (nodes, bytes, inner);
                Keep(s, root, node, cost);
            }
        }
    }

    private void Keep(DocState s, int root, int node, (long, long, long) cost)
    {
        if (node == root || (s.Node(node).Flags & NodeFlags.HasAliases) != 0)
        {
            _costs[node] = cost;
        }
    }
}
