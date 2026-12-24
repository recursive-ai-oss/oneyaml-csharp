using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using OneYaml.Parsing;

namespace OneYaml;

/// <summary>What <see cref="Utf8YamlReader"/> is positioned on.</summary>
public enum YamlTokenKind : byte
{
    /// <summary>Not positioned on a value yet, or past the end of the document.</summary>
    None = 0,

    /// <summary>A scalar.</summary>
    Scalar,

    /// <summary>The start of a mapping.</summary>
    MappingStart,

    /// <summary>The end of a mapping.</summary>
    MappingEnd,

    /// <summary>The start of a sequence.</summary>
    SequenceStart,

    /// <summary>The end of a sequence.</summary>
    SequenceEnd,
}

// What a tag on a node means to the binder. Only Core schema tags change how a value is read;
// every other tag is kept out of the way and never constructs anything.
internal enum TagClass : byte
{
    None = 0,
    Unknown,
    Str,
    Int,
    Float,
    Bool,
    Null,
    Binary,
    Map,
    Seq,
}

// One recorded event of an anchored node, enough to deliver it again from the source text.
internal struct TapeEvent
{
    public YamlTokenType Type;
    public ScalarStyle Style;
    public TagClass Tag;
    public Chomping Chomping;
    public bool Escaped;
    public int Start;
    public int End;
    public int ContentStart;
    public int ContentEnd;
    public int BlockIndent;

    // For an alias event, the index of the anchor entry it refers to.
    public int Alias;

    // For an event that starts an anchored node on a tape made from a document: its anchor entry plus one,
    // so that zero means none.
    public int Anchor;

    // The tag text of the node, as an index plus one into the book's tag records; zero means none or not recorded.
    public int TagRef;
}

// The tag of a recorded node: where it was written and where its prefix and suffix are, so a node delivered again
// from the tape can still say it. The full string is built only when asked for; keeping one per node would make a
// long %TAG prefix cost its length once for every tagged node.
internal readonly struct TagRecord(int start, int length, int prefixStart, int prefixLength, int suffixStart, int suffixLength)
{
    public readonly int Start = start;
    public readonly int Length = length;
    public readonly int PrefixStart = prefixStart;
    public readonly int PrefixLength = prefixLength;
    public readonly int SuffixStart = suffixStart;
    public readonly int SuffixLength = suffixLength;

    // Whether both records name the same tag text, judged on bytes.
    public bool SameTag(in TagRecord other, ReadOnlySpan<byte> src)
        => PrefixStart == other.PrefixStart && PrefixLength == other.PrefixLength
           && src.Slice(SuffixStart, SuffixLength).SequenceEqual(src.Slice(other.SuffixStart, other.SuffixLength));
}

// An anchor definition. Names are offsets into the source, so nothing is allocated per anchor.
internal struct AnchorEntry
{
    public int NameStart;
    public int NameLength;
    public uint Hash;
    public int TapeStart;
    public int TapeEnd;
    public long Nodes;
    public long Bytes;

    // Whether the anchored node is a single scalar. The tape range alone cannot say: when aliases are not
    // expanded, only scalars are kept on it, so a collection holding one anchored scalar looks the same.
    public bool IsScalar;

    // Set while the anchored node is still being read. An alias to it is an alias inside its own node.
    public bool IsOpen;
}

internal struct ReplayFrame
{
    public int Start;
    public int Pos;
    public int End;
    public int DepthBefore;
}

internal struct OpenAnchor
{
    public int Entry;
    public int LiveDepth;
    public long NodesAt;
    public long BytesAt;
}

// Everything that only exists once a document uses anchors, so documents without them pay nothing.
internal sealed class AnchorBook
{
    public AnchorEntry[] Entries = new AnchorEntry[8];
    public int Count;
    public int[] Buckets = new int[16];
    public object?[]? Values;
    public TapeEvent[] Tape = [];
    public int TapeCount;
    public OpenAnchor[] Open = new OpenAnchor[4];
    public int OpenCount;
    public ReplayFrame[] Frames = new ReplayFrame[4];
    public int FrameCount;
    public List<TagRecord>? Tags;

    // The last full tag built, so a run of nodes that share a tag shares its string.
    private string? _lastTag;
    private int _lastTagIndex = -1;

    public AnchorBook()
    {
    }

