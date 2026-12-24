using System;
using OneYaml.Emitting;
using OneYaml.Parsing;
using OneYaml.Schema;

namespace OneYaml.Documents;

internal static partial class Editor
{
    /// <summary>Finds the line break, indentation step and sequence offset new text near a node should copy.</summary>
    private static Layout DetectLayout(DocState s, int near)
    {
        string nl = s.BreakNear(s.NodeH(near).Start);
        int scope = s.NodeS(near).Kind == NodeKind.Mapping ? near : s.NodeS(near).Parent;
        if (scope >= 0 && s.NodeS(scope).Kind != NodeKind.Mapping)
        {
            scope = -1;
        }

        // What the layout is worked out from does not change while edits leave collections alone, so a layout that was
        // costly to work out is remembered and the next edits reuse it.
        if (s.TryGetLayoutMemo(scope, out int knownStep, out int knownSeq))
        {
            if (DocState.VerifyCaches)
            {
                long counted = EditWork.LayoutSteps;
                FindIndentation(s, scope, out int freshStep, out int freshSeq);
                EditWork.LayoutSteps = counted;
                if (freshStep != knownStep || freshSeq != knownSeq)
                {
                    throw new InvalidOperationException($"The remembered layout ({knownStep}, {knownSeq}) differs from the one worked out again ({freshStep}, {freshSeq}).");
                }
            }

            return new Layout(nl, knownStep, knownSeq, s.EditMode);
        }

        long steps = FindIndentation(s, scope, out int step, out int seqOff);
        if (steps >= DocState.LayoutMinSteps)
        {
            s.StoreLayoutMemo(scope, step, seqOff);
        }

        return new Layout(nl, step, seqOff, s.EditMode);
    }

    // The indentation of nested mappings and the offset of sequences under a key, taken from the mapping the edit is in
    // (when it is one) and then from the first mappings of the document that show them.
    private static long FindIndentation(DocState s, int scope, out int step, out int seqOff)
    {
        step = 0;
        seqOff = -1;
        long seen = 0;
        if (scope >= 0)
        {
            Probe(s, scope, ref step, ref seqOff);
            seen += s.NodeS(scope).Count / 2;
            if (step == 0)
            {
                step = EnclosingStep(s, scope);
            }
        }

        int i = 0;
        for (; i < s.NodeCount && (step == 0 || seqOff < 0); i++)
        {
            if (s.NodeS(i).Kind == NodeKind.Mapping && !s.NodeS(i).IsFlow)
            {
                Probe(s, i, ref step, ref seqOff);
                seen += s.NodeS(i).Count / 2;
            }
        }

        EditWork.LayoutSteps += seen + i;
        if (step == 0)
        {
            step = 2;
        }

        if (seqOff < 0)
        {
            seqOff = step;
        }

        return seen + i;
    }

    // The step of the nearest block mapping, from the mapping out, that sits on its own lines under a key: how far its
    // entries are indented under that key. A mapping that is a sequence item has no such key, so the search goes on
    // outward. Returns 0 when no enclosing mapping gives a step (the new key is in the root mapping).
    private static int EnclosingStep(DocState s, int map)
    {
        for (int m = map; m >= 0; m = s.NodeS(m).Parent)
        {
            ref readonly CstNode n = ref s.NodeH(m);
            int parent = n.Parent;
            if (n.Kind != NodeKind.Mapping || n.IsFlow || (n.Flags & (NodeFlags.IsKey | NodeFlags.Pair)) != 0 || parent < 0
                || s.NodeS(parent).Kind != NodeKind.Mapping || s.NodeS(parent).IsFlow || !s.StartsLine(n.Start))
            {
                continue;
            }

            int key = s.PrevSibling(m);
            int step = s.Column(n.Start) - s.Column(s.EntryStart(key));
            if (step > 0)
            {
                return step;
            }
        }

        return 0;
    }

    // A flow collection takes only the line break from its surroundings, so the document is not searched
    // for indentation it would not use.
    private static Layout FlowOrDetect(DocState s, int near)
        => s.NodeS(near).IsFlow ? new Layout(s.BreakNear(s.NodeH(near).Start), 2, 2, s.EditMode) : DetectLayout(s, near);

