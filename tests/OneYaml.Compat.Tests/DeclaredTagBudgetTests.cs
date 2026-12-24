using Xunit;
using Cm = global::OneYaml.Compat.YamlDotNet.RepresentationModel;
using CmS = global::OneYaml.Compat.YamlDotNet.Serialization;
using Core = global::OneYaml.Compat.YamlDotNet.Core;
using Sharp = global::OneYaml.Compat.SharpYaml;

namespace OneYaml.Compat.Tests;

// Written-out tags that use a declared handle count against the alias byte budget here too.
public class DeclaredTagBudgetTests
{
    private static string Long(bool distinct) =>
        "%TAG !e! tag:x.org,2000:" + new string('p', 200_000) + "\n---\n"
        + string.Concat(Enumerable.Range(0, 4000).Select(i => distinct ? $"- !e!t{i} 1\n" : "- !e!a 1\n"));

    private static IEnumerable<Action> YamlDotNetRoutes(string yaml, global::OneYaml.YamlLimits limits)
    {
        yield return () => new Cm.YamlStream().Load(new StringReader(yaml), limits);
        yield return () => new CmS.DeserializerBuilder().WithLimits(limits).Build().Deserialize<object>(yaml);
        yield return () =>
        {
            var parser = new Core.Parser(new StringReader(yaml), limits);
            while (parser.MoveNext())
            {
            }
        };
    }

    private static Action SharpYamlRoute(string yaml, global::OneYaml.YamlLimits limits) =>
        () => Sharp.YamlSerializer.Deserialize<object>(yaml, new Sharp.YamlSerializerOptions { Limits = limits });

    private static string Document(int tags, string prefix) =>
        "%TAG !e! " + prefix + "\n---\n" + string.Concat(Enumerable.Repeat("- !e!a 1\n", tags)) + "...\n";

