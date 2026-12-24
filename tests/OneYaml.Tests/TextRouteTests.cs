using System.Text;
using System.Text.Json;
using OneYaml.Documents;
using Xunit;

namespace OneYaml.Tests;

/// <summary>
/// The budget belongs to the open document: no order of calls reads more than one budget through aliases, and reading
/// an alias again costs nothing.
/// </summary>
public class TextRouteTests
{
    private static readonly YamlDocumentOptions Untrusted = new() { Limits = YamlLimits.Untrusted };

    private static YamlLimits Bytes(long budget) => YamlLimits.Default with { AliasByteFactor = 0, AliasByteFloor = budget };

    private static string Aliases(string value, int count) => "- &a " + value + "\n" + string.Concat(Enumerable.Repeat("- *a\n", count));

    private static void Limit(Action action) => Assert.Equal(YamlErrorCategory.Limit, Assert.Throws<YamlException>(action).Category);

    [Fact]
    public void A_program_that_keeps_one_root_can_bind_from_it_for_ever()
    {
        string yaml = "m: &m {a: 1, b: 2}\nitems: [" + string.Join(", ", Enumerable.Repeat("*m", 100)) + "]\n";
        using YamlDocument document = YamlDocument.Parse(yaml, Untrusted);
        YamlNode root = document.Root;

        for (int i = 0; i < 2_000; i++)
        {
            Assert.Equal(100, root["items"].Deserialize<List<Dictionary<string, int>>>()!.Count);
        }
    }