    // Looks at the entries of one block mapping for a nested block collection on its own lines.
    private static void Probe(DocState s, int map, ref int step, ref int seqOff)
    {
        int c = map + 1;
        int pairs = s.NodeS(map).Count / 2;
        for (int p = 0; p < pairs; p++)
        {
            int k = c;
            int v = c + s.NodeS(k).Size;
            ref readonly CstNode vn = ref s.NodeH(v);
            if (vn.Kind is NodeKind.Mapping or NodeKind.Sequence && !vn.IsFlow && s.StartsLine(vn.Start))
            {
                int keyCol = s.Column(s.EntryStart(k));
                int col = s.Column(vn.Start);
                if (vn.Kind == NodeKind.Mapping && step == 0 && col > keyCol)
                {
                    step = col - keyCol;
                }
                else if (vn.Kind == NodeKind.Sequence && seqOff < 0 && col >= keyCol)
                {
                    seqOff = col - keyCol;
                }
            }

            c = v + vn.Size;
        }
    }

    private static int LastChild(DocState s, int collection) => s.LastChildOf(collection);

    private static DocState InsertAt(DocState s, YamlLimits limits, int pos, ByteBuffer text, string nl)
    {
        using var final = new ByteBuffer(text.Count + 8);
        ValueWriter.WriteWithBreaks(text.WrittenSpan, nl, final);
        return Commit(s, limits, pos, pos, final);
    }

    // Text for a new last line: if the text ends without a line break, the new line starts with one instead.
    // When the text ends in a block scalar whose last line had no break, the new break would become part of its
    // value, so the scalar's header is switched to strip to keep the value as it was.
    private static DocState AppendLines(DocState s, YamlLimits limits, int pos, ByteBuffer lines, string nl, int container = -1)
    {
        ReadOnlySpan<byte> src = s.Text;
        bool noBreak = pos == s.Length && (pos == 0 || !DocState.IsBreak(src[pos - 1]));
        using var text = new ByteBuffer(lines.Count + 2);
        if (noBreak && pos > 0)
        {
            text.Write((byte)'\n');
            text.Write(lines.WrittenSpan.Slice(0, lines.Count - 1));
        }
        else
        {
            text.Write(lines.WrittenSpan);
        }

        if (noBreak && pos > 0 && container >= 0 && TrailingBlockHeader(s, container, out int hStart, out int hEnd))
        {
            using var final = new ByteBuffer(text.Count + 8);
            final.Write((byte)'-');
            ValueWriter.WriteWithBreaks(text.WrittenSpan, nl, final);
            Span<TextEdit> two = [new TextEdit(hStart, hEnd, 0, 1), new TextEdit(pos, pos, 1, final.Count - 1)];
            return DocState.Rebuild(s, two, final.WrittenSpan, limits);
        }

        return InsertAt(s, limits, pos, text, nl);
    }

    // The last value under a node, when it is a literal or folded scalar that does not strip and whose text
    // runs to the end of the stream without a break: where its chomping indicator is (hStart == hEnd) or goes.
    private static bool TrailingBlockHeader(DocState s, int node, out int hStart, out int hEnd)
    {
        hStart = hEnd = 0;
        int n = node;
        while (true)
        {
            while (s.NodeS(n).Kind != NodeKind.Scalar)
            {
                if (s.NodeS(n).Count == 0)
                {
                    return false;
                }

                n = LastChild(s, n);
            }

            if ((s.NodeS(n).Flags & NodeFlags.Bare) == 0)
            {
                break;
            }

            // An explicit key with no value at all: the key's text is what ends the stream, and a key that is
            // itself a collection ends in its own last value.
            n = s.PrevSibling(n);
        }

        ref readonly CstNode sc = ref s.NodeH(n);
        if (!IsBlockScalar(sc) || (Chomping)sc.Chomp == Chomping.Strip)
        {
            return false;
        }

        ReadOnlySpan<byte> src = s.Text;
        int lineStart = src.LastIndexOfAny((byte)'\n', (byte)'\r') + 1;
        if (lineStart <= sc.Start || src.Slice(lineStart).IndexOfAnyExcept((byte)' ') < 0)
        {
            // The header line is the last line (empty body), or the last line is only blanks.
            return false;
        }

        int i = sc.Start + 1;
        hStart = -1;
        while (i < src.Length && i < sc.Start + 4 && src[i] is (byte)'+' or (byte)'-' or (>= (byte)'1' and <= (byte)'9'))
        {
            if (src[i] == (byte)'+')
            {
                hStart = i;
            }

            i++;
        }

        if (hStart >= 0)
        {
            hEnd = hStart + 1;
        }
        else
        {
            hStart = hEnd = i;
        }

        return true;
    }

