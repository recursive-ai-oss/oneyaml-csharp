using System.Text;
using OneYaml.Documents;
using Xunit;

namespace OneYaml.Tests;

/// <summary>The reader and the document count a node's cost alike, and directive lines are read once.</summary>
public class TextCostTests
{
    private static YamlLimits Bytes(long budget) => YamlLimits.Default with { AliasByteFactor = 0, AliasByteFloor = budget };

    [Theory]
    [InlineData("- &a x\n- *a\n")]
    [InlineData("- &name 'a''b'\n- *name\n")]
    [InlineData("- &a \"a\\tb\\u00e9\"\n- *a\n- *a\n")]
    [InlineData("- &a |\n  one\n  two\n\n- *a\n")]
    [InlineData("- &a >2-\n   one\n  two\n- *a\n")]
    [InlineData("- &a\n- *a\n")]
    [InlineData("- &a \"\\L\\P\\\\L\"\n- *a\n")]
    [InlineData("- &a !local [&b !!str x, *b, {k: &c !<tag:x> v}]\n- *a\n- *c\n")]
    [InlineData("%TAG !e! tag:example.com,2000:things/\n---\n- &a !e!a {? !e!b k\n  : &in [plain\n    folded]}\n- *a\n- *in\n")]
    [InlineData("%TAG !long-handle! t:\n---\n- &a !long-handle!x [1]\n- *a\n")]
    [InlineData("a: &m {x: 1, y: [2, 3]}\nb: &n [*m, *m]\nc: *n\n")]
    public void Text_and_document_count_alike(string yaml)
    {
        using YamlDocument document = YamlDocument.Parse(yaml);
        DocState state = document.State;

        // What the document says the aliases met outside an expansion cost.
        long aliases = 0;
        for (int i = 0; i < state.NodeCount; i++)
        {
            if (state.Node(i).Kind == NodeKind.Alias)
            {
                aliases += state.Reads.CostOf(state, state.Node(i).UnchargedTarget).Bytes;
            }
        }

        long total = aliases + state.DeclaredTagBytes;
        YamlSerializer.Deserialize<object>(yaml, new YamlSerializerOptions { Limits = Bytes(total) });
        Assert.Equal(
            YamlErrorCategory.Limit,
            Assert.Throws<YamlException>(() => YamlSerializer.Deserialize<object>(yaml, new YamlSerializerOptions { Limits = Bytes(total - 1) })).Category);
    }

    [Fact]
    public void A_document_bound_with_stricter_options_counts_its_aliases_under_them()
    {
        // 10 aliases of 1,000 bytes: inside the document's own limits, over the options'.
        string yaml = "- &a " + new string('v', 1_000) + "\n" + string.Concat(Enumerable.Repeat("- *a\n", 10));
        using YamlDocument document = YamlDocument.Parse(yaml);

        Assert.Equal(11, document.Root.Deserialize<List<string>>()!.Count);
        YamlException e = Assert.Throws<YamlException>(() => document.Root.Deserialize<List<string>>(new YamlSerializerOptions { Limits = Bytes(5_000) }));
        Assert.Equal(YamlErrorCategory.Limit, e.Category);
    }

    [Fact]
    public void Each_directive_line_is_read_once_however_many_tags_use_it()
    {
        var yaml = new StringBuilder();
        for (int d = 0; d < 3; d++)
        {
            yaml.Append("%TAG !e! tag:x.org,2000:\n%TAG !f! tag:y.org,2000:\n").Insert(yaml.Length, "# c\n", 1_000).Append("---\n");
            for (int i = 0; i < 1_000; i++)
            {
                yaml.Append("- !f!a x\n");
            }

            yaml.Append("...\n");
        }

        using YamlDocument document = YamlDocument.Parse(yaml.ToString());
        int before = DocState.DirectiveLinesReadOnThisThread;
        foreach (YamlNode root in document.Documents)
        {
            foreach (YamlNode item in root.Items)
            {
                Assert.Equal("tag:y.org,2000:a", item.Tag);
            }
        }

        // Three headers of about a thousand lines each, not one scan for each of three thousand tags.
        Assert.InRange(DocState.DirectiveLinesReadOnThisThread - before, 3_000, 3_020);

        // An edit moves the text, so the lines are read again.
        document.Set("/0", "changed", 0);
        Assert.Equal("tag:y.org,2000:a", document.Documents[2].Items.First().Tag);
    }

    [Fact]
    public void A_patch_test_below_an_alias_counts_the_target_every_time()
    {
        // Each test walks through an alias and compares the 10,000 bytes below it again.
        string value = new('v', 10_000);
        string yaml = "- &a [" + value + "]\n" + string.Concat(Enumerable.Repeat("- *a\n", 100));
        var patch = new YamlPatch();
        for (int i = 1; i <= 100; i++)
        {
            patch.Test("/" + i + "/0", value);
        }

        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(100_000) });
        Assert.Equal(YamlErrorCategory.Limit, Assert.Throws<YamlException>(() => document.ApplyPatch(patch)).Category);
    }

    [Fact]
    public void A_key_lookup_through_an_alias_counts_the_keys_it_decodes()
    {
        // One key of 10,000 bytes that has to be decoded before it can be compared.
        string yaml = "- &a {\"\\t" + new string('k', 10_000) + "\": 1}\n" + string.Concat(Enumerable.Repeat("- *a\n", 100));
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = Bytes(100_000) });

        YamlException e = Assert.Throws<YamlException>(() =>
        {
            foreach (YamlNode item in document.Root.Items)
            {
                item.ContainsKey("x");
            }
        });
        Assert.Equal(YamlErrorCategory.Limit, e.Category);

        // The mapping itself is not reached through an alias, and costs nothing to search.
        YamlNode direct = document.Root[0];
        for (int i = 0; i < 100; i++)
        {
            Assert.False(direct.ContainsKey("x"));
        }
    }
}