    private AnchorBook(bool forDocument)
    {
        // A tape made from a document needs entries only for the anchors its aliases name, and never looks one up by
        // name or opens one while reading, so most books need none of these arrays; a single-value try-read makes
        // one per call.
        if (forDocument)
        {
            Entries = [];
            Buckets = [];
            Open = [];
        }
    }

    /// <summary>A book for a tape recorded from a document, with its arrays left empty until an entry is added.</summary>
    public static AnchorBook ForDocument() => new(forDocument: true);

    /// <summary>The full form of a recorded tag, built when asked for.</summary>
    public string ResolveTag(int index, ReadOnlySpan<byte> src)
    {
        List<TagRecord> tags = Tags!;
        TagRecord record = tags[index];
        if (_lastTag is not null && _lastTagIndex < tags.Count && record.SameTag(tags[_lastTagIndex], src))
        {
            return _lastTag;
        }

        _lastTag = YamlReader.BuildTag(src, record.PrefixStart, record.PrefixLength, record.SuffixStart, record.SuffixLength);
        _lastTagIndex = index;
        return _lastTag;
    }

    public void Reset()
    {
        Count = 0;
        Tags?.Clear();
        _lastTag = null;
        _lastTagIndex = -1;
        Array.Clear(Buckets);
        if (Values is not null)
        {
            Array.Clear(Values);
        }

        TapeCount = 0;
        OpenCount = 0;
        FrameCount = 0;
    }

    public void ReturnBuffers()
    {
        if (Tape.Length != 0)
        {
            ArrayPool<TapeEvent>.Shared.Return(Tape);
            Tape = [];
        }
    }

    // Seeded per process, so no input can be built to put many names in one bucket.
    public static uint HashOf(ReadOnlySpan<byte> name)
    {
        HashCode h = default;
        h.AddBytes(name);
        return (uint)h.ToHashCode();
    }

    public int Find(ReadOnlySpan<byte> src, ReadOnlySpan<byte> name, uint hash)
    {
        int mask = Buckets.Length - 1;
        int i = (int)(hash & (uint)mask);
        while (true)
        {
            int slot = Buckets[i];
            if (slot == 0)
            {
                return -1;
            }

            ref AnchorEntry e = ref Entries[slot - 1];
            if (e.Hash == hash && src.Slice(e.NameStart, e.NameLength).SequenceEqual(name))
            {
                return slot - 1;
            }

            i = (i + 1) & mask;
        }
    }

    // Makes the entry the one the name refers to, replacing an earlier definition of the same name.
    public void Publish(ReadOnlySpan<byte> src, int entry)
    {
        if ((Count + 1) * 2 > Buckets.Length)
        {
            Rebuild(src);
        }

        int mask = Buckets.Length - 1;
        ref AnchorEntry mine = ref Entries[entry];
        int i = (int)(mine.Hash & (uint)mask);
        ReadOnlySpan<byte> name = src.Slice(mine.NameStart, mine.NameLength);
        while (true)
        {
            int slot = Buckets[i];
            if (slot == 0)
            {
                Buckets[i] = entry + 1;
                return;
            }

            ref AnchorEntry e = ref Entries[slot - 1];
            if (e.Hash == mine.Hash && src.Slice(e.NameStart, e.NameLength).SequenceEqual(name))
            {
                // The definition written last in the text wins, even when an enclosing node with the same
                // name finishes after it.
                if (mine.NameStart > e.NameStart)
                {
                    Buckets[i] = entry + 1;
                }

                return;
            }

            i = (i + 1) & mask;
        }
    }

    private void Rebuild(ReadOnlySpan<byte> src)
    {
        int[] old = Buckets;
        Buckets = new int[old.Length * 2];
        int mask = Buckets.Length - 1;
        foreach (int slot in old)
        {
            if (slot == 0)
            {
                continue;
            }

            ref AnchorEntry e = ref Entries[slot - 1];
            int i = (int)(e.Hash & (uint)mask);
            while (Buckets[i] != 0)
            {
                i = (i + 1) & mask;
            }

            Buckets[i] = slot;
        }
    }
}