    /// <summary>Adds a member at the end of a mapping.</summary>
    /// <param name="s">The current state.</param>
    /// <param name="limits">Limits for the new state.</param>
    /// <param name="map">A mapping node.</param>
    /// <param name="key">The key's text, UTF-8.</param>
    /// <param name="v">The member's value.</param>
    /// <returns>The next state.</returns>
    public static DocState AddMember(DocState s, YamlLimits limits, int map, byte[] key, ValueTree v)
    {
        using var budget = EditBudget.Enter(s, limits);
        EditTrace? trace = s.Trace;
        if (trace is null)
        {
            return AddMemberCore(s, limits, map, key, v);
        }

        int oldSize = s.NodeS(map).Size;
        int before = trace.Count;
        DocState next = AddMemberCore(s, limits, map, key, v);
        if (trace.Count == before)
        {
            trace.Add(new NodeEdit(NodeEditKind.Insert, map + oldSize, 0, next.NodeS(map).Size - oldSize));
        }

        return next;
    }

    private static DocState AddMemberCore(DocState s, YamlLimits limits, int map, byte[] key, ValueTree v)
    {
        ref readonly CstNode m = ref s.NodeH(map);
        if ((m.Flags & NodeFlags.Pair) != 0)
        {
            throw Fail(YamlErrorCategory.PatchPath, "A key cannot be added to a pair inside a flow sequence.", s, map);
        }

        Layout lay = FlowOrDetect(s, map);
        int lastVal = m.Count > 0 ? LastChild(s, map) : -1;
        int lastKey = lastVal >= 0 ? s.PrevSibling(lastVal) : -1;
        ScalarWriteStyle keyPref = SiblingStyle(s, lastKey);
        ScalarWriteStyle valPref = v.IsScalar ? SiblingStyle(s, lastVal) : ScalarWriteStyle.Plain;
        if (m.IsFlow)
        {
            return AddFlow(s, limits, map, lay, key, v, keyPref, valPref);
        }

        ValueTree tree = ValueTree.Wrap(key, v);
        using var lines = new ByteBuffer();
        int col = s.Column(s.EntryStart(map + 1));
        ValueWriter.WriteBlock(lines, tree, 0, col, false, lay, keyPref, valPref);
        return AppendLines(s, limits, s.PastLine(m.End), lines, lay.Nl, map);
    }

    /// <summary>Inserts an item into a sequence.</summary>
    /// <param name="s">The current state.</param>
    /// <param name="limits">Limits for the new state.</param>
    /// <param name="seq">A sequence node.</param>
    /// <param name="index">Where the item goes: 0 to the item count (the count appends).</param>
    /// <param name="v">The item.</param>
    /// <returns>The next state.</returns>
    public static DocState InsertItem(DocState s, YamlLimits limits, int seq, int index, ValueTree v)
    {
        using var budget = EditBudget.Enter(s, limits);
        EditTrace? trace = s.Trace;
        if (trace is null)
        {
            return InsertItemCore(s, limits, seq, index, v);
        }

        int oldSize = s.NodeS(seq).Size;
        int at = index >= 0 && index < s.NodeS(seq).Count ? s.ChildAt(seq, index) : seq + oldSize;
        int before = trace.Count;
        DocState next = InsertItemCore(s, limits, seq, index, v);
        if (trace.Count == before)
        {
            trace.Add(new NodeEdit(NodeEditKind.Insert, at, 0, next.NodeS(seq).Size - oldSize));
        }

        return next;
    }

