using System.Text;
using Xunit;

namespace OneYaml.Tests;

/// <summary>
/// In a document that declares <c>%TAG</c>, the written-out length of every tag that uses a declared handle counts
/// against the alias byte budget, together with what aliases expand to.
/// </summary>
public class DeclaredTagBudgetTests
{
    // "tag:x.org,2000:" and 85 more bytes: with the one-byte suffix each tag comes to 101 bytes.
    private static readonly string Prefix = "tag:x.org,2000:" + new string('p', 85);

    private static YamlLimits Bytes(long budget) => YamlLimits.Default with { AliasByteFactor = 0, AliasByteFloor = budget };

    private static YamlSerializerOptions Options(long budget) => new() { Limits = Bytes(budget) };

    private static string Tagged(int count, string prefix) =>
        "%TAG !e! " + prefix + "\n---\n" + string.Concat(Enumerable.Repeat("- !e!a 1\n", count));

    private static void AssertLimit(Action read, int line = 0, int column = 0)
    {
        YamlException e = Assert.Throws<YamlException>(read);
        Assert.Equal(YamlErrorCategory.Limit, e.Category);
        Assert.Contains("AliasByteFloor", e.Message, StringComparison.Ordinal);
        if (line != 0)
        {
            Assert.Equal((line, column), (e.Line, e.Column));
        }
    }

    /// <summary>Reads the tag of every node, as a converter may.</summary>
    private sealed class Tags : YamlConverter<List<string?>>
    {
        public override List<string?> Read(ref Utf8YamlReader reader, Type typeToConvert, YamlSerializerOptions options)
        {
            var tags = new List<string?>();
            int open = 0;
            do
            {
                if (reader.TokenType is YamlTokenKind.SequenceEnd or YamlTokenKind.MappingEnd)
                {
                    open--;
                }
                else
                {
                    if (reader.Tag is { } tag)
                    {
                        tags.Add(tag);
                    }

                    if (reader.TokenType is YamlTokenKind.SequenceStart or YamlTokenKind.MappingStart)
                    {
                        open++;
                    }
                }
            }
            while (open > 0 && reader.Read());

            return tags;
        }

        public override void Write(Utf8YamlEmitter emitter, List<string?> value, YamlSerializerOptions options) => throw new NotSupportedException();
    }

    private static YamlSerializerOptions WithTags(YamlLimits limits) => new() { Limits = limits, Converters = { new Tags() } };

    private const int ConverterRoute = 5;

