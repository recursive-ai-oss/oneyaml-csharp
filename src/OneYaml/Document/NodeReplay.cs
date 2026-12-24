using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using OneYaml.Parsing;
using OneYaml.Schema;

namespace OneYaml.Documents;

/// <summary>
/// Records a node of a document as the events the binder's reader delivers, so that binding a node
/// runs the same code, with the same limits and the same error positions, as binding the text it came from.
/// Aliases are not expanded here: each alias becomes an event that names a segment of the tape holding
/// the anchored node once, and the reader expands it when it is read and charges the budget.
/// </summary>
internal static class NodeReplay
{

    /// <summary>Binds a node with the converters of a type, as the serializer binds the text of that node.</summary>
    /// <typeparam name="T">The type to read.</typeparam>
    /// <param name="s">The document.</param>
    /// <param name="node">The node.</param>
    /// <param name="info">The metadata for <typeparamref name="T"/>.</param>
    /// <param name="documentLimits">The limits the document was opened with. The read keeps the stricter of these and the limits of the metadata, however the metadata was made.</param>
    /// <param name="paid">Whether the node was reached through an alias, which paid for everything below it.</param>
    /// <param name="quiet">Whether the caller catches the error and carries on, so it need not carry a line, a column or a path.</param>
    /// <returns>The value.</returns>
    public static T? Bind<T>(DocState s, int node, YamlTypeInfo<T> info, YamlLimits documentLimits, bool paid, bool quiet = false)
    {
        YamlSerializerOptions options = info.Options;
        options.MakeReadOnly();

        // A plain object target shares the value of an anchor between its aliases, as the serializer does for
        // text, when every anchor the aliases name lies inside the node.
        int count = 0;
        AnchorBook? shared = info.ConverterBase is GenericConverter ? RecordShared(s, node, out count) : null;
        bool share = shared is not null;
        AnchorBook book = shared ?? Record(s, node, out count);
        var reader = new Utf8YamlReader(s.Text, options, book, count, expandAliases: !share, limits: documentLimits, declaredTagBytes: s.DeclaredTagBytes);
        if (!paid && s.AliasCount > 0)
        {
            reader.PayDocument(s, documentLimits);
        }

        reader.QuietErrors = quiet;
        try
        {
            // Parsing counted the declared tags under the document's limits; the options may be stricter. Where the
            // documents share the budget, it is worked out from what the file and the program gave it.
            YamlLimits limits = YamlLimits.Stricter(documentLimits, options.Limits);
            SharedUse? use = s.SharedBy(limits);
            if (s.DeclaredTagBytes > limits.AliasByteBudget(use is null ? s.Length : s.GivenLength))
            {
                throw YamlException.Located(YamlErrorCategory.Limit, limits.AliasBudgetMessage("Writing out the tags"), s.Text, s.Node(node).Start).AsAliasBudget();
            }

            // Documents that share a budget are bound one at a time: each binding may count what the others have left.
            int document = 0;
            (long Nodes, long Bytes) start = default;
            if (use is not null)
            {
                document = s.DocumentOf(node);
                (long nodes, long bytes) = use.Grant(s, limits, document);

                // The reader refuses past the budgets it works out for itself, so its counts start where what is left
                // of those is what this document may count. The node budget grows with the whole file from the start.
                start = (limits.AliasNodeBudget(s.NodeCount) - nodes, limits.AliasByteBudget(s.Length) - s.DeclaredTagBytes - bytes);
                reader.StartFrom(start.Nodes, start.Bytes, s.NodeCount);
            }

            reader.BeginReplay();
            T? value = info.Converter.ReadValue(ref reader, options);
            reader.EndReplay();
            if (use is not null && !use.TryRaise(s, limits, document, reader.ChargedNodes - start.Nodes, reader.ChargedBytes - start.Bytes))
            {
                throw reader.BudgetSpent();
            }

            return value;
        }
        catch (YamlException e) when (reader.Locate(e) || YamlException.Tag(e, options.SourceName))
        {
            throw;
        }
        finally
        {
            reader.Dispose();
        }
    }

