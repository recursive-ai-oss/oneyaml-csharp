using System;
using OneYaml.Parsing;

namespace OneYaml;

// A way to hand the binder a value that is already parsed: the events come from a tape the
// caller recorded (a lossless document replays its tree this way) instead of from the text.
public ref partial struct Utf8YamlReader
{
    // Set when the root tape stands in for a whole parse, so its events are counted and its aliases charged
    // the way the live reader does it.
    private bool _countReplayed;

    // Set when the tape is a node of a document: an alias that is followed is charged to the document too, once, and
    // not while its value is only skipped over.
    private Documents.DocState? _document;
    private YamlLimits? _documentLimits;
    private int _unused;

    internal void PayDocument(Documents.DocState document, YamlLimits limits)
    {
        _document = document;
        _documentLimits = limits;
    }

    // Moves to a value that no one will see.
    internal bool ReadUnused()
    {
        _unused++;
        bool read = Read();
        _unused--;
        return read;
    }

    // Makes a reader that delivers the first rootCount events of the book's tape, and the anchored
    // segments after them when an alias event names one. The reader owns the book's tape afterwards
    // and returns it to the pool in Dispose. Positions and error messages refer to source, the text the
    // events were recorded from.
    internal Utf8YamlReader(ReadOnlySpan<byte> source, YamlSerializerOptions options, AnchorBook book, int rootCount, bool expandAliases = true, YamlLimits? limits = null, long declaredTagBytes = 0)
    {
        _options = options;
        _limits = limits is null ? options.Limits : YamlLimits.Stricter(limits, options.Limits);
        _src = source;
        _expand = expandAliases;
        _r = new YamlReader(default, new YamlReaderOptions { Limits = _limits });
        _r.CarryDeclaredTags(declaredTagBytes);
        NodeEntry = -1;
        book.Frames[0] = new ReplayFrame { Start = 0, Pos = 0, End = rootCount, DepthBefore = 0 };
        book.FrameCount = 1;
        _book = book;
        _started = true;
        _countReplayed = true;
    }

    // Begins the counts part of the way, when the documents of a file share one budget and others have used some of
    // it. The counts may be below zero. held is the nodes of the file, which the node budget grows with.
    internal void StartFrom(long nodes, long bytes, long held)
    {
        _chargedNodes = nodes;
        _chargedBytes = _priorBytes = bytes;
        _liveNodes = held;
        _r.AliasBytes = bytes;
    }

    internal readonly long ChargedNodes => _chargedNodes;

    internal readonly long ChargedBytes => _chargedBytes;

    internal YamlException BudgetSpent() => Error(YamlErrorCategory.Limit, _limits.AliasBudgetMessage("Expanding the aliases")).AsAliasBudget();

    // Charges entries a converter copied (by a merge) to the alias node budget. When aliases are expanded, an
    // anchored mapping is built again at every level of a chain of merges, and the alias charge counts its nodes
    // once; charging the copies keeps that work inside the budget. Only a reader that expands
    // aliases needs it: one that shares the value of an anchor copies no more than the alias charge counted.
    internal void ChargeCopied(long entries)
    {
        if (!_expand)
        {
            return;
        }

        _chargedNodes = Sat(_chargedNodes + entries);
        if (_chargedNodes > _limits.AliasNodeBudget(_liveNodes))
        {
            throw Error(YamlErrorCategory.Limit, _limits.AliasBudgetMessage("Merging mappings")).AsAliasBudget();
        }
    }

    // Whether any alias of this document has been charged, which is when text made from the values can be repeated.
    internal readonly bool FollowedAnAlias => _chargedBytes > _priorBytes;

    // Charges text that is about to be made from values and is longer than what was charged for them.
    internal void ChargeWritten(long bytes)
    {
        _chargedBytes = Sat(_chargedBytes + bytes);
        if (_chargedBytes > _limits.AliasByteBudget(_src.Length) - _r.DeclaredTagBytes)
        {
            throw Error(YamlErrorCategory.Limit, _limits.AliasBudgetMessage("Writing the values as JSON")).AsAliasBudget();
        }

        _r.AliasBytes = _chargedBytes;
    }

    // Moves to the first event, as a converter expects for the single value of a document.
    internal void BeginReplay() => Read();

    // After the value: nothing may follow it.
    internal void EndReplay()
    {
        if (Read())
        {
            throw Error(YamlErrorCategory.Syntax, "The value holds more than one node.");
        }
    }

    private void CountReplayed(in TapeEvent e)
    {
        switch (e.Type)
        {
            case YamlTokenType.Alias:
                {
                    _liveNodes++;
                    Start = e.Start;
                    End = e.End;
                    ref AnchorEntry a = ref _book!.Entries[e.Alias];
                    _chargedNodes = Sat(_chargedNodes + a.Nodes);
                    _chargedBytes = Sat(_chargedBytes + a.Bytes);
                    if (_chargedNodes > _limits.AliasNodeBudget(_liveNodes) || _chargedBytes > _limits.AliasByteBudget(_src.Length) - _r.DeclaredTagBytes)
                    {
                        throw Error(YamlErrorCategory.Limit, _limits.AliasBudgetMessage("Expanding the aliases")).AsAliasBudget();
                    }

                    if (_document is not null && _unused == 0)
                    {
                        var read = Documents.AliasBudget.Reading(_documentLimits!);
                        _document.Follow(e.ContentStart, ref read);
                    }

                    break;
                }

            case YamlTokenType.Scalar:
            case YamlTokenType.MappingStart:
            case YamlTokenType.SequenceStart:
                _liveNodes++;
                break;
            default:
                break;
        }
    }
}