    // Each document is well inside the budget on its own; together they are not. SharpYaml's reads hand out the
    // first document only, so only that one is counted there.
    [Fact]
    public void Many_documents_do_not_each_start_a_new_count_when_all_are_returned()
    {
        string yaml = string.Concat(Enumerable.Repeat(Document(1000, "tag:x.org,2000:" + new string('p', 23_000)), 8));

        foreach (Action read in YamlDotNetRoutes(yaml, global::OneYaml.YamlLimits.Default))
        {
            Assert.Throws<Core.AliasExpansionLimitExceededException>(read);
        }

        SharpYamlRoute(yaml, global::OneYaml.YamlLimits.Default)();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_ordinary_stream_of_many_tagged_documents_loads(bool untrusted)
    {
        const string prefix = "tag:schemas.example.com,2026:warehouse/inventory/definitions/v2.1/";
        string yaml = string.Concat(Enumerable.Repeat(Document(4, prefix), 5000));
        global::OneYaml.YamlLimits limits = untrusted ? global::OneYaml.YamlLimits.Untrusted : global::OneYaml.YamlLimits.Default;

        var stream = new Cm.YamlStream();
        stream.Load(new StringReader(yaml), limits);
        Assert.Equal(5000, stream.Documents.Count);
        Assert.Equal(prefix + "a", ((Cm.YamlSequenceNode)stream.Documents[4999].RootNode).Children[3].Tag.Value);
        var parser = new Core.Parser(new StringReader(yaml), limits);
        while (parser.MoveNext())
        {
        }

        SharpYamlRoute(yaml, limits)();
    }

    // Ten aliases of one tag of about 1,000 bytes: 10,000 bytes and more, whichever way the tag is long.
    public static TheoryData<string, bool> LongTags()
    {
        string long1000 = new('q', 999);
        string handle = "!" + new string('h', 998) + "!";
        var data = new TheoryData<string, bool>();
        foreach (bool mapped in new[] { false, true })
        {
            data.Add("- &a !" + long1000 + " 1\n", mapped);
            data.Add("%TAG !e! tag:x.org,2000:" + new string('q', 985) + "\n---\n- &a !e!x 1\n", mapped);
            data.Add("%TAG " + handle + " t:\n---\n- &a " + handle + "x 1\n", mapped);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(LongTags))]
    public void An_alias_of_a_long_tagged_node_counts_its_tag(string head, bool mapped)
    {
        string yaml = head + string.Concat(Enumerable.Repeat("- *a\n", 10));
        CmS.IDeserializer Build(long budget)
        {
            var builder = new CmS.DeserializerBuilder().WithLimits(Bytes(budget));
            return (mapped ? builder.WithTagMapping("!thing", typeof(Version)) : builder).Build();
        }

        Assert.Equal(11, Build(20_000).Deserialize<List<int>>(yaml).Count);
        Assert.Throws<Core.AliasExpansionLimitExceededException>(() => Build(5_000).Deserialize<List<int>>(yaml));
    }

    private sealed record Holder(int Value);

    // Reads the sequence under an alias again on every use, so each use looks the tag below it up again.
    private sealed class HolderConverter : CmS.IYamlTypeConverter
    {
        public bool Accepts(Type type) => type == typeof(Holder);

        public object? ReadYaml(Core.IParser parser, Type type, CmS.ObjectDeserializer rootDeserializer)
        {
            Core.ParserExtensions.Consume<Core.Events.SequenceStart>(parser);
            var holder = new Holder((int)rootDeserializer(typeof(int))!);
            Core.ParserExtensions.Consume<Core.Events.SequenceEnd>(parser);
            return holder;
        }

        public void WriteYaml(Core.IEmitter emitter, object? value, Type type, CmS.ObjectSerializer serializer) => throw new NotSupportedException();
    }

    [Fact]
    public void An_alias_counts_the_written_out_tags_below_its_target()
    {
        string yaml = "%TAG !e! tag:x.org,2000:" + new string('q', 985) + "\n---\n- &a [!e!x 1]\n" + string.Concat(Enumerable.Repeat("- *a\n", 10));
        CmS.IDeserializer Build(long budget) => new CmS.DeserializerBuilder().WithLimits(Bytes(budget))
            .WithTypeConverter(new HolderConverter()).WithTagMapping("!thing", typeof(Version)).Build();

        Assert.Equal(11, Build(20_000).Deserialize<List<Holder>>(yaml).Count);
        Assert.Throws<Core.AliasExpansionLimitExceededException>(() => Build(5_000).Deserialize<List<Holder>>(yaml));
    }

    private sealed record Tree(string Text, Tree? Child);

    private sealed class Trees : CmS.IYamlTypeConverter
    {
        public bool Accepts(Type type) => type == typeof(Tree);

        public object? ReadYaml(Core.IParser parser, Type type, CmS.ObjectDeserializer rootDeserializer)
        {
            Core.ParserExtensions.Consume<Core.Events.MappingStart>(parser);
            Core.ParserExtensions.Consume<Core.Events.Scalar>(parser);
            string text = Core.ParserExtensions.Consume<Core.Events.Scalar>(parser).Value;
            Tree? child = null;
            if (parser.Current is Core.Events.Scalar)
            {
                Core.ParserExtensions.Consume<Core.Events.Scalar>(parser);
                child = (Tree?)rootDeserializer(typeof(Tree));
            }

            Core.ParserExtensions.Consume<Core.Events.MappingEnd>(parser);
            return new Tree(text, child);
        }

        public void WriteYaml(Core.IEmitter emitter, object? value, Type type, CmS.ObjectSerializer serializer) => throw new NotSupportedException();
    }

    // A converter that reads its children through the deserializer, on 1 MB of text 200 levels deep.
    [Fact]
    public void A_recursive_converter_does_not_copy_the_text_below_it_at_every_level()
    {
        string yaml = string.Concat(Enumerable.Repeat("{v: " + new string('x', 5_000) + ", c: ", 199)) + "{v: end" + new string('}', 200);
        CmS.IDeserializer deserializer = new CmS.DeserializerBuilder().WithMaximumRecursion(1_000).WithTypeConverter(new Trees()).Build();

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.NotNull(deserializer.Deserialize<Tree>(yaml).Child);

        // The text, its bytes, the tree and each string once; not the text below every one of 200 levels.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 20_000_000);
    }

    [Fact]
    public void A_converter_value_with_an_alias_inside_counts_its_nodes()
    {
        CmS.IDeserializer deserializer = new CmS.DeserializerBuilder().WithLimits(global::OneYaml.YamlLimits.Untrusted)
            .WithTypeConverter(new Members()).Build();

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<Core.AliasExpansionLimitExceededException>(() => deserializer.Deserialize<List<Member>>("- {k: &a [" + string.Join(",", Enumerable.Repeat("[]", 30_000)) + "]}\n" + string.Concat(Enumerable.Repeat("- {k: *a}\n", 300))));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000_000);
    }