    /// <summary>The content span of a scalar node: what the decoder reads.</summary>
    /// <param name="s">The document.</param>
    /// <param name="n">A scalar node.</param>
    /// <param name="start">Where the content starts.</param>
    /// <param name="end">Where it ends.</param>
    public static void ContentOf(DocState s, in CstNode n, out int start, out int end)
    {
        if ((n.Flags & NodeFlags.Empty) != 0)
        {
            start = end = n.Aux;
            return;
        }

        switch ((ScalarStyle)n.Style)
        {
            case ScalarStyle.SingleQuoted:
            case ScalarStyle.DoubleQuoted:
                start = n.Start + 1;
                end = n.End - 1;
                return;
            case ScalarStyle.Literal:
            case ScalarStyle.Folded:
                end = n.End;
                start = Math.Min(DocState.BodyStart(s.Text, n.Start), end);
                return;
            default:
                start = n.Start;
                end = n.End;
                return;
        }
    }

    /// <summary>Records the subtree of a node.</summary>
    /// <param name="s">The document.</param>
    /// <param name="root">The node to record.</param>
    /// <param name="rootCount">The number of events of the node itself, which come first on the tape.</param>
    /// <returns>A book holding the tape and the anchored segments; its tape goes back to the pool when the reader that takes it is disposed.</returns>
    public static AnchorBook Record(DocState s, int root, out int rootCount)
    {
        var book = AnchorBook.ForDocument();
        book.Tape = ArrayPool<TapeEvent>.Shared.Rent(Math.Max(16, Math.Min(s.Node(root).Size * 2 + 2, 1 << 16)));
        var closes = new CloseStack();
        Dictionary<int, int>? entryOf = null;
        List<int>? targets = null;
        try
        {
            RecordRange(s, book, ref closes, root, ref entryOf, ref targets);
            rootCount = book.TapeCount;
            for (int e = 0; targets is not null && e < targets.Count; e++)
            {
                int t = targets[e];
                book.Entries[e].TapeStart = book.TapeCount;
                RecordRange(s, book, ref closes, t, ref entryOf, ref targets);
                book.Entries[e].TapeEnd = book.TapeCount;
            }

            return book;
        }
        catch
        {
            book.ReturnBuffers();
            throw;
        }
        finally
        {
            closes.Dispose();
        }
    }

