using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OneYaml.Serialization.Metadata;
using Xunit;

namespace OneYaml.Tests;

[YamlSerializable(typeof(List<string>))]
[YamlSerializable(typeof(List<object>))]
[YamlSerializable(typeof(List<List<string>>))]
[YamlSerializable(typeof(List<Dictionary<string, int>>))]
internal sealed partial class TextBudgetContext : YamlSerializerContext
{
}

/// <summary>
/// Text can outgrow the input in two ways: a tag is written out longer than it stands, or an alias brings a node in
/// again. Every public call that hands out text is held against every way to make text long and every way to repeat
/// it, under <see cref="YamlLimits.Untrusted"/>: the read is refused, or allocates a small multiple of the budget.
/// </summary>
[Trait("Category", "Slow")]
public class TextBudgetTableTests
{
    private const int Long = 100_000;
    private const int Repeats = 2_000;
    private const int Operations = 200;
    private const long Multiple = 8;

    // Tiny is many empty nodes; Quoted, Block and Json are values whose text is made by decoding or by a JSON writer.
    // Short is a value of 250 bytes, repeated often enough to pass the budget.
    private enum Part { Value, Anchor, Prefix, Handle, Verbatim, Local, Tiny, Quoted, Block, Json, Short }

    // Member is an alias inside a mapping, as in a value that a converter reads by itself.
    private enum Way { Many, Direct, Nested, Key, Member }

    // The other combinations do not outgrow the input: the long text is written again for every use.
    private static IEnumerable<(Part Part, Way Way)> Cells() =>
        from part in Enum.GetValues<Part>()
        from way in Enum.GetValues<Way>()
        where way switch { Way.Many => part == Part.Prefix, Way.Nested => true, Way.Key => part is not (Part.Anchor or Part.Tiny), _ => part != Part.Anchor }
        where part != Part.Short || way is Way.Direct or Way.Nested
        select (part, way);

    private sealed record Input(Part Part, Way Way, string Yaml, string Value)
    {
        public bool IsSequence => Way is Way.Many or Way.Direct && Part != Part.Tiny;

        // Shapes that have no simple declared type are read as objects.
        public bool IsUntyped => Part == Part.Tiny || Way == Way.Member;
    }

    private static Input Make(Part part, Way way)
    {
        string head = "", tag = "", value = "v", anchor = "";
        string handle = "!" + new string('h', Long) + "!";
        switch (part)
        {
            case Part.Value: value = new string('v', Long); break;
            case Part.Tiny: value = "[" + string.Join(",", Enumerable.Repeat("[]", 30_000)) + "]"; break;
            case Part.Quoted: value = "\"" + string.Concat(Enumerable.Repeat("\\L", Long / 2)) + "\""; break;
            case Part.Block: value = "|-\n" + string.Join("\n", Enumerable.Repeat("    b", Long / 2)); break;
            case Part.Json: value = new string('<', Long); break;
            case Part.Short: value = new string('s', 250); break;
            case Part.Anchor: anchor = "&" + new string('z', Long) + " "; break;
            case Part.Prefix: head = "%TAG !e! tag:x.org,2000:" + new string('p', Long) + "\n---\n"; tag = "!e!x "; break;
            case Part.Handle: head = "%TAG " + handle + " t:\n---\n"; tag = handle + "x "; break;
            case Part.Verbatim: tag = "!<tag:x.org,2000:" + new string('q', Long) + "> "; break;
            default: tag = "!" + new string('q', Long) + " "; break;
        }

        string node = anchor + tag + value;
        string aliases = string.Concat(Enumerable.Repeat(way == Way.Key ? "- ? *a\n  : 1\n" : way == Way.Member ? "- {k: *a}\n" : "- *a\n", part == Part.Short ? 25 * Repeats : Repeats));
        string body = way switch
        {
            Way.Many => string.Concat(Enumerable.Repeat("- " + node + "\n", Repeats)),
            Way.Direct or Way.Member => "- &a " + node + "\n" + aliases,
            Way.Nested when part == Part.Block => "- &a\n  - " + node + "\n" + aliases,
            Way.Nested => "- &a [" + node + "]\n" + aliases,
            _ => "- ? &a " + node + "\n  : 1\n" + aliases,
        };
        value = part switch
        {
            Part.Quoted => new string('\u2028', Long / 2),
            Part.Block => string.Join('\n', Enumerable.Repeat("b", Long / 2)),
            _ => value,
        };
        return new Input(part, way, head + body, value);
    }