    private sealed record Member(object? Value);

    // Reads {k: value} by itself and hands the value to the deserializer.
    private sealed class Members : CmS.IYamlTypeConverter
    {
        public bool Accepts(Type type) => type == typeof(Member);

        public object? ReadYaml(Core.IParser parser, Type type, CmS.ObjectDeserializer rootDeserializer)
        {
            Core.ParserExtensions.Consume<Core.Events.MappingStart>(parser);
            Core.ParserExtensions.Consume<Core.Events.Scalar>(parser);
            var member = new Member(rootDeserializer(typeof(object)));
            Core.ParserExtensions.Consume<Core.Events.MappingEnd>(parser);
            return member;
        }

        public void WriteYaml(Core.IEmitter emitter, object? value, Type type, CmS.ObjectSerializer serializer) => throw new NotSupportedException();
    }

    private static global::OneYaml.YamlLimits Bytes(long budget) =>
        global::OneYaml.YamlLimits.Default with { AliasByteFactor = 0, AliasByteFloor = budget };

    [Fact]
    public void A_parser_bound_under_stricter_limits_is_held_to_them()
    {
        // Ten tags of 1,000 bytes.
        string yaml = Document(10, "tag:x.org,2000:" + new string('p', 984));
        var strict = global::OneYaml.YamlLimits.Default with { AliasByteFactor = 0, AliasByteFloor = 9_999 };

        var parser = new Core.Parser(new StringReader(yaml));
        parser.MoveNext();
        parser.MoveNext();
        parser.MoveNext();
        Assert.Throws<Core.AliasExpansionLimitExceededException>(() => new CmS.DeserializerBuilder().WithLimits(strict).Build().Deserialize<object>(parser));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Long_tags_are_refused_before_their_text_is_built(bool untrusted)
    {
        global::OneYaml.YamlLimits limits = untrusted ? global::OneYaml.YamlLimits.Untrusted : global::OneYaml.YamlLimits.Default;
        foreach (bool distinct in new[] { false, true })
        {
            string yaml = Long(distinct);
            foreach (Action read in YamlDotNetRoutes(yaml, limits))
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                Assert.Throws<Core.AliasExpansionLimitExceededException>(read);
                Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 20_000_000);
            }

            long start = GC.GetAllocatedBytesForCurrentThread();
            Sharp.YamlException e = Assert.Throws<Sharp.YamlException>(SharpYamlRoute(yaml, limits));
            Assert.Contains("AliasByteFloor", e.Message, StringComparison.Ordinal);
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - start, 0, 20_000_000);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_document_with_thousands_of_ordinary_long_tags_loads(bool untrusted)
    {
        const string prefix = "tag:schemas.example.com,2026:warehouse/inventory/definitions/v2.1/";
        string yaml = "%TAG !inv! " + prefix + "\n---\n" + string.Concat(Enumerable.Range(0, 20_000)
            .Select(i => $"- !inv!pallet-record {{id: {i}, sku: AB-{i % 1000}, count: 4}}\n"));
        global::OneYaml.YamlLimits limits = untrusted ? global::OneYaml.YamlLimits.Untrusted : global::OneYaml.YamlLimits.Default;

        SharpYamlRoute(yaml, limits)();

        var stream = new Cm.YamlStream();
        stream.Load(new StringReader(yaml), limits);
        var items = (Cm.YamlSequenceNode)stream.Documents[0].RootNode;
        Assert.Equal(20_000, items.Children.Count(n => n.Tag.Value == prefix + "pallet-record"));

        var parser = new Core.Parser(new StringReader(yaml), limits);
        while (parser.MoveNext())
        {
        }

        // The typed reader refuses a tag nobody registered, as the original library does; registered, it loads.
        object? read = new CmS.DeserializerBuilder().WithLimits(limits).WithTagMapping(prefix + "pallet-record", typeof(Dictionary<string, object>)).Build().Deserialize<object>(yaml);
        Assert.Equal(20_000, Assert.IsType<List<object>>(read).Count);
    }
}