    /// <summary>
    /// Records a node with its aliases left as aliases, for a reader that does not expand them: an anchored
    /// node carries its entry, and each alias names the entry of its anchor.
    /// </summary>
    /// <param name="s">The document.</param>
    /// <param name="root">The node to record.</param>
    /// <param name="rootCount">The number of events recorded.</param>
    /// <returns>The book, or <see langword="null"/> when an alias names an anchor outside the node (the caller expands instead).</returns>
    public static AnchorBook? RecordShared(DocState s, int root, out int rootCount)
    {
        rootCount = 0;
        int end = root + s.Node(root).Size;
        bool any = false;
        for (int i = root; i < end; i++)
        {
            ref readonly CstNode n = ref s.Node(i);
            if (n.Kind != NodeKind.Alias)
            {
                continue;
            }

            int target = n.UnchargedTarget;
            if (target < root || target + s.Node(target).Size > i)
            {
                return null;
            }

            any = true;
        }

        if (!any)
        {
            return null;
        }

        AliasReads reads = s.Reads;
        var book = AnchorBook.ForDocument();
        book.Tape = ArrayPool<TapeEvent>.Shared.Rent(Math.Max(16, Math.Min(s.Node(root).Size * 2 + 2, 1 << 16)));
        var closes = new CloseStack();
        Dictionary<int, int> entryOf = [];
        try
        {
            for (int i = root; i < end; i++)
            {
                while (closes.Count > 0 && closes.EndOf(closes.Count - 1) <= i)
                {
                    Emit(book, EndEvent(s, closes.Pop()));
                }

                ref readonly CstNode n = ref s.Node(i);
                if (n.Kind == NodeKind.Alias)
                {
                    Emit(book, new TapeEvent { Type = YamlTokenType.Alias, Start = n.Start, End = n.End, ContentStart = i, Alias = entryOf[n.UnchargedTarget] });
                    continue;
                }

                TapeEvent e = n.Kind == NodeKind.Scalar
                    ? ScalarEvent(book, s, i, in n)
                    : new TapeEvent
                    {
                        Type = n.Kind == NodeKind.Mapping ? YamlTokenType.MappingStart : YamlTokenType.SequenceStart,
                        Tag = s.TagClassOf(i),
                        TagRef = TagRefOf(book, s, i),
                        Start = n.Start,
                        End = n.Start,
                    };
                if ((n.Flags & NodeFlags.HasAliases) != 0)
                {
                    int entry = book.Count++;
                    if (entry == book.Entries.Length)
                    {
                        Array.Resize(ref book.Entries, Math.Max(4, book.Entries.Length * 2));
                    }

                    book.Entries[entry] = new AnchorEntry
                    {
                        TapeStart = book.TapeCount,
                        TapeEnd = book.TapeCount + 1,
                        IsScalar = n.Kind == NodeKind.Scalar,
                    };
                    (book.Entries[entry].Nodes, book.Entries[entry].Bytes) = reads.CostOf(s, i);
                    entryOf[i] = entry;
                    e.Anchor = entry + 1;
                }

                Emit(book, e);
                if (n.Kind != NodeKind.Scalar)
                {
                    closes.Push(i, i + n.Size);
                }
            }

            while (closes.Count > 0)
            {
                Emit(book, EndEvent(s, closes.Pop()));
            }

            rootCount = book.TapeCount;
            return book;
        }
        catch
        {
            book.ReturnBuffers();
            throw;
        }
        finally
        {
            closes.Dispose();
        }
    }

    private static void RecordRange(
        DocState s,
        AnchorBook book,
        ref CloseStack closes,
        int first,
        ref Dictionary<int, int>? entryOf,
        ref List<int>? targets)
    {
        int end = first + s.Node(first).Size;
        int baseHeight = closes.Count;
        for (int i = first; i < end; i++)
        {
            while (closes.Count > baseHeight && closes.EndOf(closes.Count - 1) <= i)
            {
                Emit(book, EndEvent(s, closes.Pop()));
            }

            ref readonly CstNode n = ref s.Node(i);
            switch (n.Kind)
            {
                case NodeKind.Alias:
                    {
                        int target = n.UnchargedTarget;
                        if (target >= i || target + s.Node(target).Size > i)
                        {
                            throw YamlException.At(YamlErrorCategory.Syntax, "The alias refers to an anchor that is not defined before it.", s.Text, n.Start);
                        }

                        entryOf ??= [];
                        targets ??= [];
                        if (!entryOf.TryGetValue(target, out int entry))
                        {
                            entry = book.Count++;
                            if (entry == book.Entries.Length)
                            {
                                Array.Resize(ref book.Entries, Math.Max(4, book.Entries.Length * 2));
                            }

                            book.Entries[entry] = new AnchorEntry();
                            (book.Entries[entry].Nodes, book.Entries[entry].Bytes) = s.Reads.CostOf(s, target);
                            entryOf[target] = entry;
                            targets.Add(target);
                        }

                        Emit(book, new TapeEvent { Type = YamlTokenType.Alias, Start = n.Start, End = n.End, ContentStart = i, Alias = entry });
                        break;
                    }

                case NodeKind.Scalar:
                    Emit(book, ScalarEvent(book, s, i, in n));
                    break;
                default:
                    Emit(book, new TapeEvent
                    {
                        Type = n.Kind == NodeKind.Mapping ? YamlTokenType.MappingStart : YamlTokenType.SequenceStart,
                        Tag = s.TagClassOf(i),
                        TagRef = TagRefOf(book, s, i),
                        Start = n.Start,
                        End = n.Start,
                    });
                    closes.Push(i, i + n.Size);
                    break;
            }
        }

        while (closes.Count > baseHeight)
        {
            Emit(book, EndEvent(s, closes.Pop()));
        }
    }