    private static DocState InsertItemCore(DocState s, YamlLimits limits, int seq, int index, ValueTree v)
    {
        ref readonly CstNode q = ref s.NodeH(seq);
        int count = q.Count;
        if (index < 0 || index > count)
        {
            throw Fail(YamlErrorCategory.PatchPath, "The index is outside the sequence.", s, seq);
        }

        if ((q.Flags & NodeFlags.Pair) != 0)
        {
            throw Fail(YamlErrorCategory.PatchPath, "An item cannot be added to a pair inside a flow sequence.", s, seq);
        }

        Layout lay = FlowOrDetect(s, seq);
        if (q.IsFlow)
        {
            return AddFlow(s, limits, seq, lay, null, v, ScalarWriteStyle.Plain, index > 0 && v.IsScalar ? SiblingStyle(s, s.ChildAt(seq, index - 1)) : (count > 0 && v.IsScalar ? SiblingStyle(s, seq + 1) : ScalarWriteStyle.Plain), index);
        }

        ValueTree tree = ValueTree.Wrap(null, v);
        using var lines = new ByteBuffer();
        if (index == count)
        {
            ScalarWriteStyle pref = v.IsScalar ? SiblingStyle(s, LastChild(s, seq)) : ScalarWriteStyle.Plain;
            ValueWriter.WriteBlock(lines, tree, 0, s.Column(q.Start), false, lay, ScalarWriteStyle.Plain, pref);
            return AppendLines(s, limits, s.PastLine(q.End), lines, lay.Nl, seq);
        }

        int item = s.ChildAt(seq, index);
        int prev = index > 0 ? s.ChildAt(seq, index - 1) : -1;
        int dash = s.DashOf(item, prev);
        int dashCol = s.Column(dash);
        ScalarWriteStyle p = v.IsScalar ? SiblingStyle(s, prev >= 0 ? prev : item) : ScalarWriteStyle.Plain;
        if (s.StartsLine(dash))
        {
            ValueWriter.WriteBlock(lines, tree, 0, dashCol, false, lay, ScalarWriteStyle.Plain, p);
            return InsertAt(s, limits, s.OwnedCommentsStart(s.LineStart(dash)), lines, lay.Nl);
        }

        // The dash follows another indicator on its line ("- - a"): the new item takes its place and the old one moves down.
        ValueWriter.WriteBlock(lines, tree, 0, dashCol, true, lay, ScalarWriteStyle.Plain, p);
        lines.WriteSpaces(dashCol);
        return InsertAt(s, limits, dash, lines, lay.Nl);
    }

    private static DocState AddFlow(DocState s, YamlLimits limits, int coll, Layout lay, byte[]? key, ValueTree v, ScalarWriteStyle keyPref, ScalarWriteStyle valPref, int index = -1)
    {
        ref readonly CstNode c = ref s.NodeH(coll);
        using var text = new ByteBuffer();
        if (key is not null)
        {
            var kn = new VNode { Kind = VKind.Scalar, Scalar = ScalarKind.String, Size = 1, Text = key };
            ValueWriter.WriteKey(text, kn, keyPref, EmitContext.FlowKey, 0, 0, lay.Mode);
            text.Write(": "u8);
        }

        if (v.IsScalar)
        {
            ValueWriter.WriteScalar(text, v[0], valPref, EmitContext.FlowValue, 0, 0, lay.Mode);
        }
        else
        {
            ValueWriter.WriteFlow(text, v, 0, lay.Mode);
        }

        int count = c.Count;
        if (count == 0)
        {
            using var whole = new ByteBuffer();
            ValueWriter.WriteWithBreaks(text.WrittenSpan, lay.Nl, whole);
            return Commit(s, limits, c.Start + 1, c.End - 1, whole);
        }

        bool map = c.Kind == NodeKind.Mapping;
        int entries = map ? count / 2 : count;
        int at = index < 0 ? entries : index;
        using var edit = new ByteBuffer();
        int pos;
        if (at >= entries)
        {
            int last = LastChild(s, coll);
            pos = s.NodeH(last).End;
            if (TryAppendAfterComment(s, limits, last, map, text.WrittenSpan, lay.Nl, out DocState? appended))
            {
                return appended!;
            }

            edit.Write(", "u8);
            edit.Write(text.WrittenSpan);
        }
        else
        {
            int first = map ? s.ChildAt(coll, at * 2) : s.ChildAt(coll, at);
            pos = s.PropStart(first);
            edit.Write(text.WrittenSpan);
            edit.Write(", "u8);
        }

        using var final = new ByteBuffer(edit.Count + 8);
        ValueWriter.WriteWithBreaks(edit.WrittenSpan, lay.Nl, final);
        return Commit(s, limits, pos, pos, final);
    }

