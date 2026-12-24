using System.Text;
using OneYaml.Documents;
using Xunit;

namespace OneYaml.Tests.Document;

/// <summary>
/// A document keeps one row for each node with an anchor or a tag. An edit that reads a collection again adds rows
/// for what it read, so the rows of the replaced nodes have to be dropped, or memory grows with every edit.
/// </summary>
public class TagRowTests
{
    private const int Items = 1_000;

    // Adding and removing the first item reads the whole list again. The anchor and the alias stand outside the list,
    // so they do not keep it from being read on its own; the items differ, so that a row mixed up with another shows.
    private static string Tagged()
    {
        var sb = new StringBuilder("base: &b !keep one\nsame: *b\nlist:\n");
        for (int i = 0; i < Items; i++)
        {
            sb.Append(i % 3 == 2 ? $"  - {i}\n" : $"  - !t{i} v{i}\n");
        }

        sb.Append("last: &z !end two\nagain: *z\n");
        return sb.ToString();
    }

    private static string Anchored()
    {
        var sb = new StringBuilder("list:\n");
        for (int i = 0; i < Items; i++)
        {
            sb.Append("  - &a").Append(i).Append(" v").Append(i).Append('\n');
        }

        return sb.ToString();
    }

    private static string Pairs(int pairs, params string[] extra)
    {
        var ops = new List<string>();
        for (int i = 0; i < pairs; i++)
        {
            ops.Add("{\"op\":\"add\",\"path\":\"/list/0\",\"value\":2}");
            ops.Add("{\"op\":\"remove\",\"path\":\"/list/0\"}");
        }

        ops.AddRange(extra);
        return "[" + string.Join(",", ops) + "]";
    }

    private static void AssertRowsBounded(YamlDocument doc) =>
        Assert.InRange(doc.State.PropCountRows, 0, 2 * doc.State.NodeCount);

    private static void AssertSameAsFreshParse(YamlDocument doc)
    {
        DocState fresh = DocState.Build(doc.State.Text, doc.State.Encoding, doc.State.HasByteOrderMark, YamlLimits.Default, doc.State.AllowDuplicateKeys);
        try
        {
            Assert.Null(StateEquality.Diff(doc.State, fresh));
        }
        finally
        {
            fresh.Dispose();
        }
    }

    [Theory]
    [InlineData(false, 20)]
    [InlineData(false, 80)]
    [InlineData(false, 250)]
    [InlineData(true, 20)]
    [InlineData(true, 80)]
    [InlineData(true, 250)]
    public void Rows_do_not_grow_with_the_operations_of_one_patch(bool anchors, int pairs)
    {
        string yaml = anchors ? Anchored() : Tagged();
        using YamlDocument doc = YamlDocument.Parse(yaml);

        doc.ApplyPatch(Pairs(pairs));

        AssertRowsBounded(doc);
        Assert.Equal(yaml, doc.ToString());
        AssertSameAsFreshParse(doc);
    }

    [Theory]
    [InlineData(false, 20)]
    [InlineData(false, 80)]
    [InlineData(false, 250)]
    [InlineData(true, 20)]
    [InlineData(true, 80)]
    [InlineData(true, 250)]
    public void Rows_do_not_grow_with_separate_edits_of_one_document(bool anchors, int pairs)
    {
        string yaml = anchors ? Anchored() : Tagged();
        using YamlDocument patched = YamlDocument.Parse(yaml);
        using YamlDocument edited = YamlDocument.Parse(yaml);

        for (int i = 0; i < pairs; i++)
        {
            patched.ApplyPatch(Pairs(1));
            edited.Add("/list/0", 2);
            edited.Remove("/list/0");
            AssertRowsBounded(patched);
            AssertRowsBounded(edited);
        }

        Assert.Equal(yaml, patched.ToString());
        Assert.Equal(yaml, edited.ToString());
        AssertSameAsFreshParse(patched);
        AssertSameAsFreshParse(edited);
    }

    [Fact]
    public void Tags_anchors_and_aliases_read_right_after_rows_are_dropped()
    {
        using YamlDocument doc = YamlDocument.Parse(Tagged());
        YamlNode held = doc.Root["list"][4];

        for (int i = 0; i < 20; i++)
        {
            doc.Add("/list/0", "new");
            AssertSameAsFreshParse(doc);
            doc.Remove("/list/0");
            AssertSameAsFreshParse(doc);
        }

        AssertRowsBounded(doc);
        AssertReads(doc);
        Assert.Equal("!t4", held.Tag);
        Assert.Equal("v4", held.GetValue<string>());
    }

    [Fact]
    public void A_refused_patch_after_rows_are_dropped_leaves_the_document_as_it_was()
    {
        using YamlDocument doc = YamlDocument.Parse(Tagged());
        doc.Add("/list/0", "new");
        string before = doc.ToString();
        int rows = doc.State.PropCountRows;

        var error = Assert.Throws<YamlException>(() => doc.ApplyPatch(Pairs(20, "{\"op\":\"remove\",\"path\":\"/missing\"}")));

        Assert.Equal(40, error.OperationIndex);
        Assert.Equal(before, doc.ToString());
        Assert.Equal(rows, doc.State.PropCountRows);
        AssertSameAsFreshParse(doc);

        doc.Remove("/list/0");
        doc.ApplyPatch(Pairs(20));
        AssertRowsBounded(doc);
        AssertSameAsFreshParse(doc);
        AssertReads(doc);
    }

    private static void AssertReads(YamlDocument doc)
    {
        Assert.Equal(Tagged(), doc.ToString());
        Assert.Equal("b", doc.Root["base"].Anchor);
        Assert.Equal("!keep", doc.Root["base"].Tag);
        Assert.Equal("one", doc.Root["same"].GetValue<string>());
        Assert.Equal("z", doc.Root["last"].Anchor);
        Assert.Equal("!end", doc.Root["last"].Tag);
        Assert.Equal("two", doc.Root["again"].GetValue<string>());
        for (int i = 0; i < Items; i += 97)
        {
            Assert.Equal(i % 3 == 2 ? "tag:yaml.org,2002:int" : $"!t{i}", doc.Root["list"][i].Tag ?? "tag:yaml.org,2002:int");
        }
    }
}
