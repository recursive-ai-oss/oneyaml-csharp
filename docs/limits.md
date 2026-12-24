# Limits

YAML can describe far more work than its size suggests: an alias can stand for a whole subtree, so a few hundred bytes can expand to a billion values, and deep nesting can exhaust the stack. `YamlLimits` bounds that work. Exceeding a limit throws a `YamlException` with category `Limit`, and the message names the limit and its value.

The samples on this page are complete programs that assume implicit usings (the default for new projects); the first shows the `using OneYaml;` line the others leave out.

## The presets

| Limit | `YamlLimits.Default` | `YamlLimits.Untrusted` |
|---|---|---|
| `MaxDepth`: nesting of collections | 1,000 | 128 |
| Alias expansion, nodes (`AliasNodeFactor`, `AliasNodeFloor`) | 10 × the document's own nodes, at least 1,000,000 | 2 × the file's nodes, at least 100,000, for all its documents together |
| Alias expansion, bytes (`AliasByteFactor`, `AliasByteFloor`) | 10 × the input size, at least 64 MiB | 2 × the input size, at least 8 MiB, for all its documents together |
| `MaxIntegerDigits`: digits of an integer read as a number of any size | 4,300 | 4,300 |
| `MaxInputBytes` | none | 64 MiB |
| `MaxScalarBytes` | none | 16 MiB |
| `MaxDocuments`: documents per stream | none | 10,000 |