    private static IEnumerable<Action> Routes(string yaml, YamlLimits limits)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(yaml);
        var options = new YamlSerializerOptions { Limits = limits };
        var documents = new YamlDocumentOptions { Limits = limits };
        yield return () => YamlSerializer.Deserialize<object>(yaml, options);
        yield return () => YamlSerializer.Deserialize<string[]>(utf8, options);
        yield return () => YamlSerializer.Deserialize<object>(new MemoryStream(utf8), options);
        yield return () => YamlSerializer.Deserialize<object>(new StringReader(yaml), options);
        yield return () => Assert.NotEmpty(YamlSerializer.DeserializeAll<object>(yaml, options));
        yield return () => YamlSerializer.Deserialize<List<string?>>(yaml, WithTags(limits));
        yield return () => YamlDocument.Parse(yaml, documents).Dispose();
        yield return () => YamlDocument.Parse(new MemoryStream(utf8), documents).Dispose();
    }

    [Fact]
    public void The_tags_may_come_to_the_whole_budget_and_not_a_byte_more()
    {
        string yaml = Tagged(10, Prefix);

        foreach (Action read in Routes(yaml, Bytes(1010)))
        {
            read();
        }

        // The tenth tag goes over: line 12, after "- ".
        foreach (Action read in Routes(yaml, Bytes(1009)))
        {
            AssertLimit(read, 12, 3);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Long_tags_are_refused_under_the_presets_before_their_text_is_built(bool untrusted)
    {
        YamlLimits limits = untrusted ? YamlLimits.Untrusted : YamlLimits.Default;

        // Tags that come to far more than either preset's budget.
        string repeated = Tagged(4000, "tag:x.org,2000:" + new string('p', 200_000));
        string distinct = repeated[..repeated.IndexOf("- ", StringComparison.Ordinal)]
            + string.Concat(Enumerable.Range(0, 4000).Select(i => $"- !e!t{i} 1\n"));

        foreach (string yaml in new[] { repeated, distinct })
        {
            foreach ((Action read, int route) in Routes(yaml, limits).Select((read, route) => (read, route)))
            {
                // A converter has read the tags that fit in the budget by the time one goes over, two bytes to a
                // character and once more while each is decoded. Everything else builds no tag text at all.
                long most = 20_000_000 + (route == ConverterRoute ? 3 * limits.AliasByteBudget(yaml.Length) : 0);
                long before = GC.GetAllocatedBytesForCurrentThread();
                AssertLimit(read);
                Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, most);
            }
        }
    }

    [Fact]
    public void The_count_runs_over_the_whole_stream()
    {
        string yaml = Tagged(5, Prefix) + "...\n" + Tagged(5, Prefix);

        Assert.NotEmpty(YamlSerializer.DeserializeAll<object>(yaml, Options(1010)));
        AssertLimit(() => YamlSerializer.DeserializeAll<object>(yaml, Options(1009)));
        AssertLimit(() => YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(1009) }).Dispose());
    }

    [Fact]
    public void Only_tags_that_use_a_declared_handle_count()
    {
        string none = "- !!str a\n- !local b\n- !<tag:x.org,2000:verbatim> c\n- ! d\n";
        string yaml = "%TAG !e! " + Prefix + "\n---\n" + none;

        foreach (Action read in Routes(yaml, Bytes(0)))
        {
            read();
        }

        // A redeclared built-in handle is a declared one.
        AssertLimit(() => YamlDocument.Parse("%TAG !! " + Prefix + "\n---\n!!a 1\n", new YamlDocumentOptions { Limits = Bytes(100) }).Dispose(), 3, 1);
        AssertLimit(() => YamlDocument.Parse("%TAG ! " + Prefix + "\n---\n!a 1\n", new YamlDocumentOptions { Limits = Bytes(100) }).Dispose(), 3, 1);
    }

    [Fact]
    public void Turning_off_the_alias_byte_limit_turns_this_off()
    {
        string yaml = Tagged(100, Prefix);

        foreach (YamlLimits limits in new[] { YamlLimits.None, Bytes(long.MaxValue), YamlLimits.Default with { AliasByteFloor = 0, AliasByteFactor = long.MaxValue } })
        {
            foreach (Action read in Routes(yaml, limits))
            {
                read();
            }
        }
    }

    // One tag of 101 bytes; the anchored sequence expands to 105 bytes (itself, its anchor name, the scalar's text and tag).
    [Theory]
    [InlineData("- &a [!e!a 1]\n- *a\n- *a\n", 311)]
    [InlineData("- &a [x]\n- *a\n- !e!a 1\n", 105)]
    [InlineData("- &a !e!a [1]\n- *a\n- *a\n", 311)]
    [InlineData("- &a !e!a {k: 1}\n- *a\n", 208)]
    public void Tags_and_aliases_share_one_budget(string body, int total)
    {
        string yaml = "%TAG !e! " + Prefix + "\n---\n" + body;

        YamlSerializer.Deserialize<object>(yaml, Options(total));
        AssertLimit(() => YamlSerializer.Deserialize<object>(yaml, Options(total - 1)));
        AssertLimit(() => YamlSerializer.Deserialize<List<string?>>(yaml, WithTags(Bytes(total - 1))));

        using YamlDocument fits = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(total) });
        fits.Root.Deserialize<List<object>>();

        using YamlDocument over = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(total - 1) });
        AssertLimit(() => over.Root.Deserialize<List<object>>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Many_aliases_to_a_node_with_a_long_tag_load(bool untrusted)
    {
        YamlLimits limits = untrusted ? YamlLimits.Untrusted : YamlLimits.Default;
        string yaml = "- &a !<tag:x.org,2000:" + new string('t', 185) + "> v\n" + string.Concat(Enumerable.Repeat("- *a\n", 1_000));

        Assert.Equal(1_001, YamlSerializer.Deserialize<List<string>>(yaml, new YamlSerializerOptions { Limits = limits })!.Count);
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = limits });
        Assert.All(document.Root.Items.Skip(1), item => Assert.Equal(200, item.Target.Tag!.Length));
        Assert.Equal(1_001, document.Root.Deserialize<List<string>>()!.Count);
    }

    [Fact]
    public void A_long_handle_counts_at_its_length_as_written_where_an_alias_brings_it_in()
    {
        // A handle of 1,000 bytes and a prefix of two: each tag is 3 bytes written out and 1,001 as written.
        string handle = "!" + new string('h', 998) + "!";
        string yaml = "%TAG " + handle + " t:\n---\n- &a [" + handle + "x 1]\n- *a\n- *a\n- *a\n";

        // RawTag through a document view.
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(3 + (2 * 1005)) });
        List<YamlNode> items = [.. document.Root.Items];
        Assert.Equal(1001, items[1].Items.Single().RawTag!.Length);
        Assert.Equal(1001, items[2].Items.Single().RawTag!.Length);
        AssertLimit(() => _ = items[3].Items.Single());

        // Text and document count alike: the tag once, then three times the sequence, the scalar and the tag as written.
        const int total = 3 + (3 * (2 + 2 + 1001));
        YamlSerializer.Deserialize<object>(yaml, Options(total));
        AssertLimit(() => YamlSerializer.Deserialize<object>(yaml, Options(total - 1)));
        using YamlDocument fits = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(total) });
        fits.Root.Deserialize<List<object>>();
        using YamlDocument over = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(total - 1) });
        AssertLimit(() => over.Root.Deserialize<List<object>>());
    }

    [Fact]
    public void A_long_tag_reached_through_an_alias_counts_each_time()
    {
        string yaml = "%TAG !e! tag:x.org,2000:" + new string('p', 985) + "\n---\n- &a [!e!a 1]\n- *a\n- *a\n- *a\n";

        // The tag once where it is written, and twice more through aliases.
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(1001 + (2 * 1005)) });
        List<YamlNode> items = [.. document.Root.Items];
        Assert.Equal(1001, items[1].Items.Single().Tag!.Length);
        Assert.Equal(1001, items[2].Items.Single().Tag!.Length);
        AssertLimit(() => _ = items[3].Items.Single());
    }

    [Fact]
    public void An_edited_document_still_counts_its_tags()
    {
        string yaml = "%TAG !e! " + Prefix + "\n---\nk: &a [!e!a 1]\nl: *a\nn: 1\n";
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(206) });
        document.Root["n"] = 2;
        document.Root["m"] = 3;

        document.Root.Deserialize<Dictionary<string, object>>();
        using YamlDocument over = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(205) });
        over.Root["n"] = 2;
        AssertLimit(() => over.Root.Deserialize<Dictionary<string, List<string>>>());
    }

    // Eight documents, each with its own directive and each well inside the budget on its own: 23 MB of tags apiece
    // against 64 MiB.
    private static string ManyDocuments() => string.Concat(Enumerable.Repeat(
        Tagged(1000, "tag:x.org,2000:" + new string('p', 23_000)) + "...\n", 8));

    [Fact]
    public async Task Many_documents_do_not_each_start_a_new_count_when_all_are_returned()
    {
        string yaml = ManyDocuments();
        byte[] utf8 = Encoding.UTF8.GetBytes(yaml);

        AssertLimit(() => YamlDocument.Parse(yaml).Dispose());
        AssertLimit(() => YamlSerializer.DeserializeAll<object>(yaml));
        AssertLimit(() => YamlSerializer.DeserializeAll<object>(utf8));
        AssertLimit(() => YamlSerializer.DeserializeAll<object>(new MemoryStream(utf8)));
        AssertLimit(() => YamlSerializer.DeserializeAll<object>(new StringReader(yaml)));
        AssertLimit(() => YamlSerializer.DeserializeAll<List<string?>>(yaml, WithTags(YamlLimits.Default)));
        YamlException e = await Assert.ThrowsAsync<YamlException>(async () =>
        {
            await foreach (object? _ in YamlSerializer.DeserializeAllAsync<object>(new MemoryStream(utf8), cancellationToken: TestContext.Current.CancellationToken))
            {
                Assert.Fail("No document is handed out before all are read.");
            }
        });
        Assert.Equal(YamlErrorCategory.Limit, e.Category);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_ordinary_stream_of_many_tagged_documents_loads(bool untrusted)
    {
        const string prefix = "tag:schemas.example.com,2026:warehouse/inventory/definitions/v2.1/";
        string one = "%TAG !inv! " + prefix + "\n---\n"
            + string.Concat(Enumerable.Range(0, 4).Select(i => $"- !inv!pallet-record {{id: {i}, sku: AB-{i}, count: 4}}\n")) + "...\n";
        string yaml = string.Concat(Enumerable.Repeat(one, 5000));
        YamlLimits limits = untrusted ? YamlLimits.Untrusted : YamlLimits.Default;
        var options = new YamlSerializerOptions { Limits = limits };

        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = limits });
        Assert.Equal(5000, document.Documents.Count);
        Assert.Equal(prefix + "pallet-record", document.Documents[4999].Items.Last().Tag);
        Assert.Equal(5000, YamlSerializer.DeserializeAll<object>(yaml, options).Count);
        Assert.All(YamlSerializer.DeserializeAll<List<string?>>(yaml, WithTags(limits)), tags => Assert.Equal(4, tags!.Count));
        int read = 0;
        await foreach (object? _ in YamlSerializer.DeserializeAllAsync<object>(new MemoryStream(Encoding.UTF8.GetBytes(yaml)), options, TestContext.Current.CancellationToken))
        {
            read++;
        }

        Assert.Equal(5000, read);
    }

    /// <summary>Reads a sequence by handing each item to itself, as a converter for a tree of its own type does.</summary>
    private sealed class Nested : YamlConverter<Node>
    {
        public override Node Read(ref Utf8YamlReader reader, Type typeToConvert, YamlSerializerOptions options)
        {
            var node = new Node(reader.Tag, []);
            if (reader.TokenType == YamlTokenKind.SequenceStart)
            {
                while (reader.Read() && reader.TokenType != YamlTokenKind.SequenceEnd)
                {
                    node.Items.Add(Read(ref reader, typeToConvert, options));
                }
            }

            return node;
        }

        public override void Write(Utf8YamlEmitter emitter, Node value, YamlSerializerOptions options) => throw new NotSupportedException();
    }

    private sealed record Node(string? Tag, List<Node> Items);

    [Fact]
    public void Each_tag_counts_once_however_the_value_is_read()
    {
        // Six tags of 101 bytes, nested: exactly the budget.
        string yaml = "%TAG !e! " + Prefix + "\n---\n!e!a\n- !e!a [!e!a 1, !e!a 2]\n- !e!a [!e!a 3]\n";
        var options = new YamlSerializerOptions { Limits = Bytes(606), Converters = { new Nested() } };

        Assert.Equal(2, YamlSerializer.Deserialize<Node>(yaml, options)!.Items.Count);
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(606) });
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(2, document.Root.Deserialize<Node>(options)!.Items.Count);
            Assert.Single(document.Root[1].Deserialize<Node>(options)!.Items);
            Assert.Equal(2, document.Root.GetValue<List<List<int>>>().Count);
            Assert.All(document.Root.Items, item => Assert.Equal(101, item.Tag!.Length));
        }
    }

    [Theory]
    [InlineData("- &a [!e!a 1]\n- *a\n- *a\n", 311)]
    [InlineData("- &a !e!a [x]\n- *a\n- *a\n", 311)]
    [InlineData("- &a !e!a x\n- *a\n- *a\n", 306)]
    public void Tags_an_alias_repeats_inside_a_converter_value_count(string body, int most)
    {
        string yaml = "%TAG !e! " + Prefix + "\n---\n" + body;

        Assert.NotEmpty(YamlSerializer.Deserialize<List<string?>>(yaml, WithTags(Bytes(most + 3)))!);
        AssertLimit(() => YamlSerializer.Deserialize<List<string?>>(yaml, WithTags(Bytes(303))));
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(303) });
        AssertLimit(() => document.Root.Deserialize<List<string?>>(WithTags(Bytes(303))));
    }

    [Fact]
    public void Values_copied_moved_or_set_from_a_node_write_no_tag_out()
    {
        // 2,000 aliases of a node whose tag is 200,000 bytes written out.
        string yaml = "%TAG !e! tag:x.org,2000:" + new string('p', 200_000) + "\n---\nbig: &a !e!a [1, 2]\nall: ["
            + string.Join(", ", Enumerable.Repeat("*a", 2000)) + "]\n";
        using YamlDocument document = YamlDocument.Parse(yaml);
        long before = GC.GetAllocatedBytesForCurrentThread();
        document.ApplyPatch("""[{"op": "copy", "from": "/all", "path": "/copy"}, {"op": "move", "from": "/copy", "path": "/moved"}]""");
        // Set writes the aliases out, which follows each of them: the target's tag counts every time.
        AssertLimit(() => document.Set("/set", document.Root["all"]));

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 40_000_000);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(document.ToString(), "!e!a"));
        YamlDocument.Parse(document.ToUtf8Bytes()).Dispose();
    }

    [Fact]
    public void A_document_opened_without_limits_is_edited_without_them()
    {
        // 800 MB written out, far past the default budget; no operation may bring a default limit back.
        string yaml = "%TAG !e! tag:x.org,2000:" + new string('p', 200_000) + "\n---\nbig: &a ["
            + string.Join(", ", Enumerable.Repeat("!e!a 1", 4000)) + "]\nagain: *a\nn: 1\n";
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = YamlLimits.None });

        document.ApplyPatch("""
            [{"op": "add", "path": "/m", "value": 2}, {"op": "copy", "from": "/again", "path": "/copy"},
             {"op": "move", "from": "/copy", "path": "/moved"}, {"op": "test", "path": "/n", "value": 1},
             {"op": "replace", "path": "/n", "value": 3}, {"op": "remove", "path": "/moved"}]
            """);
        document.ApplyMergePatch("""{"k": 1, "m": null}""");
        document.Set("/s", 4);
        document.Root["t"] = 5;
        document.Remove("/t");

        Assert.Equal(3, document.Get<int>("/n"));
        Assert.Equal(4000, document.Root["again"].GetValue<List<int>>().Count);
    }

    [Fact]
    public void A_move_that_does_not_grow_the_document_is_not_refused_for_its_tags()
    {
        // Three times the input: room for the tags and for the copy that the move counts, but not for tags without the value.
        string yaml = "%TAG !e! " + Prefix + "\n---\nbig: " + new string('x', 1000)
            + "\nseq: [0]\ntags: [" + string.Join(", ", Enumerable.Repeat("!e!a 1", 10)) + "]\n";
        YamlLimits limits = YamlLimits.Default with { AliasByteFactor = 2, AliasByteFloor = 0 };
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = limits });

        document.ApplyPatch("""[{"op": "move", "from": "/big", "path": "/seq/0"}]""");

        Assert.Equal(1000, document.Get<string>("/seq/0")!.Length);
        YamlDocument.Parse(document.ToUtf8Bytes(), new YamlDocumentOptions { Limits = limits }).Dispose();

        // Taking the value away for good leaves too little input for the tags, and is refused.
        AssertLimit(() => document.Remove("/seq/0"));
        Assert.Equal(1000, document.Get<string>("/seq/0")!.Length);
    }

    [Fact]
    public void The_alias_count_starts_again_with_each_document()
    {
        // 102 bytes of aliases in the first document, then a tag of 101 bytes in the second.
        string yaml = "- &a " + new string('x', 100) + "\n- *a\n...\n%TAG !e! " + Prefix + "\n---\n- !e!a 1\n";

        Assert.Equal(2, YamlSerializer.DeserializeAll<object>(yaml, Options(102)).Count);
    }

    // A verbatim tag, a local tag and a secondary tag of about 1,000 bytes each, none with a declared handle.
    [Theory]
    [InlineData("!<tag:x.org,2000:", ">")]
    [InlineData("!", "")]
    [InlineData("!!", "")]
    public void Any_tag_an_alias_brings_in_counts(string before, string after)
    {
        string tag = before + new string('t', 1000) + after;
        string direct = "- " + tag + " 1\n- " + tag + " 2\n- " + tag + " 3\n";
        string yaml = "- &a [" + tag + " 1]\n- *a\n- *a\n";
        YamlLimits two = Bytes((2 * tag.Length) + 10);
        YamlLimits one = Bytes(tag.Length + 10);

        // Read directly, such tags are free.
        Assert.Equal(3, YamlSerializer.Deserialize<List<string?>>(direct, WithTags(Bytes(0)))!.Count(t => t is not null));

        YamlSerializer.Deserialize<List<string?>>(yaml, WithTags(two));
        AssertLimit(() => YamlSerializer.Deserialize<List<string?>>(yaml, WithTags(one)));

        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = one });
        AssertLimit(() => document.Root.Deserialize<List<string?>>(WithTags(one)));
        // One root: both reads spend the same budget.
        YamlNode root = document.Root;
        Assert.NotNull(root[1].Target.Items.Single().Tag);
        AssertLimit(() => _ = root[2].Target.Items.Single());
    }

    [Theory]
    [InlineData("!e!a", 101)]
    [InlineData("!<tag:x.org,2000:short>", 23)]
    [InlineData("!local", 6)]
    [InlineData("&abcdefghij", 10)]
    public void A_document_view_through_an_alias_counts_short_tags_and_anchor_names_in_full(string property, int length)
    {
        string yaml = "%TAG !e! " + Prefix + "\n---\n- &a [" + property + " 1]\n- *a\n- *a\n- *a\n- *a\n";
        int written = property == "!e!a" ? length : 0;

        // Each alias stands for the sequence with its anchor name (2) and the item with its property (2 more than it).
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(written + (3 * (length + 4))) });

        for (int round = 0; round < 3; round++)
        {
            for (int i = 1; i <= 3; i++)
            {
                YamlNode item = document.Root[i].Target.Items.Single();
                Assert.True((item.Tag ?? item.Anchor) is not null);
                _ = item.RawTag;
            }
        }

        AssertLimit(() => _ = document.Root[4].Target);
    }

    [Fact]
    public void Looking_for_a_key_charges_nothing()
    {
        string yaml = "%TAG !e! tag:x.org,2000:" + new string('t', 20_000) + "\n---\na: &a {k: !e!a 1}\nb: *a\n";
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(100_000) });
        YamlNode alias = document.Root["b"];

        for (int i = 0; i < 1000; i++)
        {
            Assert.True(alias.ContainsKey("k"));
            Assert.False(alias.ContainsKey("j"));
        }
    }

    [Fact]
    public void A_document_bound_under_stricter_limits_is_held_to_them()
    {
        string yaml = Tagged(10, Prefix);
        using YamlDocument document = YamlDocument.Parse(yaml);

        document.Root.Deserialize<List<string?>>(WithTags(Bytes(1010)));
        AssertLimit(() => document.Root.Deserialize<List<string?>>(WithTags(Bytes(1009))));
        AssertLimit(() => document.Root.Deserialize<List<object>>(Options(1009)));
    }

    // An ordinary document: a 68-byte prefix, 20,000 tagged records.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_document_with_thousands_of_ordinary_long_tags_loads(bool untrusted)
    {
        const string prefix = "tag:schemas.example.com,2026:warehouse/inventory/definitions/v2.1/";
        string yaml = "%TAG !inv! " + prefix + "\n---\n" + string.Concat(Enumerable.Range(0, 20_000)
            .Select(i => $"- !inv!pallet-record {{id: {i}, sku: AB-{i % 1000}, count: 4}}\n"));
        YamlLimits limits = untrusted ? YamlLimits.Untrusted : YamlLimits.Default;

        foreach (Action read in Routes(yaml, limits).Where((_, i) => i != 1))
        {
            read();
        }

        List<string?> tags = YamlSerializer.Deserialize<List<string?>>(yaml, WithTags(limits))!;
        Assert.Equal(20_000, tags.Count);
        Assert.All(tags, t => Assert.Equal(prefix + "pallet-record", t));

        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = limits });
        Assert.Equal(20_000, document.Root.Items.Count(n => n.Tag == prefix + "pallet-record"));
    }
}
