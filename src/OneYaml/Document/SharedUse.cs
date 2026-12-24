using System;

namespace OneYaml.Documents;

/// <summary>
/// What the documents of one stream have used of a budget they share. A document counts as the most any one read,
/// patch or copy of it has counted, so doing one of them again adds nothing; the stream counts as the sum over its
/// documents. It outlives edits of the text. Every use is locked.
///
/// The budget comes from <see cref="DocState.GivenNodes"/> and <see cref="DocState.GivenLength"/>, and a document
/// may always count as much as it has counted before.
/// </summary>
internal sealed class SharedUse(int documents)
{
    private readonly (long Nodes, long Bytes, long Source)[] _largest = new (long, long, long)[documents];
    private long _nodes;
    private long _bytes;
    private long _source;

    /// <summary>
    /// How much one operation on a document may count: what the other documents leave of the budget, and never less
    /// than the document has counted before.
    /// </summary>
    public (long Nodes, long Bytes) Grant(DocState s, YamlLimits limits, int document)
    {
        lock (_largest)
        {
            (long nodes, long bytes, _) = _largest[document];
            return (
                Math.Max(nodes, limits.AliasNodeBudget(s.GivenNodes) - (_nodes - nodes)),
                Math.Max(bytes, limits.AliasByteBudget(s.GivenLength) - s.DeclaredTagBytes - (_bytes - bytes)));
        }
    }

    /// <summary>
    /// Records what one operation on a document counted. False, with nothing recorded, when that is more than
    /// <see cref="Grant"/> allows by now: others may have drawn on the budget since the operation began.
    /// </summary>
    public bool TryRaise(DocState s, YamlLimits limits, int document, long nodes, long bytes)
    {
        lock (_largest)
        {
            (long nodeGrant, long byteGrant) = Grant(s, limits, document);
            if (nodes > nodeGrant || bytes > byteGrant)
            {
                return false;
            }

            Raise(document, nodes, bytes);
            return true;
        }
    }

    /// <summary>
    /// Records an edit's count without checking it: the edit had the document to itself and stayed inside what it
    /// was granted, and it has already happened.
    /// </summary>
    public void Raise(int document, long nodes, long bytes)
    {
        lock (_largest)
        {
            ref (long Nodes, long Bytes, long Source) largest = ref _largest[document];
            if (nodes > largest.Nodes)
            {
                _nodes = Sum(_nodes, nodes - largest.Nodes);
                largest.Nodes = nodes;
            }

            if (bytes > largest.Bytes)
            {
                _bytes = Sum(_bytes, bytes - largest.Bytes);
                largest.Bytes = bytes;
            }
        }
    }

    /// <summary>The same for source text handed out through aliases, which has a count of its own.</summary>
    public bool TryRaiseSource(DocState s, YamlLimits limits, int document, long source)
    {
        lock (_largest)
        {
            ref (long Nodes, long Bytes, long Source) largest = ref _largest[document];
            if (source > largest.Source)
            {
                if (source > limits.AliasByteBudget(s.GivenLength) - (_source - largest.Source))
                {
                    return false;
                }

                _source = Sum(_source, source - largest.Source);
                largest.Source = source;
            }

            return true;
        }
    }

    // Sums stop at the largest number: lifted limits let the counts grow past it.
    private static long Sum(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;
}