    private static readonly YamlSerializerOptions Serializer = new() { Limits = YamlLimits.Untrusted };
    private static readonly YamlDocumentOptions Document = new() { Limits = YamlLimits.Untrusted };

    // ---- The calls ----

    // MustRefuse says for which cells the call hands the long text out again and again, so that only a refusal will do.
    private sealed record Row(string[] Members, Func<Input, Action> Prepare, Func<Input, bool> MustRefuse)
    {
        // Cells the call ends for a reason of its own before it could follow the alias.
        public Func<Input, YamlErrorCategory?> OwnError { get; init; } = _ => null;
    }

    private static bool Always(Input input) => true;

    private static Row Call(Action<Input> read, params string[] members) => new(members, input => () => read(input), Always);

    private static void Visit(YamlNode node, Action<YamlNode> read, bool root = true)
    {
        if (node.Kind == YamlNodeKind.Alias)
        {
            node = node.Target;
        }

        if (!root)
        {
            read(node);
        }

        if (node.Kind == YamlNodeKind.Sequence)
        {
            foreach (YamlNode item in node.Items)
            {
                Visit(item, read, false);
            }
        }
        else if (node.Kind == YamlNodeKind.Mapping)
        {
            foreach (var entry in node.Entries)
            {
                Visit(entry.Key, read, false);
                Visit(entry.Value, read, false);
            }
        }
    }

    private static Row Walk(Action<YamlNode> read, Func<Input, bool> mustRefuse, params string[] members) => new(
        members,
        input => () =>
        {
            using YamlDocument document = YamlDocument.Parse(input.Yaml, Document);
            Visit(document.Root, read);
        },
        mustRefuse);

    private static void Scalar(YamlNode node, Action<YamlNode> read)
    {
        if (node.Kind == YamlNodeKind.Scalar)
        {
            read(node);
        }
    }

    private static Row OnDocument(Action<YamlDocument, Input> use, params string[] members) => new(
        members,
        input => () =>
        {
            using YamlDocument document = YamlDocument.Parse(input.Yaml, Document);
            use(document, input);
        },
        Always);

    private static void Typed(Input input, Action<Type> read) => read(
        input.IsUntyped ? typeof(List<object>) : input.IsSequence ? typeof(List<string>) : input.Way == Way.Nested ? typeof(List<List<string>>) : typeof(List<Dictionary<string, int>>));

    private static YamlTypeInfo<T> Generated<T>() => (YamlTypeInfo<T>)new TextBudgetContext(Serializer).GetTypeInfo(typeof(T))!;

    private delegate string? FromReader(ref Utf8YamlReader reader);

    private sealed class Texts(FromReader read) : YamlConverter<List<object>>
    {
        public override List<object> Read(ref Utf8YamlReader reader, Type typeToConvert, YamlSerializerOptions options)
        {
            var texts = new List<object>();
            int open = 0;
            do
            {
                if (reader.TokenType is YamlTokenKind.SequenceEnd or YamlTokenKind.MappingEnd)
                {
                    open--;
                    continue;
                }

                if (read(ref reader) is { } text)
                {
                    texts.Add(text);
                }

                if (reader.TokenType is YamlTokenKind.SequenceStart or YamlTokenKind.MappingStart)
                {
                    open++;
                }
            }
            while (open > 0 && reader.Read());

            return texts;
        }

        public override void Write(Utf8YamlEmitter emitter, List<object> value, YamlSerializerOptions options) => throw new NotSupportedException();
    }

    private static Row Converter(FromReader read, params string[] members) => Call(
        input => YamlSerializer.Deserialize<List<object>>(input.Yaml, new YamlSerializerOptions { Limits = YamlLimits.Untrusted, Converters = { new Texts(read) } }),
        members);

    private static MemoryStream Utf8(Input input) => new MemoryStream(Encoding.UTF8.GetBytes(input.Yaml));

    private static void Drain(IAsyncEnumerable<object?> values)
    {
        IAsyncEnumerator<object?> e = values.GetAsyncEnumerator();
        while (e.MoveNextAsync().AsTask().GetAwaiter().GetResult())
        {
        }
    }