    // Whatever loads can be read node by node, at the smallest budget that loads it. Source text is another matter: it is
    // longer than the values and has a count of its own.
    [Theory]
    [InlineData("a: &a [x, y]\nb: &b [*a, *a]\ne: &e k2\nc: &c {k: *b, *e : *b}\nd: [*c, *c, *a]\n")]
    [InlineData("%TAG !e! tag:x.org,2000:\n---\n- &a !e!a {k: !e!b v}\n- &b [*a, *a]\n- *b\n- *a\n")]
    public void A_file_that_loads_can_be_read_node_by_node_under_the_same_limits(string yaml)
    {
        static void All(YamlNode node)
        {
            _ = node.Tag;
            _ = node.IsNull;
            if (node.Kind == YamlNodeKind.Alias)
            {
                node = node.Target;
            }

            if (node.Kind == YamlNodeKind.Sequence)
            {
                node.Deserialize<List<object>>();
                foreach (YamlNode item in node.Items)
                {
                    All(item);
                }

                for (int i = 0; i < node.Count; i++)
                {
                    All(node[i]);
                }
            }
            else if (node.Kind == YamlNodeKind.Mapping)
            {
                foreach (var entry in node.Entries)
                {
                    All(entry.Key);
                    All(entry.Value);
                }
            }
            else
            {
                _ = node.GetValue<string>();
            }
        }

        long least = 0;
        while (Record.Exception(() => YamlSerializer.Deserialize<object>(yaml, new YamlSerializerOptions { Limits = Bytes(least) })) is YamlException { Category: YamlErrorCategory.Limit })
        {
            least++;
        }

        YamlSerializer.Deserialize<object>(yaml, new YamlSerializerOptions { Limits = Bytes(least) });
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(least) });
        All(document.Root);
        All(document.Root);
    }

    [Fact]
    public void Many_short_values_read_through_aliases_count()
    {
        using YamlDocument document = YamlDocument.Parse(Aliases(new string('s', 250), 50_000), Untrusted);
        Limit(() =>
        {
            foreach (YamlNode item in document.Root.Items)
            {
                _ = item.GetValue<string>();
            }
        });
    }

    [Fact]
    public void Loops_that_take_the_root_or_a_pointer_for_each_item_read_no_more_than_one_budget()
    {
        string yaml = Aliases(new string('v', 100_000), 2_000);
        using YamlDocument byIndex = YamlDocument.Parse(yaml, Untrusted);
        Limit(() =>
        {
            for (int i = 0; i <= 2_000; i++)
            {
                _ = byIndex.Root[i].GetValue<string>();
            }
        });

        using YamlDocument byPointer = YamlDocument.Parse(yaml, Untrusted);
        Limit(() =>
        {
            for (int i = 0; i <= 2_000; i++)
            {
                _ = byPointer.Get<string>("/" + i);
            }
        });

        using YamlDocument copied = YamlDocument.Parse(yaml, Untrusted);
        using YamlDocument other = YamlDocument.Parse("[]\n", Untrusted);
        Limit(() =>
        {
            foreach (YamlNode item in copied.Root.Items)
            {
                other.Set("/-", item);
            }
        });
    }

    [Fact]
    public void A_list_of_nodes_in_one_call_reads_no_more_than_one_budget()
    {
        using YamlDocument document = YamlDocument.Parse(Aliases(new string('v', 100_000), 2_000), Untrusted);
        using YamlDocument other = YamlDocument.Parse("x: 1\n");
        List<YamlNode> items = [.. document.Root.Items];

        long before = GC.GetAllocatedBytesForCurrentThread();
        Limit(() => other.Set("/all", items));
        Limit(() => new YamlPatch().Add("/all", items));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000_000);
    }

    [Fact]
    public void A_loop_that_binds_each_item_reads_no_more_than_one_budget()
    {
        using YamlDocument document = YamlDocument.Parse(Aliases(new string('v', 100_000), 2_000), Untrusted);
        Limit(() =>
        {
            foreach (YamlNode item in document.Root.Items)
            {
                _ = item.Deserialize<string>();
            }
        });
    }

    [Fact]
    public void A_move_counts_what_it_copies()
    {
        using YamlDocument document = YamlDocument.Parse("a: " + new string('v', 1_000_000) + "\n", Untrusted);
        var patch = new YamlPatch();
        for (int i = 0; i < 500; i++)
        {
            patch.Move("/a", "/b").Move("/b", "/a");
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        Limit(() => document.ApplyPatch(patch));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000_000);
    }

    [Fact]
    public void A_read_after_an_edit_works_out_the_cost_of_what_it_follows_only()
    {
        string yaml = "base: &b {x: 1}\nuse: {k: *b}\nn: 0\nrest: [" + string.Join(", ", Enumerable.Repeat("1", 100_000)) + "]\n";
        using YamlDocument document = YamlDocument.Parse(yaml);

        long before = AliasReads.NodesSizedOnThisThread;
        for (int i = 1; i <= 50; i++)
        {
            Assert.Equal(1, document.Get<int>("/use/k/x"));
            document.Set("/n", i);
        }

        Assert.Equal(300, AliasReads.NodesSizedOnThisThread - before);
    }

    private static string LongAlias() => "- &a [" + new string('v', 10_000) + "]\n- *a\n";

    public static TheoryData<string> CallsOnAnAlias() => new(Calls.Keys);

    private static readonly Dictionary<string, Action<YamlNode>> Calls = new()
    {
        ["Target"] = n => _ = n.Target,
        ["IsNull"] = n => _ = n.IsNull,
        ["Count"] = n => _ = n.Count,
        ["this[int]"] = n => _ = n[0],
        ["TryGetValue(int)"] = n => n.TryGetValue(0, out YamlNode? _),
        ["Items"] = n => n.Items.GetEnumerator(),
        ["GetValue"] = n => n.GetValue<object>(),
        ["TryGetValue<T>"] = n => n.TryGetValue(out object _),
    };

    // Each call is the first thing done with the alias, so each has to pay for itself.
    [Theory]
    [MemberData(nameof(CallsOnAnAlias))]
    public void A_call_on_an_alias_pays_for_what_it_stands_for(string name)
    {
        using YamlDocument document = YamlDocument.Parse(LongAlias(), new YamlDocumentOptions { Limits = Bytes(1_000) });
        YamlNode alias = document.Root[1];
        Limit(() => Calls[name](alias));
    }

    [Theory]
    [InlineData("this[key]")]
    [InlineData("TryGetValue(key)")]
    [InlineData("ContainsKey")]
    [InlineData("Entries")]
    public void A_lookup_on_an_alias_pays_for_what_it_stands_for(string name)
    {
        using YamlDocument document = YamlDocument.Parse(
            "- &a {k: " + new string('v', 10_000) + "}\n- *a\n", new YamlDocumentOptions { Limits = Bytes(1_000) });
        YamlNode alias = document.Root[1];
        Limit(() =>
        {
            switch (name)
            {
                case "this[key]": _ = alias["k"]; break;
                case "TryGetValue(key)": alias.TryGetValue("k", out YamlNode? _); break;
                case "ContainsKey": alias.ContainsKey("k"); break;
                default: alias.Entries.GetEnumerator(); break;
            }
        });
    }

    // ---- source text ----

    [Theory]
    [InlineData(false, 'c')]
    [InlineData(true, 'c')]
    [InlineData(false, ' ')]
    [InlineData(true, ' ')]
    public void Source_text_read_through_aliases_counts(bool untrusted, char filler)
    {
        YamlLimits limits = untrusted ? YamlLimits.Untrusted : YamlLimits.Default;
        string gap = filler == 'c' ? " #" + new string('c', 100_000) + "\n " : new string(' ', 100_000);
        const int count = 2_000;
        string yaml = "- &a [" + gap + "v]\n" + string.Concat(Enumerable.Repeat("- *a\n", count));

        foreach (bool pointer in new[] { false, true })
        {
            using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = limits });
            long before = GC.GetAllocatedBytesForCurrentThread();
            Limit(() =>
            {
                for (int i = 1; i <= count; i++)
                {
                    _ = (pointer ? document.GetNode("/" + i) : document.Root[i].Target).ToString();
                }
            });
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 8 * limits.AliasByteBudget(yaml.Length));
        }
    }

    [Fact]
    public void Source_text_read_again_through_one_alias_is_free_and_is_not_part_of_the_other_count()
    {
        string yaml = "- &a [ #" + new string('c', 1_000) + "\n  v]\n- *a\n";
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(1_100) });
        YamlNode root = document.Root;
        for (int i = 0; i < 200; i++)
        {
            Assert.Contains("cccc", root[1].Target.ToString(), StringComparison.Ordinal);
            Assert.Equal("v", root[1].Target[0].GetValue<string>());
        }
    }

    // ---- several documents ----

    private static string Documents(int count, int value, int aliases) =>
        string.Concat(Enumerable.Repeat("---\n" + Aliases(new string('v', value), aliases), count));

    [Theory]
    [InlineData(1_000, 1_000, 10, true)]
    [InlineData(9, 100_000, 10, true)]
    [InlineData(7, 100_000, 100, false)]
    public void Each_document_of_a_stream_has_a_budget_of_its_own(int count, int value, int aliases, bool untrusted)
    {
        string yaml = Documents(count, value, aliases);

        // The untrusted preset's numbers in limits built anew: the preset itself shares one budget between documents.
        var strict = new YamlLimits { AliasNodeFactor = 2, AliasNodeFloor = 100_000, AliasByteFactor = 2, AliasByteFloor = 8L * 1024 * 1024 };
        var options = new YamlDocumentOptions { Limits = untrusted ? strict : YamlLimits.Default };
        Assert.Equal(count, YamlSerializer.DeserializeAll<object>(yaml, new YamlSerializerOptions { Limits = options.Limits }).Count);

        using YamlDocument walked = YamlDocument.Parse(yaml, options);
        using YamlDocument bound = YamlDocument.Parse(yaml, options);
        using YamlDocument pointed = YamlDocument.Parse(yaml, options);
        for (int d = 0; d < count; d++)
        {
            foreach (YamlNode item in walked.Documents[d].Items)
            {
                Assert.Equal(value, item.GetValue<string>().Length);
            }

            Assert.Equal(aliases + 1, bound.Documents[d].Deserialize<List<string>>()!.Count);
            Assert.Equal(value, pointed.Get<string>("/1", d).Length);
        }
    }

    [Fact]
    public void One_document_of_a_stream_over_its_budget_is_refused()
    {
        string yaml = "--- 1\n" + Documents(1, 1_000, 10);
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(5_000) });
        Limit(() => document.Documents[1].Deserialize<List<string>>());
    }

    // ---- an alias inside an alias ----

    [Fact]
    public void An_alias_below_one_already_paid_for_costs_nothing_more()
    {
        string yaml = "x-a: &a " + new string('v', 1_000_000) + "\nx-b: &b [*a,*a,*a,*a,*a]\nuse: [*b]\n";
        var options = new YamlDocumentOptions { Limits = YamlLimits.Untrusted };

        using YamlDocument walked = YamlDocument.Parse(yaml, options);
        foreach (YamlNode item in walked.Root["use"][0].Items)
        {
            Assert.Equal(1_000_000, item.GetValue<string>().Length);
        }

        Assert.Equal(5, walked.Root["use"][0].Deserialize<List<string>>()!.Count);

        using YamlDocument pointed = YamlDocument.Parse(yaml, options);
        YamlNode list = pointed.GetNode("/use/0");
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(1_000_000, list[i].GetValue<string>().Length);
            Assert.Equal(1_000_000, pointed.Get<string>("/use/0/" + i).Length);
        }

        using YamlDocument copied = YamlDocument.Parse(yaml, options);
        using YamlDocument other = YamlDocument.Parse("x: 1\n", options);
        other.Set("/x", copied.Root["use"][0]);
        Assert.Equal(5, other.Root["x"].Count);
        copied.ApplyPatch("""[{"op": "copy", "from": "/use/0", "path": "/copy"}]""");
        Assert.Equal(5, copied.Root["copy"].Count);
    }

    // A view outlives an edit, and the edit starts the count again: the view pays for its alias once more.
    [Fact]
    public void A_view_from_a_pointer_pays_again_after_an_edit()
    {
        string yaml = "b: &b [" + new string('v', 1_000) + "]\nu: *b\nn: 0\n";
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(1_100) });
        YamlNode view = document.GetNode("/u");
        document.Set("/n", 1);
        Assert.Equal(1_000, view[0].GetValue<string>().Length);
        Assert.Equal(1_000, document.Get<string>("/u/0").Length);
        document.Set("/n", 2);
        Assert.Equal(1_000, view[0].GetValue<string>().Length);
    }

    // ---- binding ----

    private sealed class OnlyA
    {
        public string? A { get; set; }
    }

    [Fact]
    public void Binding_does_not_count_a_value_the_type_skips_against_the_document()
    {
        string yaml = "s: &s " + new string('v', 1_000) + "\nx: {unknown: *s}\ny: *s\n";
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(1_500) });
        Assert.Null(document.Root["x"].Deserialize<OnlyA>()!.A);
        Assert.Equal(1_000, document.Root["y"].GetValue<string>().Length);
    }

    private sealed class WithJson
    {
        public JsonElement A { get; set; }

        public List<string>? B { get; set; }
    }

    // What JSON escaping adds comes off the budget for the tags that are read afterwards too.
    [Fact]
    public void Tags_read_after_a_JSON_value_share_what_is_left_of_the_budget()
    {
        string yaml = "%TAG !e! tag:x.org,2000:" + new string('p', 1_000) + "\n---\nx: &a " + new string('<', 1_000)
            + "\na: [*a]\nb: [" + string.Join(", ", Enumerable.Repeat("!e!a 1", 10)) + "]\n";

        // The alias (1,000), five more bytes for each '<' in JSON, and ten tags of about 1,016 bytes.
        const int Enough = 1_010 + 5_000 + 10_170;
        YamlSerializer.Deserialize<WithJson>(yaml, new YamlSerializerOptions { Limits = Bytes(Enough) });
        Limit(() => YamlSerializer.Deserialize<WithJson>(yaml, new YamlSerializerOptions { Limits = Bytes(Enough - 2_000) }));
    }

    // Aliases nested at every level around a long list: each node is looked at a few times, not once for every level.
    [Fact]
    public void Working_out_the_cost_of_nested_anchors_does_not_scan_them_once_for_each_level()
    {
        const int Depth = 200;
        const int Length = 10_000;
        var yaml = new StringBuilder("- ");
        for (int i = 0; i < Depth; i++)
        {
            yaml.Append("[&a").Append(i).Append(' ');
        }

        yaml.Append('[').AppendJoin(',', Enumerable.Repeat("v", Length)).Append(']');
        for (int i = Depth - 1; i >= 0; i--)
        {
            yaml.Append(", *a").Append(i).Append(']');
        }

        yaml.Append("\n- *a0\n");
        using YamlDocument document = YamlDocument.Parse(yaml.ToString(), new YamlDocumentOptions { Limits = YamlLimits.None });

        long before = AliasReads.NodesSizedOnThisThread;
        _ = document.Root[1].Target;
        Assert.InRange(AliasReads.NodesSizedOnThisThread - before, Length, 6 * (Length + (3 * Depth)));
    }
}