    // The last item of a flow collection is on a line of its own and ends with a comment: the new item
    // goes on the next line, after the comment, in the same column. The last item gets its comma, and the
    // new one a comma of its own only if the last had one.
    private static bool TryAppendAfterComment(DocState s, YamlLimits limits, int last, bool map, ReadOnlySpan<byte> item, string nl, out DocState? next)
    {
        next = null;
        ReadOnlySpan<byte> src = s.Text;
        int end = s.NodeH(last).End;
        int entryAt = map ? s.EntryStart(s.PrevSibling(last)) : s.PropStart(last);
        if (!s.StartsLine(entryAt))
        {
            return false;
        }

        int p = end;
        while (p < src.Length && src[p] == (byte)' ')
        {
            p++;
        }

        bool comma = p < src.Length && src[p] == (byte)',';
        if (comma)
        {
            p++;
            while (p < src.Length && src[p] == (byte)' ')
            {
                p++;
            }
        }

        if (p >= src.Length || src[p] != (byte)'#' || !s.IsCommentAt(p))
        {
            return false;
        }

        int lineEnd = s.LineBreakAt(p);
        using var text = new ByteBuffer(item.Length + 16);
        if (!comma)
        {
            text.Write((byte)',');
        }

        text.Write(src.Slice(end, lineEnd - end));
        text.Write((byte)'\n');
        text.WriteSpaces(s.Column(entryAt));
        text.Write(item);
        if (comma)
        {
            text.Write((byte)',');
        }

        using var final = new ByteBuffer(text.Count + 8);
        ValueWriter.WriteWithBreaks(text.WrittenSpan, nl, final);
        next = Commit(s, limits, end, lineEnd, final);
        return true;
    }

    private static bool IsBlockScalar(in CstNode n)
        => n.Kind == NodeKind.Scalar && (ScalarStyle)n.Style is ScalarStyle.Literal or ScalarStyle.Folded;

    // The end of the comment-only lines from pos on (blank lines between them included) that are indented
    // at least to column, and of the blank lines with more blanks than that; pos itself when there are none.
    private static int CommentLinesEnd(ReadOnlySpan<byte> src, int pos, int column)
    {
        int end = pos;
        int p = pos;
        while (p < src.Length)
        {
            int p0 = p;
            int q = p;
            while (q < src.Length && src[q] is (byte)' ' or (byte)'\t')
            {
                q++;
            }

            if (q < src.Length && src[q] == (byte)'#' && q - p >= column)
            {
                int e = src.Slice(q).IndexOfAny((byte)'\n', (byte)'\r');
                q = e < 0 ? src.Length : q + e;
                end = q < src.Length ? q + (src[q] == (byte)'\r' && q + 1 < src.Length && src[q + 1] == (byte)'\n' ? 2 : 1) : q;
                p = end;
            }
            else if (q < src.Length && src[q] is (byte)'\n' or (byte)'\r')
            {
                p = q + (src[q] == (byte)'\r' && q + 1 < src.Length && src[q + 1] == (byte)'\n' ? 2 : 1);
                if (q - p0 > column)
                {
                    // Blanks beyond the scalar's indentation would be read as part of its text.
                    end = p;
                }
            }
            else
            {
                if (q >= src.Length && q - p0 > column)
                {
                    // The last line has only blanks, more than the scalar's indentation, and no line break.
                    end = q;
                }

                break;
            }
        }

        return end;
    }

    private static bool IsKeepBlock(in CstNode n)
        => n.Kind == NodeKind.Scalar && (ScalarStyle)n.Style is ScalarStyle.Literal or ScalarStyle.Folded && (Chomping)n.Chomp == Chomping.Keep;

    /// <summary>Removes an entry: a mapping value with its key, or a sequence item.</summary>
    /// <param name="s">The current state.</param>
    /// <param name="limits">Limits for the new state.</param>
    /// <param name="node">The value or item to remove.</param>
    /// <returns>The next state.</returns>
    public static DocState Remove(DocState s, YamlLimits limits, int node)
    {
        EditTrace? trace = s.Trace;
        if (trace is null)
        {
            return RemoveCore(s, limits, node);
        }

        int parent = s.NodeS(node).Parent;
        int first = parent >= 0 && s.NodeS(parent).Kind == NodeKind.Mapping ? s.PrevSibling(node) : node;
        int after = s.After(node);
        int before = trace.Count;
        DocState next = RemoveCore(s, limits, node);
        if (trace.Count == before)
        {
            trace.Add(new NodeEdit(NodeEditKind.Remove, first, after - first, 0));
        }

        return next;
    }