    // Copies nodes of the document into another one; without aliases nothing outgrows the input.
    private static Row Copying(Action<YamlDocument, YamlDocument> use) => new(
        [],
        input => () =>
        {
            using YamlDocument d = YamlDocument.Parse(input.Yaml, Document);
            using YamlDocument other = YamlDocument.Parse("x: 1\nl: []\n", Document);
            use(d, other);
        },
        input => input.Way != Way.Many);

    private static Row Patch(Func<Input, int, YamlPatch, YamlPatch> add, Func<Input, bool>? mustRefuse = null) => new(
        [],
        input =>
        {
            var patch = new YamlPatch();
            for (int i = 1; i <= Operations; i++)
            {
                patch = add(input, i, patch);
            }

            return () =>
            {
                using YamlDocument document = YamlDocument.Parse(input.Yaml, Document);
                document.ApplyPatch(patch);
            };
        },
        mustRefuse ?? Always);

    // A copy or move of a mapping keeps the alias inside it as it is, so nothing is written out again. A patch holds
    // a few hundred operations, which short values do not take past the budget.
    private static bool NotAKeptAlias(Input input) => input.Way != Way.Member && input.Part != Part.Short;

    private static List<object> Empties() => [.. Enumerable.Range(0, 30_000).Select(_ => (object)new List<object>())];

    private static object Expected(Input input) => input.Way switch
    {
        Way.Member => new Dictionary<string, object> { ["k"] = input.Part == Part.Tiny ? Empties() : input.Value },
        _ when input.Part == Part.Tiny => input.Way == Way.Nested ? new List<object> { Empties() } : Empties(),
        Way.Nested => new List<object> { input.Value },
        Way.Key => new Dictionary<string, object> { [input.Value] = 1 },
        _ => input.Value,
    };

