using System.Text;
using System.Text.Json;
using OneYaml.Serialization.Metadata;
using Xunit;

namespace OneYaml.Tests;

public sealed class SharedBudgetDocument
{
    public List<int>? A { get; set; }

    public List<List<int>>? B { get; set; }
}

[YamlSerializable(typeof(SharedBudgetDocument))]
internal sealed partial class SharedBudgetContext : YamlSerializerContext;

// Under YamlLimits.Untrusted, and under copies of it, the documents of one file share one alias budget.
public class AliasBudgetStreamTests
{
    // Each document stands for 1,020 nodes through its aliases, so 99 of them pass the floor of 100,000.
    private const int Over = 150;
    private const int Under = 90;

    private static string Stream(int documents)
    {
        string one = "a: &a [" + string.Join(", ", Enumerable.Repeat("1", 50)) + "]\nb: [" + string.Join(", ", Enumerable.Repeat("*a", 20)) + "]\n";
        return string.Concat(Enumerable.Repeat("---\n" + one, documents));
    }

    private static YamlSerializerOptions With(YamlLimits limits) => new() { Limits = limits };

    private static YamlDocument Parse(string text, YamlLimits limits) =>
        YamlDocument.Parse(text, new YamlDocumentOptions { Limits = limits });

    private static void AssertRefused(Action read)
    {
        YamlException e = Assert.Throws<YamlException>(read);
        Assert.Equal(YamlErrorCategory.Limit, e.Category);
        Assert.True(e.IsAliasBudget);
        Assert.Contains("All documents of a file share this budget", e.Message, StringComparison.Ordinal);
        Assert.Contains("raise AliasNodeFloor or AliasByteFloor", e.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string> Forms => ["string", "bytes", "stream", "reader", "async", "generated", "object"];

    private static async Task<int> ReadAll(string form, string text, YamlLimits limits)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        YamlSerializerOptions options = With(limits);
        switch (form)
        {
            case "string":
                return YamlSerializer.DeserializeAll<SharedBudgetDocument>(text, options).Count;
            case "bytes":
                return YamlSerializer.DeserializeAll<SharedBudgetDocument>(utf8, options).Count;
            case "stream":
                return YamlSerializer.DeserializeAll<SharedBudgetDocument>(new MemoryStream(utf8), options).Count;
            case "reader":
                return YamlSerializer.DeserializeAll<SharedBudgetDocument>(new StringReader(text), options).Count;
            case "async":
                int count = 0;
                await foreach (SharedBudgetDocument? _ in YamlSerializer.DeserializeAllAsync<SharedBudgetDocument>(new MemoryStream(utf8), options, TestContext.Current.CancellationToken))
                {
                    count++;
                }

                return count;
            case "generated":
                var context = new SharedBudgetContext(options);
                return YamlSerializer.DeserializeAll(utf8, (YamlTypeInfo<SharedBudgetDocument>)context.GetTypeInfo(typeof(SharedBudgetDocument))!).Count;
            default:
                return YamlSerializer.DeserializeAll<object>(text, options).Count;
        }
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Every_way_of_reading_all_documents_shares_the_budget(string form)
    {
        YamlException e = await Assert.ThrowsAsync<YamlException>(() => ReadAll(form, Stream(Over), YamlLimits.Untrusted));
        Assert.True(e.IsAliasBudget);
        Assert.Equal(Over, await ReadAll(form, Stream(Over), YamlLimits.Default));
        Assert.Equal(Under, await ReadAll(form, Stream(Under), YamlLimits.Untrusted));
    }

    [Fact]
    public void One_document_just_under_the_budget_is_read()
    {
        string text = "a: &a [" + string.Join(", ", Enumerable.Repeat("1", 50)) + "]\nb: [" + string.Join(", ", Enumerable.Repeat("*a", 1950)) + "]\n";
        Assert.Equal(1950, YamlSerializer.Deserialize<SharedBudgetDocument>(text, With(YamlLimits.Untrusted))!.B!.Count);
        using YamlDocument doc = Parse(text, YamlLimits.Untrusted);
        Assert.Equal(1950, doc.Root.Deserialize<SharedBudgetDocument>()!.B!.Count);
        Assert.Equal(1950, doc.Root.Deserialize<SharedBudgetDocument>()!.B!.Count);
    }

    [Fact]
    public void Many_documents_with_a_few_small_aliases_are_read()
    {
        string text = string.Concat(Enumerable.Repeat("---\nx: &x {a: 1, b: 2}\ny: *x\nz: *x\n", 5_000));
        Assert.Equal(5_000, YamlSerializer.DeserializeAll<object>(text, With(YamlLimits.Untrusted)).Count);
        using YamlDocument doc = Parse(text, YamlLimits.Untrusted);
        Assert.All(doc.Documents, d => Assert.NotNull(d.Deserialize<object>()));
    }

    // The smallest file of its shape that is newly refused: 953 documents, 4,765 aliases.
    [Fact]
    public void A_shared_block_of_defaults_in_each_document_is_refused_from_953_documents()
    {
        string one = "---\ndefaults: &d {" + string.Join(", ", Enumerable.Range(0, 10).Select(i => "k" + i + ": 1")) + "}\n"
            + string.Concat(Enumerable.Range(1, 5).Select(i => "s" + i + ": *d\n"));
        string Repeated(int documents) => string.Concat(Enumerable.Repeat(one, documents));
        Assert.Equal(952, YamlSerializer.DeserializeAll<object>(Repeated(952), With(YamlLimits.Untrusted)).Count);
        AssertRefused(() => YamlSerializer.DeserializeAll<object>(Repeated(953), With(YamlLimits.Untrusted)));
    }

    [Fact]
    public void Copies_of_the_untrusted_limits_share_and_limits_built_anew_do_not()
    {
        AssertRefused(() => YamlSerializer.DeserializeAll<object>(Stream(Over), With(YamlLimits.Untrusted with { MaxDepth = 64 })));
        AssertRefused(() => YamlSerializer.DeserializeAll<object>(Stream(Over), With(YamlLimits.Untrusted with { AliasNodeFloor = 120_000 })));
        Assert.Equal(Over, YamlSerializer.DeserializeAll<object>(Stream(Over), With(YamlLimits.Untrusted with { AliasNodeFloor = 200_000 })).Count);

        var built = new YamlLimits { AliasNodeFactor = 2, AliasNodeFloor = 100_000, AliasByteFactor = 2, AliasByteFloor = 8L * 1024 * 1024 };
        Assert.Equal(Over, YamlSerializer.DeserializeAll<object>(Stream(Over), With(built)).Count);
    }

    [Fact]
    public void The_mark_is_part_of_equality_and_not_of_the_text()
    {
        YamlLimits copy = YamlLimits.Untrusted with { };
        Assert.Equal(YamlLimits.Untrusted, copy);
        Assert.True(copy.SharesAliasBudget);
        Assert.NotEqual(YamlLimits.Default, YamlLimits.Default with { SharesAliasBudget = true });
        Assert.DoesNotContain("Shares", YamlLimits.Untrusted.ToString(), StringComparison.Ordinal);
        Assert.True(YamlLimits.Stricter(YamlLimits.Default, YamlLimits.Untrusted).SharesAliasBudget);
        Assert.True(YamlLimits.Stricter(YamlLimits.Untrusted, YamlLimits.Default).SharesAliasBudget);
        Assert.False(YamlLimits.Stricter(YamlLimits.Default, YamlLimits.None).SharesAliasBudget);
    }

    private static int DecodeUntilRefused(IEnumerable<YamlNode> documents, Func<YamlNode, object?> decode)
    {
        int read = 0;
        AssertRefused(() =>
        {
            foreach (YamlNode document in documents)
            {
                Assert.NotNull(decode(document));
                read++;
            }
        });
        return read;
    }

    [Fact]
    public void Decoding_the_documents_of_a_file_one_by_one_shares_the_budget_in_any_order()
    {
        using YamlDocument forward = Parse(Stream(Over), YamlLimits.Untrusted);
        Assert.Equal(98, DecodeUntilRefused(forward.Documents, d => d.Deserialize<SharedBudgetDocument>()));
        using YamlDocument backward = Parse(Stream(Over), YamlLimits.Untrusted);
        Assert.Equal(98, DecodeUntilRefused(backward.Documents.Reverse(), d => d.Deserialize<object>()));
        using YamlDocument nodes = Parse(Stream(Over), YamlLimits.Untrusted);
        Assert.Equal(98, DecodeUntilRefused(nodes.Documents, d => d["b"].Deserialize<List<List<int>>>()));
    }

    [Fact]
    public void Options_with_untrusted_limits_share_over_a_document_opened_with_the_default_ones()
    {
        using YamlDocument doc = Parse(Stream(Over), YamlLimits.Default);
        Assert.Equal(98, DecodeUntilRefused(doc.Documents, d => d.Deserialize<SharedBudgetDocument>(With(YamlLimits.Untrusted))));

        // The default settings still give each document its own.
        Assert.All(doc.Documents, d => Assert.NotNull(d.Deserialize<SharedBudgetDocument>()));
    }

    [Fact]
    public void Reading_nodes_through_aliases_shares_the_budget()
    {
        using YamlDocument doc = Parse(Stream(Over), YamlLimits.Untrusted);
        Assert.Equal(98, DecodeUntilRefused(doc.Documents, d => d["b"].Items.Count(item => item.Items.Count() == 50) == 20 ? d : null));
    }

    // An honest file read over and over is never refused: reading a document again adds nothing.
    [Fact]
    public void A_thousand_reads_of_a_file_add_up_to_one()
    {
        string text = Stream(Under);
        using YamlDocument doc = Parse(text, YamlLimits.Untrusted);
        for (int round = 0; round < 1_000; round++)
        {
            YamlNode document = doc.Documents[round % Under];
            Assert.NotNull(document.Deserialize<SharedBudgetDocument>());
            Assert.Equal(50, document["b"][0].Items.Count());
            Assert.Equal(1, doc.Get<int>("/b/19/49", round % Under));
        }

        Assert.All(doc.Documents, d => Assert.NotNull(d.Deserialize<object>()));
        for (int round = 0; round < 1_000; round++)
        {
            Assert.NotNull(doc.Documents[0].Deserialize<object>());
            Assert.NotNull(doc.Documents[Under - 1].Deserialize<SharedBudgetDocument>());
        }
    }

    // Early documents are read again after later ones have filled a budget that the factor, not the floor, decides.
    [Fact]
    public void A_document_is_read_again_when_the_others_have_filled_the_budget()
    {
        string one = "---\na: &a [1, 2, 3, 4, 5, 6, 7, 8, 9]\nb: [*a, *a]\n";
        var limits = YamlLimits.Untrusted with { AliasNodeFloor = 0, AliasNodeFactor = 1 };
        using YamlDocument doc = Parse(string.Concat(Enumerable.Repeat(one, 40)), limits);
        int read = 0;
        AssertRefused(() =>
        {
            foreach (YamlNode document in doc.Documents)
            {
                Assert.NotNull(document.Deserialize<SharedBudgetDocument>());
                read++;
            }
        });
        Assert.InRange(read, 2, 39);
        for (int d = 0; d < read; d++)
        {
            Assert.NotNull(doc.Documents[d].Deserialize<SharedBudgetDocument>());
        }
    }

    private static void AssertCopyRefused(Action copy)
    {
        YamlException e = Assert.Throws<YamlException>(copy);
        Assert.Equal(YamlErrorCategory.Limit, e.Category);
        Assert.Contains("All documents of a file share this budget", e.Message, StringComparison.Ordinal);
    }

    private const string Copy = "[{\"op\": \"copy\", \"from\": \"/a\", \"path\": \"/c\"}]";

    private static string Copied(int documents) =>
        string.Concat(Enumerable.Repeat("---\na: [" + string.Join(", ", Enumerable.Repeat("1", 50)) + "]\n", documents));

    [Fact]
    public void A_patch_counts_once_however_often_it_is_applied_and_adds_up_over_documents()
    {
        // A copy of the list counts its 51 nodes: two documents of them fit in 120, three don't.
        var limits = YamlLimits.Untrusted with { AliasNodeFloor = 120, AliasNodeFactor = 0 };
        using YamlDocument doc = Parse(Copied(3), limits);
        for (int round = 0; round < 1_000; round++)
        {
            doc.ApplyPatch(Copy, 0);
        }

        doc.ApplyPatch(Copy, 1);
        string before = doc.ToString();
        AssertCopyRefused(() => doc.ApplyPatch(Copy, 2));
        Assert.Equal(before, doc.ToString());
        doc.ApplyPatch(Copy, 0);

        using YamlDocument own = Parse(Copied(3), limits with { SharesAliasBudget = false });
        for (int d = 0; d < 3; d++)
        {
            own.ApplyPatch(Copy, d);
        }
    }

    [Fact]
    public void Copying_a_node_counts_towards_the_documents_it_comes_from()
    {
        var limits = YamlLimits.Untrusted with { AliasNodeFloor = 120, AliasNodeFactor = 0 };
        using YamlDocument source = Parse(Copied(3), limits);
        using YamlDocument target = YamlDocument.Parse("x: 0\n");
        for (int round = 0; round < 1_000; round++)
        {
            target.Set("/x", source.Documents[0]["a"]);
        }

        target.Set("/x", source.Documents[1]["a"]);
        AssertCopyRefused(() => target.Set("/x", source.Documents[2]["a"]));
    }

    [Fact]
    public void A_document_read_or_decoded_again_is_counted_once()
    {
        using YamlDocument doc = Parse(Stream(Under), YamlLimits.Untrusted);
        for (int round = 0; round < 3; round++)
        {
            Assert.All(doc.Documents, d => Assert.Equal(20, d["b"].Items.Count(item => item.Items.Count() == 50)));
            Assert.All(doc.Documents, d => Assert.NotNull(d.Deserialize<SharedBudgetDocument>()));
        }
    }

    public sealed class Nested
    {
        public int Count { get; set; }
    }

    // Decodes the document being read once more, from inside its own reading.
    private sealed class NestedDecoder(YamlDocument file, YamlSerializerOptions inner) : YamlConverter<Nested>
    {
        private int _next;

        public override Nested Read(ref Utf8YamlReader reader, Type typeToConvert, YamlSerializerOptions options)
        {
            reader.Skip();
            Assert.NotNull(file.Documents[_next++].Deserialize<SharedBudgetDocument>(inner));
            return new Nested { Count = 1 };
        }

        public override void Write(Utf8YamlEmitter writer, Nested value, YamlSerializerOptions options) => throw new NotSupportedException();
    }

    [Fact]
    public void A_converter_decoding_its_own_document_again_is_counted_once()
    {
        using YamlDocument doc = Parse(Stream(Under), YamlLimits.Untrusted);
        var options = new YamlSerializerOptions { Limits = YamlLimits.Untrusted };
        options.Converters.Add(new NestedDecoder(doc, With(YamlLimits.Untrusted)));
        Assert.All(doc.Documents, d => Assert.Equal(1, d.Deserialize<Nested>(options)!.Count));
    }

    public sealed class Trigger;

    public sealed class Holding
    {
        public object? E { get; set; }

        public Trigger? T { get; set; }
    }

    // Runs other work in the middle of a reading, after what stands before it has been read.
    private sealed class Meanwhile(Action work) : YamlConverter<Trigger>
    {
        public override Trigger Read(ref Utf8YamlReader reader, Type typeToConvert, YamlSerializerOptions options)
        {
            reader.Skip();
            work();
            return new Trigger();
        }

        public override void Write(Utf8YamlEmitter writer, Trigger value, YamlSerializerOptions options) => throw new NotSupportedException();
    }

    // Another document is decoded while the first is half read, so the first is checked again when it is done: what
    // it merged is not in the ledger before then.
    [Fact]
    public void A_decoding_that_another_overtook_is_refused_when_it_finishes()
    {
        string keys = string.Join(", ", Enumerable.Range(1, 20).Select(i => "k" + i + ": 1"));
        string one = "---\ne:\n  a: &a {" + keys + "}\n  b: {<<: *a}\nt: 1\n";
        var limits = YamlLimits.Untrusted with { AliasNodeFactor = 0, AliasNodeFloor = 110 };
        using YamlDocument doc = YamlDocument.Parse(one + one, new YamlDocumentOptions { Limits = limits });
        var inner = new YamlSerializerOptions { MergeKeys = true, Limits = limits };
        inner.Converters.Add(new Meanwhile(() => { }));
        var outer = new YamlSerializerOptions { MergeKeys = true, Limits = limits };
        outer.Converters.Add(new Meanwhile(() => Assert.NotNull(doc.Documents[1].Deserialize<Holding>(inner))));
        AssertRefused(() => doc.Documents[0].Deserialize<Holding>(outer));
    }

    // Merged entries are charged by the binding and not by reading nodes, so bindings have to add them up.
    [Fact]
    public void Merged_entries_add_up_over_documents_decoded_one_by_one()
    {
        string keys = string.Join(", ", Enumerable.Range(1, 20).Select(i => "k" + i + ": 1"));
        string one = "---\ne:\n  a: &a {" + keys + "}\n  b: {<<: *a}\n";
        var limits = YamlLimits.Untrusted with { AliasNodeFactor = 0, AliasNodeFloor = 150 };
        var options = new YamlSerializerOptions { MergeKeys = true, Limits = limits };
        using YamlDocument doc = YamlDocument.Parse(one + one + one, new YamlDocumentOptions { Limits = limits });
        Assert.NotNull(doc.Documents[0].Deserialize<AliasBudgetMarkerTests.Holder>(options));
        Assert.NotNull(doc.Documents[1].Deserialize<AliasBudgetMarkerTests.Holder>(options));
        AssertRefused(() => doc.Documents[2].Deserialize<AliasBudgetMarkerTests.Holder>(options));
    }

    // Escapes are charged only where an alias can repeat them: an alias in an earlier document repeats nothing here.
    [Fact]
    public void Aliases_of_an_earlier_document_do_not_make_a_later_one_pay_for_json_escapes()
    {
        string text = "- &a x\n- *a\n---\n- \"" + string.Concat(Enumerable.Repeat("\\x01", 500)) + "\"\n";
        var limits = YamlLimits.Untrusted with { AliasByteFactor = 0, AliasByteFloor = 200 };
        Assert.Equal(2, YamlSerializer.DeserializeAll<JsonElement>(text, With(limits)).Count);
    }
}
