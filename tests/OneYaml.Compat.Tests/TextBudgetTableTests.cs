using Xunit;
using Cm = global::OneYaml.Compat.YamlDotNet.RepresentationModel;
using CmS = global::OneYaml.Compat.YamlDotNet.Serialization;
using Core = global::OneYaml.Compat.YamlDotNet.Core;
using Sharp = global::OneYaml.Compat.SharpYaml;

namespace OneYaml.Compat.Tests;

// The same table as the core library's, for the calls of the compat packages: every way to make text long and every way
// to repeat it, under the untrusted limits, is refused or allocates a small multiple of the byte budget.
[Trait("Category", "Slow")]
public class TextBudgetTableTests
{
    private const int Long = 100_000;
    private const int Repeats = 2_000;
    private const long Multiple = 8;

    // Tiny is many empty nodes; Quoted, Block and Json are values whose text is made by decoding or by a JSON writer.
    private enum Part { Value, Anchor, Prefix, Handle, Verbatim, Local, Tiny, Quoted, Block, Json, Short }

    // Member is an alias inside a mapping, as in a value that a converter reads by itself.
    private enum Way { Many, Direct, Nested, Key, Member }

    private sealed record Input(Part Part, Way Way, string Yaml)
    {
        public Type Type => Part == Part.Tiny || Way == Way.Member ? typeof(List<object>) : Way is Way.Many or Way.Direct ? typeof(List<string>) : Way == Way.Nested ? typeof(List<List<string>>) : typeof(List<Dictionary<string, int>>);

        public bool Tagged => Part is Part.Prefix or Part.Handle or Part.Verbatim or Part.Local;
    }