    private static readonly Dictionary<string, Row> Rows = new()
    {
        ["YamlNode.Tag"] = Walk(n => _ = n.Tag, Always, "YamlNode.Tag"),
        ["YamlNode.RawTag"] = Walk(n => _ = n.RawTag, Always, "YamlNode.RawTag"),
        ["YamlNode.Anchor"] = Walk(n => _ = n.Anchor, Always, "YamlNode.Anchor"),
        ["YamlNode.GetValue<string>"] = Walk(n => Scalar(n, s => _ = s.GetValue<string>()), Always, "YamlNode.GetValue"),
        ["YamlNode.GetValue<object>"] = Walk(n => Scalar(n, s => _ = s.GetValue<object>()), Always),
        ["YamlNode.TryGetValue<string>"] = Walk(n => Scalar(n, s => s.TryGetValue(out string _)), Always, "YamlNode.TryGetValue"),
        ["YamlNode.ToString"] = Walk(n => _ = n.ToString(), Always, "YamlNode.ToString"),
        ["YamlNode.Deserialize of each item"] = OnDocument((d, _) =>
        {
            foreach (YamlNode item in d.Root.Items)
            {
                item.Deserialize<object>();
            }
        }, "YamlNode.Deserialize"),
        ["YamlNode.Deserialize of each target"] = OnDocument((d, _) =>
        {
            foreach (YamlNode item in d.Root.Items)
            {
                item.Target.Deserialize<object>();
            }
        }),
        ["YamlNode.Deserialize of the root"] = OnDocument((d, _) => d.Root.Deserialize<object>()),
        ["YamlNode.Deserialize generated"] = OnDocument((d, input) =>
        {
            if (input.IsUntyped)
            {
                d.Root.Deserialize(Generated<List<object>>());
            }
            else if (input.IsSequence)
            {
                d.Root.Deserialize(Generated<List<string>>());
            }
            else if (input.Way == Way.Nested)
            {
                d.Root.Deserialize(Generated<List<List<string>>>());
            }
            else
            {
                d.Root.GetValue(Generated<List<Dictionary<string, int>>>());
            }
        }),
        ["YamlDocument.Get"] = OnDocument((d, _) => d.Get<object>("")),
        ["Deserialize untyped"] = Call(i => YamlSerializer.Deserialize<object>(i.Yaml, Serializer)),
        ["Deserialize untyped from UTF-8"] = Call(i => YamlSerializer.Deserialize<object>(Encoding.UTF8.GetBytes(i.Yaml), Serializer)),
        ["DeserializeAll"] = Call(i => YamlSerializer.DeserializeAll<object>(i.Yaml, Serializer)),
        ["Deserialize typed"] = Call(i => Typed(i, type => YamlSerializer.Deserialize(i.Yaml, type, Serializer))),
        ["Deserialize generated"] = Call(i =>
        {
            if (i.IsUntyped)
            {
                YamlSerializer.Deserialize(i.Yaml, Generated<List<object>>());
            }
            else if (i.IsSequence)
            {
                YamlSerializer.Deserialize(i.Yaml, Generated<List<string>>());
            }
            else if (i.Way == Way.Nested)
            {
                YamlSerializer.Deserialize(i.Yaml, Generated<List<List<string>>>());
            }
            else
            {
                YamlSerializer.Deserialize(i.Yaml, Generated<List<Dictionary<string, int>>>());
            }
        }),
        ["Utf8YamlReader.Tag"] = Converter((ref Utf8YamlReader r) => r.Tag, "Utf8YamlReader.Tag"),
        ["Utf8YamlReader.TryGetTag"] = Converter((ref Utf8YamlReader r) => r.TryGetTag(out string? t) ? t : null, "Utf8YamlReader.TryGetTag"),
        ["Utf8YamlReader.TryGetRawTag"] = Converter(
            (ref Utf8YamlReader r) => r.TryGetRawTag(out ReadOnlySpan<byte> t) ? Encoding.UTF8.GetString(t) : null, "Utf8YamlReader.TryGetRawTag"),
        ["Utf8YamlReader.Anchor"] = Converter((ref Utf8YamlReader r) => r.Anchor, "Utf8YamlReader.Anchor"),
        ["Utf8YamlReader.TryGetAnchor"] = Converter(
            (ref Utf8YamlReader r) => r.TryGetAnchor(out ReadOnlySpan<byte> a) ? Encoding.UTF8.GetString(a) : null, "Utf8YamlReader.TryGetAnchor"),
        ["Utf8YamlReader.GetString"] = Converter((ref Utf8YamlReader r) => r.TokenType == YamlTokenKind.Scalar ? r.GetString() : null, "Utf8YamlReader.GetString"),
        ["Deserialize JsonElement"] = Call(i => YamlSerializer.Deserialize<JsonElement>(i.Yaml, Serializer).GetRawText()),
        ["Deserialize JsonNode"] = Call(i => YamlSerializer.Deserialize<JsonNode>(i.Yaml, Serializer)!.ToJsonString()),
        ["Deserialize from a stream"] = Call(i => YamlSerializer.Deserialize<object>(Utf8(i), Serializer)),
        ["DeserializeAsync"] = Call(i => YamlSerializer.DeserializeAsync<object>(Utf8(i), Serializer).AsTask().GetAwaiter().GetResult()),
        ["Deserialize from a reader"] = Call(i => YamlSerializer.Deserialize<object>(new StringReader(i.Yaml), Serializer)),
        ["DeserializeAllAsync"] = Call(i => Drain(YamlSerializer.DeserializeAllAsync<object>(Utf8(i), Serializer))),
        ["Root for each item"] = OnDocument((d, _) =>
        {
            int count = d.Root.Count;
            for (int i = 0; i < count; i++)
            {
                Visit(d.Root[i], n => n.ToString(), false);
            }
        }),
        // Asked of the alias itself, with nothing else read first. A mapping item is no alias and reads nothing.
        ["IsNull for each item"] = new([], input => () =>
        {
            using YamlDocument d = YamlDocument.Parse(input.Yaml, Document);
            foreach (YamlNode item in d.Root.Items)
            {
                Assert.False(item.IsNull);
            }
        }, input => input.Way is Way.Direct or Way.Nested),
        ["Get for each item"] = OnDocument((d, _) =>
        {
            int count = d.Root.Count;
            for (int i = 0; i < count; i++)
            {
                d.Get<object>("/" + i);
            }
        }),
        ["Set of a list of nodes"] = Copying((d, other) => other.Set("/x", d.Root.Items.ToList())),
        ["Set of each node"] = Copying((d, other) =>
        {
            foreach (YamlNode item in d.Root.Items)
            {
                other.Set("/l/-", item);
            }
        }),
        ["indexer set of a node"] = Copying((d, other) => other.Root["x"] = d.Root),
        ["YamlPatch.Add of each node"] = Copying((d, other) =>
        {
            var patch = new YamlPatch();
            foreach (YamlNode item in d.Root.Items)
            {
                patch.Add("/l/-", item);
            }

            other.ApplyPatch(patch);
        }),
        ["YamlNode.Create"] = Copying((d, _) => YamlNode.Create(d.Root.Items.ToList()).ToString()),

        // A merge patch writes only what the patch holds, so it may succeed.
        ["ApplyMergePatch"] = new([], input => () =>
        {
            using YamlDocument d = YamlDocument.Parse(input.Yaml, Document);
            d.ApplyMergePatch("""{"k": 1}""");
        }, _ => false),
        ["Patch copy"] = Patch((input, i, p) => p.Copy("/" + i, "/-"), NotAKeptAlias),
        ["Patch move"] = Patch((_, _, p) => p.Move("/1", "/-"), NotAKeptAlias),
        // A test compares scalar keys only, so it never matches, or follows, a key that is an alias.
        ["Patch test"] = Patch((input, i, p) => p.Test("/" + i, Expected(input)), input => input.Part != Part.Short) with
        {
            OwnError = input => input.Way == Way.Key ? YamlErrorCategory.PatchTest : null,
        },
    };