    private static DocState RemoveCore(DocState s, YamlLimits limits, int node)
    {
        int parent = s.NodeS(node).Parent;
        if (parent < 0)
        {
            throw Fail(YamlErrorCategory.PatchInvalid, "The root of a document cannot be removed.", s, node);
        }

        ref readonly CstNode p = ref s.NodeH(parent);
        if ((p.Flags & NodeFlags.Pair) != 0 && p.Count == 2)
        {
            // The only entry of a single pair in a flow sequence: the item stays, as an empty mapping.
            CheckAnchorsFree(s, s.PrevSibling(node), s.After(node) - s.PrevSibling(node), -1);
            return Replace(s, limits, parent, ValueTree.Empty(true));
        }

        if ((p.Flags & NodeFlags.Pair) != 0)
        {
            throw Fail(YamlErrorCategory.PatchPath, "An entry of a pair inside a flow sequence cannot be removed on its own.", s, node);
        }

        bool map = p.Kind == NodeKind.Mapping;
        int first = map ? s.PrevSibling(node) : node;
        CheckAnchorsFree(s, first, s.After(node) - first, -1);
        if (p.Count == (map ? 2 : 1))
        {
            // The last entry goes: the collection stays, empty.
            return Replace(s, limits, parent, ValueTree.Empty(map));
        }

        ReadOnlySpan<byte> src = s.Text;
        string nl = s.BreakNear(s.NodeH(node).Start);
        int end = s.NodeH(node).End;
        int prevEntry = s.PrevSibling(first);
        int nextEntry = s.After(node) < s.After(parent) ? s.After(node) : -1;
        if (p.IsFlow)
        {
            int from;
            int to;
            int entryAt = map ? s.FlowEntryStart(first) : s.PropStart(first);
            int after = end;
            while (after < src.Length && src[after] == (byte)' ')
            {
                after++;
            }

            bool ownComma = false;
            if (after < src.Length && src[after] == (byte)',')
            {
                ownComma = true;
                after++;
                while (after < src.Length && src[after] == (byte)' ')
                {
                    after++;
                }
            }

            // Without a comma of its own an entry that is not the last one is separated from the next by the
            // comma at the start of the next line; taking its line alone would leave that comma first.
            // The last entry without a comma of its own may have a trailing comma on a later line; the lines alone
            // would go and leave that comma behind the previous entry's.
            bool commaLater = !ownComma && nextEntry < 0 && DocState.SkipTrivia(src, after) is int t && t < src.Length && src[t] == (byte)',';
            if (s.StartsLine(entryAt) && !commaLater && (ownComma || nextEntry < 0) && (after >= src.Length || DocState.IsBreak(src[after]) || (src[after] == (byte)'#' && s.IsCommentAt(after))))
            {
                // The item has its lines to itself, its own comment included: they go, and nothing else moves.
                using var lines = new ByteBuffer(1);
                return Commit(s, limits, s.OwnedCommentsStart(s.LineStart(entryAt)), s.PastLine(after), lines);
            }

            if (prevEntry < 0)
            {
                // Each entry's own "?" goes with it or stays with it: cutting from one entry's start to the next one's
                // leaves exactly one indicator in front of the next key.
                from = entryAt;
                to = map ? s.FlowEntryStart(nextEntry) : s.PropStart(nextEntry);
            }
            else
            {
                from = s.NodeH(prevEntry).End;
                to = end;
            }

            using var empty = new ByteBuffer(1);
            if (prevEntry < 0 && (from == 0 || DocState.IsBreak(src[from - 1])) && StartsDocumentMarker(src, to))
            {
                // The next item would begin a line with "---" or "...", which ends the document. A space keeps it inside.
                empty.Write((byte)' ');
            }

            return Commit(s, limits, from, to, empty);
        }

        int entryStart = map ? s.EntryStart(first) : s.DashOf(node, prevEntry);
        // The text that ends right before this entry. A key with no value has an empty value node after it; the
        // key's own text is what ends there.
        int before = first - 1;
        if (map && before > 0 && (s.NodeS(before).Flags & NodeFlags.Empty) != 0 && (s.NodeS(before - 1).Flags & NodeFlags.IsKey) != 0)
        {
            before--;
        }

        int start;
        int stop;
        if (s.StartsLine(entryStart))
        {
            start = s.OwnedCommentsStart(s.LineStart(entryStart));
            stop = s.PastLine(end);
            if (before >= 0 && IsKeepBlock(s.NodeH(before)))
            {
                // A kept block scalar ends right before this entry. The blank lines after the entry would
                // join it and become part of its value, so they go with the entry.
                stop = BlankLinesEnd(src, stop);
            }

            if (before >= 0 && IsBlockScalar(s.NodeH(before)))
            {
                // A block scalar ends right before this entry. Comment lines after the entry that are indented
                // as deep as its lines would be read as text of the scalar, so they go with the entry.
                stop = CommentLinesEnd(src, stop, s.NodeH(before).Aux);
                stop = TabLinesEnd(src, stop);
                while (IsKeepBlock(s.NodeH(before)))
                {
                    // Blank and comment lines may alternate. Blank lines that lead up to the end of the text stay as
                    // they are; ones that lead up to another entry would join the kept scalar.
                    int seen = stop;
                    int blanksEnd = BlankLinesEnd(src, stop);
                    if (blanksEnd < src.Length)
                    {
                        stop = blanksEnd;
                    }

                    stop = CommentLinesEnd(src, stop, s.NodeH(before).Aux);
                    if (stop == seen)
                    {
                        break;
                    }
                }
            }

            if (stop == s.Length && stop > 0 && !DocState.IsBreak(src[stop - 1]) && start > 0
                && !(before >= 0 && IsBlockScalar(s.NodeH(before)) && (Chomping)s.NodeS(before).Chomp != Chomping.Strip))
            {
                // The text had no final line break; the new last line should not gain one.
                start -= start >= 2 && src[start - 1] == (byte)'\n' && src[start - 2] == (byte)'\r' ? 2 : 1;
            }
        }
        else
        {
            start = entryStart;
            stop = map ? s.EntryStart(nextEntry) : s.DashOf(nextEntry, node);
        }

        using var none = new ByteBuffer(1);
        if (map && nextEntry >= 0 && prevEntry >= 0 && (s.NodeS(prevEntry).Flags & NodeFlags.Bare) != 0 && s.StartsLine(entryStart)
            && (s.NodeS(nextEntry).Flags & NodeFlags.Empty) != 0 && IsColonOnlyEntry(src, s.NodeH(node).End))
        {
            // A key with no value, then an entry that is only a colon: without this entry between them the colon
            // would turn into the key's value. A colon line of its own gives the key its empty value.
            none.WriteSpaces(entryStart - s.LineStart(entryStart));
            none.Write((byte)':');
            none.WriteAscii(nl);
        }

        return Commit(s, limits, start, stop, none);
    }