    private static IEnumerable<(Part Part, Way Way)> Cells() =>
        from part in Enum.GetValues<Part>()
        from way in Enum.GetValues<Way>()
        where way switch { Way.Many => part == Part.Prefix, Way.Nested => true, Way.Key => part is not (Part.Anchor or Part.Tiny), _ => part != Part.Anchor }
        where part != Part.Short || way is Way.Direct or Way.Nested
        select (part, way);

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
        return new Input(part, way, head + body);
    }

    private static readonly global::OneYaml.YamlLimits Untrusted = global::OneYaml.YamlLimits.Untrusted;

    // Follows: the call reads through aliases itself, so only a refusal will do. Refuses: the library it stands in for
    // has its own error for a tag nobody registered, which the call may give first (and does for a value read as an
    // object, such as the items of a Member row).
    private sealed record Row(Action<Input> Read, bool Follows, bool RefusesUnknownTags = false)
    {
        // For a call the model bounds by itself: how many times the byte budget it may allocate, and it may give the
        // model's own error.
        public long OwnBound { get; init; }
    }

    private sealed class Strings : CmS.IYamlTypeConverter
    {
        public bool Accepts(Type type) => type == typeof(string);

        public object? ReadYaml(Core.IParser parser, Type type, CmS.ObjectDeserializer rootDeserializer) =>
            Core.ParserExtensions.Consume<Core.Events.Scalar>(parser).Value;

        public void WriteYaml(Core.IEmitter emitter, object? value, Type type, CmS.ObjectSerializer serializer) => throw new NotSupportedException();
    }

    private sealed class Holder
    {
        public int K { get; set; }
    }

    private static CmS.DeserializerBuilder Builder() => new CmS.DeserializerBuilder().WithLimits(Untrusted);

    private static void Deserialize(Input input, CmS.DeserializerBuilder builder, Type? type = null) =>
        builder.Build().Deserialize(new StringReader(input.Yaml), type ?? input.Type);

    private static void Walk(Cm.YamlNode node, Action<Cm.YamlNode> read, int depth = 0)
    {
        read(node);
        if (node is Cm.YamlSequenceNode sequence)
        {
            foreach (Cm.YamlNode item in sequence.Children)
            {
                Walk(item, read, depth + 1);
            }
        }
        else if (node is Cm.YamlMappingNode mapping)
        {
            foreach (var entry in mapping.Children)
            {
                Walk(entry.Key, read, depth + 1);
                Walk(entry.Value, read, depth + 1);
            }
        }
    }

    private static Row Model(Action<Cm.YamlNode> read) => new(
        input =>
        {
            var stream = new Cm.YamlStream();
            stream.Load(new StringReader(input.Yaml), Untrusted);
            Walk(stream.Documents[0].RootNode, read);
        },
        false);

    private static Cm.YamlNode Loaded(Input input)
    {
        var stream = new Cm.YamlStream();
        stream.Load(new StringReader(input.Yaml), Untrusted);
        return stream.Documents[0].RootNode;
    }

    private static Row Root(Action<Cm.YamlNode, Cm.YamlNode> call) => new(input => call(Loaded(input), Loaded(input)), false) { OwnBound = 32 };

    private static readonly Dictionary<string, Row> Rows = new()
    {
        ["YamlStream Tag"] = Model(n => _ = n.Tag.IsEmpty ? null : n.Tag.Value),
        ["YamlStream Anchor"] = Model(n => _ = n.Anchor.IsEmpty ? null : n.Anchor.Value),
        ["YamlStream Value"] = Model(n => _ = (n as Cm.YamlScalarNode)?.Value),
        // One call on the document. Walking on into shared nodes and calling these on each is the program following
        // aliases itself. These three have bounds of the model's own, not the alias budget.
        ["YamlStream GetHashCode"] = Root((root, again) => _ = root.GetHashCode()),
        ["YamlStream ToString"] = Root((root, again) => _ = root.ToString()),
        ["YamlStream Equals"] = Root((root, again) => Assert.True(root.Equals(again))),
        ["YamlStream Save"] = new(
            input =>
            {
                var stream = new Cm.YamlStream();
                stream.Load(new StringReader(input.Yaml), Untrusted);
                stream.Save(TextWriter.Null, false);
            },
            false),
        ["Deserialize each item from one parser"] = new(
            i =>
            {
                var parser = new Core.Parser(new StringReader(i.Yaml), Untrusted);
                Core.ParserExtensions.Consume<Core.Events.StreamStart>(parser);
                Core.ParserExtensions.Consume<Core.Events.DocumentStart>(parser);
                Core.ParserExtensions.Consume<Core.Events.SequenceStart>(parser);
                CmS.IDeserializer deserializer = Builder().Build();
                Type item = i.Type.GetGenericArguments()[0];
                while (parser.Current is not Core.Events.SequenceEnd)
                {
                    deserializer.Deserialize(parser, item);
                }
            },
            true),
        ["Parser"] = new(
            input =>
            {
                var parser = new Core.Parser(new StringReader(input.Yaml), Untrusted);
                while (parser.MoveNext())
                {
                    if (parser.Current is Core.Events.NodeEvent node)
                    {
                        _ = node.Anchor.IsEmpty ? null : node.Anchor.Value;
                        _ = node.Tag.IsEmpty ? null : node.Tag.Value;
                        _ = (node as Core.Events.Scalar)?.Value;
                    }
                }
            },
            false),
        ["Deserialize"] = new(i => Deserialize(i, Builder()), true),
        ["Deserialize with a tag mapping"] = new(i => Deserialize(i, Builder().WithTagMapping("!thing", typeof(Version))), true),
        ["Deserialize with a converter"] = new(i => Deserialize(i, Builder().WithTypeConverter(new Strings())), true),
        ["Deserialize with a converter and a tag mapping"] = new(
            i => Deserialize(i, Builder().WithTypeConverter(new Strings()).WithTagMapping("!thing", typeof(Version))), true),
        ["Deserialize untyped"] = new(i => Deserialize(i, Builder(), typeof(object)), true, true),
        ["Deserialize into a class"] = new(
            i =>
            {
                if (i.Way == Way.Key)
                {
                    Deserialize(i, Builder().IgnoreUnmatchedProperties(), typeof(List<Holder>));
                }
                else
                {
                    Deserialize(i, Builder());
                }
            },
            true),
        ["Deserialize from a parser"] = new(
            i => Builder().Build().Deserialize(new Core.Parser(new StringReader(i.Yaml), Untrusted), i.Type), true),
        ["SharpYaml Deserialize"] = new(
            i => Sharp.YamlSerializer.Deserialize(i.Yaml, i.Type, new Sharp.YamlSerializerOptions { Limits = Untrusted }), true),
        ["SharpYaml Deserialize untyped"] = new(
            i => Sharp.YamlSerializer.Deserialize<object>(i.Yaml, new Sharp.YamlSerializerOptions { Limits = Untrusted }), true),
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
            long most = (row.OwnBound > 0 ? row.OwnBound : Multiple) * Untrusted.AliasByteBudget(System.Text.Encoding.UTF8.GetByteCount(input.Yaml));
            long before = GC.GetAllocatedBytesForCurrentThread();
            Exception? error = Record.Exception(() => row.Read(input));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            bool refused = false;
            for (Exception? e = error; e is not null; e = e.InnerException)
            {
                refused |= e.Message.Contains("AliasByteFloor", StringComparison.Ordinal);
            }

            if (allocated > most)
            {
                failures.Add($"{part} {way}: allocated {allocated:N0}, more than {most:N0}{(refused ? ", although refused" : "")}");
            }
            else if (error is not null && !refused && !(row.OwnBound > 0 && error is Core.MaximumRecursionLevelReachedException) && !((row.RefusesUnknownTags || input.Way == Way.Member) && input.Tagged && error is Core.YamlException))
            {
                failures.Add($"{part} {way}: {error.GetType().Name}: {error.Message[..Math.Min(150, error.Message.Length)]}");
            }
            else if (error is null && row.Follows)
            {
                failures.Add($"{part} {way}: read without a refusal, allocating {allocated:N0}");
            }
        }

        Assert.True(failures.Count == 0, name + ": " + failures.Count + " cells\n" + string.Join("\n", failures));
    }
}