    public static TheoryData<string> RowNames() => new(Rows.Keys);

    [Theory]
    [MemberData(nameof(RowNames))]
    public void Every_cell_is_refused_or_stays_within_the_budget(string name)
    {
        Row row = Rows[name];
        var failures = new List<string>();
        foreach ((Part part, Way way) in Cells())
        {
            Input input = Make(part, way);
            Action read = row.Prepare(input);
            long most = Multiple * YamlLimits.Untrusted.AliasByteBudget(Encoding.UTF8.GetByteCount(input.Yaml));
            WarmPools.Fill(most / Multiple);
            long before = GC.GetAllocatedBytesForCurrentThread();
            Exception? error = Record.Exception(read);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            bool refused = error is YamlException { Category: YamlErrorCategory.Limit };
            if (allocated > most)
            {
                failures.Add($"{part} {way}: allocated {allocated:N0}, more than {most:N0}{(refused ? ", although refused" : "")}");
            }
            else if (error is YamlException e && e.Category == row.OwnError(input))
            {
                continue;
            }
            else if (error is not null && !refused)
            {
                failures.Add($"{part} {way}: {error.GetType().Name}: {error.Message[..Math.Min(150, error.Message.Length)]}");
            }
            else if (!refused && row.MustRefuse(input))
            {
                failures.Add($"{part} {way}: read without a refusal, allocating {allocated:N0}");
            }
        }

        Assert.True(failures.Count == 0, name + ": " + failures.Count + " cells\n" + string.Join("\n", failures));
    }

    // A new public member that hands out text needs a row above.
    [Fact]
    public void Every_public_member_that_hands_out_text_has_a_row()
    {
        static bool IsText(Type t)
        {
            t = t.IsByRef ? t.GetElementType()! : t;
            return t == typeof(string) || t == typeof(ReadOnlySpan<byte>) || t == typeof(ReadOnlySpan<char>) || t.IsGenericParameter;
        }

        const BindingFlags Declared = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Type type in new[] { typeof(YamlNode), typeof(Utf8YamlReader), typeof(YamlDocument), typeof(YamlSerializer) })
        {
            found.UnionWith(type.GetProperties(Declared).Where(p => IsText(p.PropertyType)).Select(p => type.Name + "." + p.Name));
            found.UnionWith(type.GetMethods(Declared)
                .Where(m => !m.IsSpecialName && (IsText(m.ReturnType) || m.GetParameters().Any(p =>
                    (p.IsOut && IsText(p.ParameterType)) || p.ParameterType == typeof(Span<byte>) || p.ParameterType == typeof(Span<char>)
                    || p.ParameterType == typeof(System.Buffers.IBufferWriter<byte>))))
                .Select(m => type.Name + "." + m.Name));
        }

        found.ExceptWith(Rows.Values.SelectMany(r => r.Members));

        // These hand out the whole text, which is what stands in the input, or are rows under another name.
        found.ExceptWith([
            "YamlDocument.ToString", "YamlDocument.ToUtf8Bytes", "YamlDocument.WriteTo", "YamlSerializer.SerializeAll", "YamlDocument.Get", "YamlDocument.TryGet",
            "YamlSerializer.Deserialize", "YamlSerializer.DeserializeAll", "YamlSerializer.DeserializeAsync", "YamlSerializer.DeserializeAllAsync",
            "YamlSerializer.Serialize", "YamlSerializer.SerializeToUtf8Bytes", "YamlSerializer.SerializeAsync",
        ]);
        Assert.Empty(found);
    }
}