/// <summary>
/// Reads the values of one YAML document for converters. It is positioned on a scalar or on the
/// start or end of a collection, never on a document marker or an alias: aliases are followed
/// for you, and every expansion counts against the limits.
/// </summary>
/// <remarks>
/// A converter's <c>Read</c> is called with the reader on the first token of its value and must
/// leave it on the last token of that value: the scalar itself, or the matching end token.
/// Unlike <c>System.Text.Json.Utf8JsonReader</c>, the reader must not be copied: a copy shares the scanner and its buffers with
/// the original, so reading on the copy changes what the original reads next. Pass it by <see langword="ref"/>, and read ahead
/// by reading on, never by reading a copy. A reader that is left without a valid position by a copy that read past the end of
/// its value throws <see cref="InvalidOperationException"/> from <see cref="Read"/> instead of reporting the text as invalid.
/// </remarks>
[StructLayout(LayoutKind.Auto)]
public ref partial struct Utf8YamlReader
{
    private const long Cap = 1L << 60;

    private YamlReader _r;
    private readonly ReadOnlySpan<byte> _src;
    private readonly YamlSerializerOptions _options;
    private readonly YamlLimits _limits;
    private readonly bool _expand;
    private AnchorBook? _book;
    private string?[]? _strings;

    private bool _started;
    private int _depth;
    private int _liveDepth;
    private long _liveNodes;
    private long _expNodes;
    private long _expBytes;
    private long _chargedNodes;
    private long _chargedBytes;
    private long _priorBytes; // what earlier documents had charged of a shared budget

    // The current event.
    internal YamlTokenType Type;
    internal ScalarStyle Style;
    internal TagClass TagKind;
    internal bool Escaped;
    internal Chomping Chomping;
    internal int ContentStart;
    internal int ContentEnd;
    internal int BlockIndent;
    internal int Start;
    internal int End;
    internal int AliasEntry;

    // The anchor entry defined on the current node, or -1.
    internal int NodeEntry;

    // Set by callers that catch the error and carry on (a try-read): the exception then carries the category and
    // offset but no line, column or path, so building it costs the same wherever in the text it happens.
    internal bool QuietErrors;

    // Whether the current event came from the tape; its tag is then read from the tape's tag records.
    private bool _replayed;
    private int _tagRef;

    internal Utf8YamlReader(ReadOnlySpan<byte> utf8, YamlSerializerOptions options, bool expandAliases)
    {
        _options = options;
        _limits = options.Limits;
        _src = utf8;
        _expand = expandAliases;
        _r = new YamlReader(utf8, new YamlReaderOptions { Limits = _limits });
        NodeEntry = -1;
    }

    // As above, with the scanner's first working space in the caller's stack frame.
    internal Utf8YamlReader(ReadOnlySpan<byte> utf8, YamlSerializerOptions options, bool expandAliases, ref YamlReader.Scratch scratch)
    {
        _options = options;
        _limits = options.Limits;
        _src = utf8;
        _expand = expandAliases;
        _r = new YamlReader(utf8, new YamlReaderOptions { Limits = _limits }, ref scratch);
        NodeEntry = -1;
    }

    /// <summary>The kind of the current token.</summary>
    public readonly YamlTokenKind TokenType => Type switch
    {
        YamlTokenType.Scalar => YamlTokenKind.Scalar,
        YamlTokenType.MappingStart => YamlTokenKind.MappingStart,
        YamlTokenType.MappingEnd => YamlTokenKind.MappingEnd,
        YamlTokenType.SequenceStart => YamlTokenKind.SequenceStart,
        YamlTokenType.SequenceEnd => YamlTokenKind.SequenceEnd,
        _ => YamlTokenKind.None,
    };

    /// <summary>The byte offset of the current token in the UTF-8 text.</summary>
    public readonly int Offset => Start;

    /// <summary>The tag of the current node resolved against the document's <c>%TAG</c> directives, or <see langword="null"/> when it has none.</summary>
    /// <remarks>
    /// <c>!!str</c> reads as <c>tag:yaml.org,2002:str</c>, a local tag such as <c>!Sub</c> as <c>!Sub</c>, and the bare <c>!</c> as <c>!</c>.
    /// Reading it makes a string (the last one is kept, so a run of nodes with one tag shares it); use
    /// <see cref="TryGetRawTag"/> to compare the tag as written without allocating. A node that an alias brings in has the tag it was written with.
    /// </remarks>
    public string? Tag
    {
        get
        {
            if (!_replayed)
            {
                return _r.GetResolvedTag();
            }

            return _tagRef == 0 ? null : _book!.ResolveTag(_tagRef - 1, _src);
        }
    }

    /// <summary>Gets the tag of the current node resolved against the document's <c>%TAG</c> directives, as <see cref="Tag"/> reads it.</summary>
    /// <param name="tag">The resolved tag; <see langword="null"/> when there is none.</param>
    /// <returns><see langword="true"/> when the node has a tag.</returns>
    public bool TryGetTag([NotNullWhen(true)] out string? tag)
    {
        tag = Tag;
        return tag is not null;
    }

    /// <summary>Gets the tag of the current node exactly as written, such as <c>!Sub</c>, <c>!!str</c> or <c>!&lt;tag:example.com,2000:x&gt;</c>, without allocating.</summary>
    /// <param name="rawTag">The tag's UTF-8 text in the input; empty when there is none.</param>
    /// <returns><see langword="true"/> when the node has a tag.</returns>
    public readonly bool TryGetRawTag(out ReadOnlySpan<byte> rawTag)
    {
        if (!_replayed)
        {
            if (_r.HasTag)
            {
                rawTag = _r.RawTag;
                return true;
            }
        }
        else if (_tagRef != 0)
        {
            TagRecord record = _book!.Tags![_tagRef - 1];
            rawTag = _src.Slice(record.Start, record.Length);
            return true;
        }

        rawTag = default;
        return false;
    }

    /// <summary>The anchor name of the current node, without the <c>&amp;</c>, or <see langword="null"/> when the node is not anchored.</summary>
    /// <remarks>An alias is followed for you, so the nodes it brings in carry no anchor of their own. A node replayed from a <see cref="YamlDocument"/> reports its tag but not its anchor.</remarks>
    public readonly string? Anchor => TryGetAnchor(out ReadOnlySpan<byte> name) ? Encoding.UTF8.GetString(name) : null;

    /// <summary>Gets the anchor name of the current node without allocating.</summary>
    /// <param name="name">The name's UTF-8 text in the input, without the <c>&amp;</c>; empty when there is none.</param>
    /// <returns><see langword="true"/> when the node is anchored.</returns>
    public readonly bool TryGetAnchor(out ReadOnlySpan<byte> name)
    {
        if (NodeEntry >= 0 && _book is { } book)
        {
            ref readonly AnchorEntry entry = ref book.Entries[NodeEntry];
            name = _src.Slice(entry.NameStart, entry.NameLength);
            return true;
        }

        name = default;
        return false;
    }

    internal readonly ReadOnlySpan<byte> Source => _src;

    internal readonly YamlSerializerOptions Options => _options;

    internal readonly bool ExpandsAliases => _expand;

    internal readonly int Depth => _depth;

    /// <summary>Creates a binding error that points at the current token.</summary>
    /// <param name="message">What went wrong.</param>
    /// <returns>The exception, ready to throw.</returns>
    public readonly YamlException CreateException(string message) => Error(YamlErrorCategory.Binding, message);

    internal readonly YamlException Error(YamlErrorCategory category, string message) =>
        ErrorAt(category, message, Start, Type is YamlTokenType.MappingStart or YamlTokenType.SequenceStart);

    // An error at a given offset, such as the start of a key. The path to the node is worked out here, from
    // the text, because an error is the only time it is needed. A limit error carries none: it can be about
    // a nesting too deep to write out.
    // For an exception filter on the entry points: an exception a converter made with the public constructors gets the
    // position the reader stands at. It never returns true, so nothing is caught.
    internal readonly bool Locate(YamlException e) =>
        e.Locate(_src, Start, Type is YamlTokenType.MappingStart or YamlTokenType.SequenceStart, QuietErrors);

    internal readonly YamlException ErrorAt(YamlErrorCategory category, string message, int offset, bool atCollection = false) =>
        QuietErrors ? new YamlException(message, category, 0, 0, offset) : YamlException.Located(category, message, _src, offset, category == YamlErrorCategory.Limit ? null : ErrorPath.Find(_src, offset, atCollection));

    internal readonly YamlException ErrorAtKey(YamlErrorCategory category, string template, int offset) =>
        QuietErrors ? new YamlException(template.Replace("{0}", string.Empty, StringComparison.Ordinal), category, 0, 0, offset) : YamlException.AtKey(category, template, _src, offset);

    // The current scalar as quoted text for a message, cut short so a huge value cannot flood a log.
    internal readonly string DescribeValue()
    {
        if (Type != YamlTokenType.Scalar)
        {
            return string.Empty;
        }

        ReadOnlySpan<byte> raw = _src.Slice(ContentStart, ContentEnd - ContentStart);
        bool cut = raw.Length > 40;
        if (cut)
        {
            raw = raw[..40];
            // Do not cut inside a multi-byte character.
            int n = raw.Length;
            while (n > 0 && (raw[n - 1] & 0xC0) == 0x80)
            {
                n--;
            }

            if (n > 0 && raw[n - 1] >= 0xC0)
            {
                n--;
            }

            raw = raw[..n];
        }

        string text = YamlException.Excerpt(Encoding.UTF8.GetString(raw), int.MaxValue);
        return cut ? "'" + text + "...'" : "'" + text + "'";
    }

    /// <summary>Returns pooled buffers. The serializer calls it; so must anyone who creates a reader.</summary>
    internal void Dispose()
    {
        _r.Dispose();
        ReleaseLook();
        _book?.ReturnBuffers();
    }

    // ---- Documents ----

    // Moves to the first value of the next document. Returns false at the end of the stream.
    internal bool BeginDocument(bool synthesizeEmptyStream)
    {
        _book?.Reset();
        ReleaseLook();
        _replayed = false;
        _depth = 0;
        _liveDepth = 0;
        _expNodes = 0;
        _expBytes = 0;
        if (_limits.SharesAliasBudget)
        {
            // One budget for the stream: the counts, and the nodes the budget grows with, carry on.
            _priorBytes = _chargedBytes;
        }
        else
        {
            _liveNodes = 0;
            _chargedNodes = 0;
            _chargedBytes = 0;
            _r.AliasBytes = 0;
        }

        bool sawDocument = false;
        while (_r.Read())
        {
            switch (_r.TokenType)
            {
                case YamlTokenType.DocumentStart:
                    sawDocument = true;
                    _started = true;
                    return Read();
                case YamlTokenType.StreamEnd:
                    if (synthesizeEmptyStream && !sawDocument && !_started)
                    {
                        // An empty stream reads as one empty document.
                        _started = true;
                        Type = YamlTokenType.Scalar;
                        Style = ScalarStyle.Plain;
                        TagKind = TagClass.None;
                        Escaped = false;
                        ContentStart = ContentEnd = 0;
                        Start = End = 0;
                        return true;
                    }

                    Type = YamlTokenType.StreamEnd;
                    return false;
                default:
                    break;
            }
        }

        Type = YamlTokenType.StreamEnd;
        return false;
    }

    // After the root value: reads up to the end of the document.
    internal void EndDocument()
    {
        if (Type == YamlTokenType.DocumentEnd)
        {
            return;
        }

        if (Read() || Type != YamlTokenType.DocumentEnd && Type != YamlTokenType.StreamEnd)
        {
            throw Error(YamlErrorCategory.Syntax, "The document holds more than one value.");
        }
    }

    // After the first document: the rest of the stream must be well formed and empty of documents.
    internal void EndStreamAfterSingleDocument()
    {
        while (_r.Read())
        {
            if (_r.TokenType == YamlTokenType.DocumentStart)
            {
                Start = _r.Start;
                throw Error(YamlErrorCategory.Syntax, "The stream holds more than one document; read them with DeserializeAll.");
            }
        }
    }

    // ---- Events ----

    /// <summary>Moves to the next token of the document.</summary>
    /// <returns><see langword="false"/> at the end of the document.</returns>
    public bool Read()
    {
        if (_look is not null)
        {
            return ReadLooked();
        }

        if (_book is { FrameCount: > 0 } && ReadReplay())
        {
            return true;
        }

        return ReadLive();
    }

    // The same step without the log: the next event from the tape or the text.
    private bool ReadCore()
    {
        if (_book is { FrameCount: > 0 } && ReadReplay())
        {
            return true;
        }

        return ReadLive();
    }

    private bool ReadReplay()
    {
        AnchorBook book = _book!;
        while (book.FrameCount > 0)
        {
            ref ReplayFrame f = ref book.Frames[book.FrameCount - 1];
            if (f.Pos >= f.End)
            {
                book.FrameCount--;
                continue;
            }

            ref TapeEvent e = ref book.Tape[f.Pos++];
            if (_countReplayed && book.FrameCount == 1)
            {
                CountReplayed(in e);
            }

            if (e.Type == YamlTokenType.Alias)
            {
                if (!_expand)
                {
                    // The generic loader shares the value it built for the anchor, so the alias is delivered as it is.
                    _replayed = true;
                    _tagRef = 0;
                    Type = YamlTokenType.Alias;
                    AliasEntry = e.Alias;
                    Start = e.Start;
                    End = e.End;
                    NodeEntry = -1;
                    return true;
                }

                // The charge for this expansion was taken with the outer alias.
                PushReplay(e.Alias);
                continue;
            }

            _replayed = true;
            _tagRef = e.TagRef;
            Type = e.Type;
            Style = e.Style;
            TagKind = e.Tag;
            Escaped = e.Escaped;
            Chomping = e.Chomping;
            ContentStart = e.ContentStart;
            ContentEnd = e.ContentEnd;
            BlockIndent = e.BlockIndent;
            Start = e.Start;
            End = e.End;
            NodeEntry = e.Anchor - 1;
            Track(e.Type);
            return true;
        }

        return false;
    }

    private void Track(YamlTokenType type)
    {
        switch (type)
        {
            case YamlTokenType.MappingStart:
            case YamlTokenType.SequenceStart:
                if (++_depth > _limits.MaxDepth)
                {
                    throw Error(YamlErrorCategory.Limit, $"The nesting is deeper than the limit MaxDepth ({_limits.MaxDepth}).");
                }

                break;
            case YamlTokenType.MappingEnd:
            case YamlTokenType.SequenceEnd:
                _depth--;
                break;
            default:
                break;
        }
    }

    private void PushReplay(int entry)
    {
        AnchorBook book = _book!;
        ref AnchorEntry e = ref book.Entries[entry];
        if (book.FrameCount == book.Frames.Length)
        {
            Array.Resize(ref book.Frames, book.Frames.Length * 2);
        }

        book.Frames[book.FrameCount++] = new ReplayFrame { Start = e.TapeStart, Pos = e.TapeStart, End = e.TapeEnd, DepthBefore = _depth };
    }

    private bool ReadLive()
    {
        while (true)
        {
            if (!_r.Read())
            {
                Type = YamlTokenType.StreamEnd;
                return false;
            }

            YamlTokenType t = _r.TokenType;
            switch (t)
            {
                case YamlTokenType.DocumentEnd:
                case YamlTokenType.StreamEnd:
                    Type = t;
                    return false;
                case YamlTokenType.DocumentStart:
                case YamlTokenType.StreamStart:
                    continue;
                case YamlTokenType.Alias:
                    if (LoadAlias())
                    {
                        return true;
                    }

                    continue;
                default:
                    LoadLive(t);
                    return true;
            }
        }
    }

    private void LoadLive(YamlTokenType t)
    {
        Type = t;
        Start = _r.Start;
        End = _r.End;
        NodeEntry = -1;
        _replayed = false;
        bool anchored = _r.HasAnchor;
        bool record = _expand && (anchored || (_book is { OpenCount: > 0 }));

        switch (t)
        {
            case YamlTokenType.Scalar:
                Style = _r.ScalarStyle;
                Escaped = _r.ValueIsEscapedOrFolded;
                _r.GetScalarDetails(out ContentStart, out ContentEnd, out BlockIndent, out Chomping);
                TagKind = _r.GetTagClass();
                _liveNodes++;
                _expNodes = Sat(_expNodes + 1);
                // The document drops a block scalar's trailing blank lines from the node unless it keeps them; count alike.
                int valueEnd = Style is ScalarStyle.Literal or ScalarStyle.Folded && Chomping != Chomping.Keep
                    ? Documents.DocState.TrimBlankLines(_src, Start, ContentEnd, BlockIndent)
                    : ContentEnd;
                long scalarBytes = NodeCost.Of(NodeCost.Value(_src.Slice(ContentStart, valueEnd - ContentStart), Style, Escaped), _r.PropertyCost);
                _expBytes = Sat(_expBytes + scalarBytes);
                if (anchored)
                {
                    int entry = NewEntry();
                    NodeEntry = entry;
                    _book!.Entries[entry].IsScalar = true;

                    // An anchored scalar is always kept: an alias used as a key reads its text from here.
                    Record();
                    FinishEntry(entry, 1, scalarBytes);
                }
                else if (record)
                {
                    Record();
                }

                break;
            case YamlTokenType.MappingStart:
            case YamlTokenType.SequenceStart:
                TagKind = _r.GetTagClass();
                Track(t);
                _liveNodes++;
                if (anchored)
                {
                    int entry = NewEntry();
                    NodeEntry = entry;
                    AnchorBook book = _book!;
                    book.Entries[entry].TapeStart = book.TapeCount;
                    book.Entries[entry].IsOpen = true;
                    book.Publish(_src, entry);
                    if (book.OpenCount == book.Open.Length)
                    {
                        Array.Resize(ref book.Open, book.Open.Length * 2);
                    }

                    book.Open[book.OpenCount++] = new OpenAnchor { Entry = entry, LiveDepth = _liveDepth, NodesAt = _expNodes, BytesAt = _expBytes };
                }

                if (record)
                {
                    Record();
                }

                _liveDepth++;
                _expNodes = Sat(_expNodes + 1);
                _expBytes = Sat(_expBytes + NodeCost.Of(0, _r.PropertyCost));
                break;
            default:
                // MappingEnd or SequenceEnd.
                Track(t);
                if (record)
                {
                    Record();
                }

                _liveDepth--;
                if (_book is { OpenCount: > 0 } b && b.Open[b.OpenCount - 1].LiveDepth == _liveDepth)
                {
                    OpenAnchor open = b.Open[--b.OpenCount];
                    FinishEntry(open.Entry, _expNodes - open.NodesAt, _expBytes - open.BytesAt);
                }

                break;
        }
    }

    private bool LoadAlias()
    {
        _liveNodes++;
        Start = _r.Start;
        End = _r.End;
        ReadOnlySpan<byte> name = _r.Anchor;
        int entry = _book is null ? -1 : _book.Find(_src, name, AnchorBook.HashOf(name));
        if (entry < 0)
        {
            throw Error(YamlErrorCategory.Syntax, "The alias refers to an anchor that is not defined before it.");
        }

        AnchorBook book = _book!;
        ref AnchorEntry e = ref book.Entries[entry];
        if (e.IsOpen)
        {
            throw Error(YamlErrorCategory.Syntax, "The alias refers to the node that contains it, a cycle that cannot be read.");
        }

        _chargedNodes = Sat(_chargedNodes + e.Nodes);
        _chargedBytes = Sat(_chargedBytes + e.Bytes);
        if (_chargedNodes > _limits.AliasNodeBudget(_liveNodes) || _chargedBytes > _limits.AliasByteBudget(_src.Length) - _r.DeclaredTagBytes)
        {
            throw Error(YamlErrorCategory.Limit, _limits.AliasBudgetMessage("Expanding the aliases")).AsAliasBudget();
        }

        _r.AliasBytes = _chargedBytes;
        _expNodes = Sat(_expNodes + e.Nodes);
        _expBytes = Sat(_expBytes + e.Bytes);
        if (!_expand)
        {
            Type = YamlTokenType.Alias;
            AliasEntry = entry;
            NodeEntry = -1;
            return true;
        }

        if (book.OpenCount > 0)
        {
            Type = YamlTokenType.Alias;
            AliasEntry = entry;
            Record();
        }

        PushReplay(entry);
        return ReadReplay();
    }

    private int NewEntry()
    {
        AnchorBook book = _book ??= new AnchorBook();
        if (book.Tape.Length == 0)
        {
            book.Tape = ArrayPool<TapeEvent>.Shared.Rent(256);
        }

        if (book.Count == book.Entries.Length)
        {
            Array.Resize(ref book.Entries, book.Entries.Length * 2);
        }

        ReadOnlySpan<byte> name = _r.Anchor;
        int idx = book.Count++;
        book.Entries[idx] = new AnchorEntry
        {
            NameStart = _r.AnchorStart,
            NameLength = name.Length,
            Hash = AnchorBook.HashOf(name),
            TapeStart = book.TapeCount,
            TapeEnd = book.TapeCount,
        };
        if (book.Values is not null && book.Values.Length < book.Entries.Length)
        {
            Array.Resize(ref book.Values, book.Entries.Length);
        }

        return idx;
    }

    // A name means the definition written last before the alias that is already complete. While a collection is
    // open it holds its name (so an alias inside it is refused as a cycle), and the entry closes when the node does.
    private void FinishEntry(int entry, long nodes, long bytes)
    {
        AnchorBook book = _book!;
        ref AnchorEntry e = ref book.Entries[entry];
        e.IsOpen = false;
        e.TapeEnd = book.TapeCount;
        e.Nodes = Math.Min(nodes, Cap);
        e.Bytes = Math.Min(bytes, Cap);
        book.Publish(_src, entry);
    }

    private void Record()
    {
        AnchorBook book = _book!;
        if (book.TapeCount == book.Tape.Length)
        {
            TapeEvent[] bigger = ArrayPool<TapeEvent>.Shared.Rent(book.Tape.Length * 2);
            Array.Copy(book.Tape, bigger, book.TapeCount);
            ArrayPool<TapeEvent>.Shared.Return(book.Tape);
            book.Tape = bigger;
        }

        book.Tape[book.TapeCount++] = new TapeEvent
        {
            Type = Type,
            Style = Style,
            Tag = TagKind,
            Chomping = Chomping,
            Escaped = Escaped,
            Start = Start,
            End = End,
            ContentStart = ContentStart,
            ContentEnd = ContentEnd,
            BlockIndent = BlockIndent,
            Alias = AliasEntry,
            TagRef = Type != YamlTokenType.Alias && !_replayed && _r.HasTag ? AddTag(book) : 0,
        };
    }

    private int AddTag(AnchorBook book)
    {
        List<TagRecord> tags = book.Tags ??= [];
        _r.GetTagParts(out int prefixStart, out int prefixLength, out int suffixStart, out int suffixLength);
        tags.Add(new TagRecord(_r.TagStart, _r.RawTag.Length, prefixStart, prefixLength, suffixStart, suffixLength));
        return tags.Count;
    }

    private static long Sat(long v) => v > Cap ? Cap : v;

    // The generic loader keeps the value it built for an anchored node, so an alias shares it.
    internal void SetAnchorValue(int entry, object? value)
    {
        AnchorBook book = _book!;
        book.Values ??= new object?[book.Entries.Length];
        if (book.Values.Length < book.Entries.Length)
        {
            Array.Resize(ref book.Values, book.Entries.Length);
        }

        book.Values[entry] = value;
    }

    internal readonly object? GetAnchorValue(int entry) => _book!.Values?[entry];

    // The text of an anchored scalar, or null when the anchor holds a collection.
    internal readonly string? GetAnchorScalarText(int entry)
    {
        AnchorBook book = _book!;
        ref AnchorEntry e = ref book.Entries[entry];
        if (!e.IsScalar)
        {
            return null;
        }

        ref TapeEvent t = ref book.Tape[e.TapeStart];
        ReadOnlySpan<byte> raw = _src.Slice(t.ContentStart, t.ContentEnd - t.ContentStart);
        if (!t.Escaped)
        {
            return Encoding.UTF8.GetString(raw);
        }

        byte[] buffer = new byte[ScalarDecoder.MaxDecodedLength(raw, t.Style)];
        int n = ScalarDecoder.Decode(raw, t.Style, t.BlockIndent, t.Chomping, buffer);
        return Encoding.UTF8.GetString(buffer, 0, n);
    }

    /// <summary>Skips the value the reader is on, including all of a collection.</summary>
    public void Skip()
    {
        _unused++;
        SkipValue();
        _unused--;
    }

    private void SkipValue()
    {
        // Not while events are being delivered from the log: the frame then stands further on than the event.
        if (_look is null && _book is { FrameCount: > 0 } b)
        {
            ref ReplayFrame f = ref b.Frames[b.FrameCount - 1];
            if (f.Pos == f.Start + 1)
            {
                // The value is an alias that was just entered: drop it without walking it.
                _depth = f.DepthBefore;
                b.FrameCount--;
                return;
            }
        }

        if (Type is YamlTokenType.MappingStart or YamlTokenType.SequenceStart)
        {
            int open = 1;
            while (open > 0)
            {
                if (!Read())
                {
                    throw Error(YamlErrorCategory.Syntax, "The collection is not closed.");
                }

                if (Type is YamlTokenType.MappingStart or YamlTokenType.SequenceStart)
                {
                    open++;
                }
                else if (Type is YamlTokenType.MappingEnd or YamlTokenType.SequenceEnd)
                {
                    open--;
                }
            }
        }
    }
}