    // The end of a run of blank lines after an offset when a tab is among them, else the offset. After a block scalar a
    // line with a tab in it is not allowed (a tab cannot indent there), so it must not be left next to the scalar; the
    // blank lines in front of it go with it.
    private static int TabLinesEnd(ReadOnlySpan<byte> src, int pos)
    {
        int p = pos;
        bool tab = false;
        while (p < src.Length)
        {
            int q = p;
            bool lineTab = false;
            while (q < src.Length && src[q] is (byte)' ' or (byte)'\t')
            {
                lineTab |= src[q] == (byte)'\t';
                q++;
            }

            if (q < src.Length && !DocState.IsBreak(src[q]))
            {
                break;
            }

            tab |= lineTab;
            p = q >= src.Length ? q : q + (src[q] == (byte)'\r' && q + 1 < src.Length && src[q + 1] == (byte)'\n' ? 2 : 1);
        }

        return tab ? p : pos;
    }

    // Whether a document start or end marker begins at an offset.
    private static bool StartsDocumentMarker(ReadOnlySpan<byte> src, int at)
        => at + 3 <= src.Length && (src.Slice(at, 3).SequenceEqual("---"u8) || src.Slice(at, 3).SequenceEqual("..."u8))
            && (at + 3 == src.Length || src[at + 3] is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r');

    // Whether the entry that follows the text up to an offset is a colon with no key before it.
    private static bool IsColonOnlyEntry(ReadOnlySpan<byte> src, int from)
    {
        // Comment lines may sit between the removed entry and the colon.
        int i = DocState.SkipTrivia(src, from);
        return i < src.Length && src[i] == (byte)':' && (i + 1 >= src.Length || src[i + 1] is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r');
    }
}