`Default` applies whenever you pass no limits. It bounds the work that grows faster than the input (depth, alias expansion, long integers) and is meant never to get in the way of a real file. It sets no cap on input size, scalar size or the number of documents: those are capped only when you set `MaxInputBytes`, `MaxScalarBytes` and `MaxDocuments`, which `Untrusted` does, and `Untrusted` also tightens the default bounds. `YamlLimits.None` removes every bound you can set, alias expansion included; use it only for input you fully trust. Under any limits, a stream or reader too large for one buffer is still refused ([Input size](#input-size)).

Integers that fit in 64 bits are not affected by `MaxIntegerDigits`; the bound exists because converting a very long integer to a `BigInteger` takes more than linear time.

### Text a document stands for

Text made from a document can be much longer than what stands in the input: a short tag is written out longer than it stands (a `%TAG` directive lets `!e!widget` stand for a much longer tag), an alias brings a node in again, or a copy is indented deeper. All of these count against the alias byte budget, one budget for them together:

- In a document that declares `%TAG`, every tag that uses a declared handle counts at its written-out length, over the whole stream, as the text is read and whether or not the program asks for it. Binding part of a document under stricter limits checks the tags of the whole document.
- An alias counts everything it stands for: values, anchor names and tags (each tag at its written-out length or its length as written, whichever is longer), including what is below it.
- In an open `YamlDocument`, and in text parsed by the YamlDotNet package, each alias counts once, the first time anything reads through it, against the budget of the document it stands in. Reading it again costs nothing. Editing the document starts this count again (not the count that [the documents of a file share](#files-with-several-documents)). The source text that `YamlNode.ToString` returns through aliases, comments included, has a count of its own with the same limit.
- A patch or edit counts every node it copies, moves or writes.
- A patch or edit counts the indentation it writes: a value of many lines put deep in a document grows on every line.
- Reading values that aliases repeat as `JsonElement` or `JsonNode` counts what JSON escaping adds to them.

### Files with several documents

Under `YamlLimits.Default` the alias budget is per document. Under `YamlLimits.Untrusted`, all documents of a file or stream share one budget, in nodes and in bytes: the factor times what the stream has given so far, or the floor if that is more. Copies of `Untrusted` made with `with` share it too. Limits you build with `new YamlLimits` don't, even with the same numbers, and so don't compare equal to `Untrusted`.

This holds for `DeserializeAll` and `DeserializeAllAsync`, for decoding the documents of a `YamlDocument` one by one in any order, and for deserializing one document after another from the YamlDotNet package's `Parser`. Options with `Untrusted` also share it between the documents of a `YamlDocument` opened with other limits, when you decode whole documents. An alias followed while you read such a document is counted under the limits it was opened with, so open a file you don't trust with `Untrusted`.

Reading the same document again does not add up. A document counts as the most that any one read, patch, edit or copy of it has counted, and the file counts as the sum over its documents, so a program may keep a parsed file and read it as often as it likes. In a `YamlDocument` the limits it was opened with decide whether its patches, edits and copies share the budget, and editing it does not start the shared count again. There the budget comes from what the file gave and what your program writes: what patches and edits copy from one place in the file to another doesn't raise it, and shortening the file doesn't lower it.

A file of many documents with a few small aliases in each stays well inside the budget. A file is refused when everything that counts against the budget adds up to more than both 100,000 nodes and twice the nodes read so far (or both 8 MiB and twice its size). That is mostly what aliases stand for. Merged entries, written-out tags, JSON escapes of repeated values and looking ahead for a type discriminator that is not the first key count too, so a large file with several levels of such types can be refused without any alias. `DeserializeAll` counts the nodes as it reads, so documents with many aliases at the start of a file have less room than at its end; a `YamlDocument` and the `Parser` count the nodes of the whole file.

For example, `DeserializeAll` refuses a file from 953 documents that each define a 10-key mapping and alias it 5 times. To read such a file, raise `AliasNodeFloor` or `AliasByteFloor`:

<!-- sample: LimitsAcrossDocuments -->
```csharp
// Room for a larger file of documents that repeat blocks through aliases.
YamlLimits limits = YamlLimits.Untrusted with { AliasNodeFloor = 1_000_000 };
var options = new YamlSerializerOptions { Limits = limits };

string file = string.Concat(Enumerable.Repeat("---\nbase: &b [1, 2]\ncopy: *b\n", 3));
Console.WriteLine(YamlSerializer.DeserializeAll<object>(file, options).Count); // 3
```

Going over is a `Limit` error. Turning off the alias byte limit turns all of this off. Outside any limit is what your program repeats itself: reading or copying one value many times, serializing its own deeply nested data, and, in `OneYaml.Compat.YamlDotNet`, walking a `YamlStream`, which gives an alias as the same node object as its anchor.

## Input you do not control

Pass `YamlLimits.Untrusted` for anything that comes from outside your program: uploads, request bodies, files from users or other systems.

<!-- sample: LimitsUntrusted -->
```csharp
using OneYaml;

// Nine levels of ten aliases each: a few hundred bytes that expand to a billion strings.
var bomb = new StringBuilder("a: &a [x, x, x, x, x, x, x, x, x, x]\n");
for (char c = 'b'; c <= 'i'; c++)
{
    string prev = $"*{(char)(c - 1)}";
    bomb.Append($"{c}: &{c} [{string.Join(", ", Enumerable.Repeat(prev, 10))}]\n");
}

var options = new YamlSerializerOptions { Limits = YamlLimits.Untrusted };
try
{
    YamlSerializer.Deserialize<object>(bomb.ToString(), options);
}
catch (YamlException e) when (e.Category == YamlErrorCategory.Limit)
{
    Console.WriteLine(e.Message);
    // Expanding the aliases exceeds the budget set by YamlLimits (AliasNodeFactor 2, AliasNodeFloor 100000, AliasByteFactor 2, AliasByteFloor 8388608). All documents of a file share this budget; to read more, raise AliasNodeFloor or AliasByteFloor. (line 5, column 36)
}
```

(`StringBuilder` needs `using System.Text;`.) The same limits go to a document through `YamlDocumentOptions`, and they hold for everything that follows aliases there: the indexers, `Get`, `Deserialize`, and the `test` and `copy` operations of a patch.

<!-- sample: LimitsDepth -->
```csharp
string deep = new string('[', 200) + new string(']', 200);
try
{
    YamlSerializer.Deserialize<object>(deep, new YamlSerializerOptions { Limits = YamlLimits.Untrusted });
}
catch (YamlException e)
{
    Console.WriteLine(e.Message); // The nesting depth is larger than the limit MaxDepth (128). (line 1, column 129)
}
```

The depth is checked before any binder or converter frame runs, so the depth of the call stack is bounded too. A stack overflow ends a .NET process and cannot be caught, which is why the default depth is 1,000 and not higher. A known issue of this version: on a thread with a 1 MB stack, a deeply nested value can be refused with a `Limit` error before the depth of 1,000 is reached, on some runs and not on others. On .NET 10, writing was refused from about 500 levels for polymorphic values, and from about 650 for classes, objects held in `object` members and extension data, through `OneYaml.Compat.SharpYaml` too. On .NET 8, writing was refused from about 750 levels for polymorphic values and from about 900 for objects and extension data, and reading classes told apart by a tag from about 890. These are measurements on x64, not guarantees.

## Changing one bound

`YamlLimits` is a record: start from a preset and change what your input needs with `with`.

<!-- sample: LimitsCustom -->
```csharp
// Start from the preset and change only what your input needs.
YamlLimits limits = YamlLimits.Untrusted with { MaxInputBytes = 1024 * 1024, MaxDocuments = 1 };

try
{
    using var doc = YamlDocument.Parse(new string('#', 2 * 1024 * 1024), new YamlDocumentOptions { Limits = limits });
}
catch (YamlException e)
{
    Console.WriteLine(e.Category); // Limit
}
```

## Input size

`MaxInputBytes` is checked against the input as given and again against its UTF-8 form. `YamlDocument.Parse(Stream)` refuses a seekable stream that is longer than the limit before reading it, and stops reading any other stream as soon as it passes the limit. `YamlSerializer.Deserialize` and `DeserializeAll` over a `TextReader` count the text in UTF-8 bytes while they read it and stop with the `Limit` error after at most 4,096 characters past the limit, so a very large or endless reader does not fill memory first. A `StringReader` is taken whole, since its text is already in memory, and counted as a string is. The compatibility adapters' `TextReader` overloads, and the SharpYaml adapter's `Stream` overloads, also stop reading once the text is over the limit. The SharpYaml adapter reads only the first document, as SharpYaml does, but holds the whole text, every document included, to `MaxInputBytes`.

With no `MaxInputBytes` set, a stream or a reader other than a `StringReader` is still read in pieces, to its end. A stream or reader too large for one buffer, that is more than the runtime can keep in one array or string, ends in the `Limit` error as well (in the adapters, the exception type each one uses for a limit), not in an out-of-memory or I/O error.

## The compatibility adapters

The adapters read with `YamlLimits.Default` unless you give them limits. Neither YamlDotNet nor SharpYaml has these settings; the adapters add them so that outside input can be read through them too:

| Adapter | Where the limits go |
|---|---|
| `OneYaml.Compat.YamlDotNet` | `DeserializerBuilder.WithLimits(YamlLimits)`, `YamlStream.Load(TextReader, YamlLimits)`, `new Parser(TextReader, YamlLimits)` |
| `OneYaml.Compat.SharpYaml` | `YamlSerializerOptions.Limits` (`null` means `YamlLimits.Default`) |

Pass `YamlLimits.Untrusted` for input you do not control. The adapters' own depth settings, `WithMaximumRecursion` and `MaxDepth`, can lower the depth further, never raise it above these limits. In a file that imports an adapter namespace, import the type with `using YamlLimits = OneYaml.YamlLimits;` rather than `using OneYaml;`: the `OneYaml` namespace has types with the same names as the adapters' (`YamlSerializer`, `YamlSerializerOptions`, `YamlException`, `YamlDocument`, `YamlNode`), and importing both makes those names ambiguous (error CS0104). The migration guides show each one ([from YamlDotNet](migrate-yamldotnet.md#input-you-do-not-control), [from SharpYaml](migrate-sharpyaml.md#input-you-do-not-control)).

## What the limits do not cover

- **Your converters.** Code in a `YamlConverter<T>` runs outside these bounds. A converter that recurses for each level of nesting should call `RuntimeHelpers.EnsureSufficientExecutionStack`, especially under `YamlLimits.None`.
- **The compatibility adapters without limits given.** They read with `YamlLimits.Default`, which does not cap input size, scalar size or documents ([The compatibility adapters](#the-compatibility-adapters)).
- **Memory without `Untrusted`.** Under `Default` there is no cap on input size, scalar size or documents per stream, so memory grows with the input. A `YamlDocument` keeps the whole text and an index of it.
- **Every document of a file, under `Default`.** Each document has its own alias budget there, so a program that keeps all of them, as `DeserializeAll` does, can hold as many budgets as the file has documents. Use `Untrusted` for a file you don't control.
- **What you write.** `Serialize` writes a value that is shared in several places once for each place, so its output can be far larger than the object graph in memory.

See [Security](../SECURITY.md) for what the library promises and how to report a problem.