    // Records the node's full tag on the book so the reader can report it as it does for text. Zero when untagged.
    private static int TagRefOf(AnchorBook book, DocState s, int node)
    {
        if (!s.HasTag(node))
        {
            return 0;
        }

        if (!s.TryTagParts(node, out int start, out int length, out int ps, out int pl, out int ss, out int sl))
        {
            return 0;
        }

        // Only offsets are kept: the full tag is built when the reader is asked for it.
        List<TagRecord> tags = book.Tags ??= [];
        tags.Add(new TagRecord(start, length, ps, pl, ss, sl));
        return tags.Count;
    }

    private static TapeEvent ScalarEvent(AnchorBook book, DocState s, int index, in CstNode n)
    {
        ContentOf(s, in n, out int cs, out int ce);
        bool empty = (n.Flags & NodeFlags.Empty) != 0;
        bool block = (ScalarStyle)n.Style is ScalarStyle.Literal or ScalarStyle.Folded;
        int start = empty ? n.Aux : n.Start;
        return new TapeEvent
        {
            Type = YamlTokenType.Scalar,
            Style = (ScalarStyle)n.Style,
            Tag = s.TagClassOf(index),
            TagRef = TagRefOf(book, s, index),
            Chomping = block ? (Chomping)n.Chomp : default,
            Escaped = (n.Flags & NodeFlags.Escaped) != 0,
            Start = start,
            End = empty ? start : n.End,
            ContentStart = cs,
            ContentEnd = ce,
            BlockIndent = block ? n.Aux : 0,
        };
    }

    private static TapeEvent EndEvent(DocState s, int collection)
    {
        ref readonly CstNode n = ref s.Node(collection);
        return new TapeEvent
        {
            Type = n.Kind == NodeKind.Mapping ? YamlTokenType.MappingEnd : YamlTokenType.SequenceEnd,
            Start = n.Aux,
            End = Math.Max(n.End, n.Aux),
        };
    }

    private static void Emit(AnchorBook book, in TapeEvent e)
    {
        if (book.TapeCount == book.Tape.Length)
        {
            TapeEvent[] bigger = ArrayPool<TapeEvent>.Shared.Rent(book.Tape.Length * 2);
            Array.Copy(book.Tape, bigger, book.TapeCount);
            ArrayPool<TapeEvent>.Shared.Return(book.Tape);
            book.Tape = bigger;
        }

        book.Tape[book.TapeCount++] = e;
    }

    // Open collections as pairs of (node, index after its subtree), on a pooled array.
    private struct CloseStack : IDisposable
    {
        private int[] _items;
        private int _count;

        public readonly int Count => _count;

        public void Push(int node, int end)
        {
            _items ??= ArrayPool<int>.Shared.Rent(32);
            if ((_count * 2) + 2 > _items.Length)
            {
                int[] bigger = ArrayPool<int>.Shared.Rent(_items.Length * 2);
                Array.Copy(_items, bigger, _count * 2);
                ArrayPool<int>.Shared.Return(_items);
                _items = bigger;
            }

            _items[_count * 2] = node;
            _items[(_count * 2) + 1] = end;
            _count++;
        }

        public readonly int EndOf(int level) => _items[(level * 2) + 1];

        public int Pop() => _items[--_count * 2];

        public void Dispose()
        {
            if (_items is not null)
            {
                ArrayPool<int>.Shared.Return(_items);
                _items = null!;
            }
        }
    }
}
