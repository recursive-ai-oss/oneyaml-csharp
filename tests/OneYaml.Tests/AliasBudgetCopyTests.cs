using Xunit;

namespace OneYaml.Tests;

// A budget the documents of a file share comes from what the file gave and what the program writes, not from what
// patches and edits copy inside the file.
public class AliasBudgetCopyTests
{
    private static YamlDocument Parse(string text, YamlLimits limits) =>
        YamlDocument.Parse(text, new YamlDocumentOptions { Limits = limits });

    private static string Times(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    private static string List(string item, int count) => "[" + string.Join(", ", Enumerable.Repeat(item, count)) + "]";

    private static string Copies(string from, params string[] to) =>
        "[" + string.Join(", ", to.Select(path => "{\"op\": \"copy\", \"from\": \"" + from + "\", \"path\": \"" + path + "\"}")) + "]";

    private static void AssertRefused(Action action)
    {
        YamlException e = Assert.Throws<YamlException>(action);
        Assert.Equal(YamlErrorCategory.Limit, e.Category);
        Assert.Contains("All documents of a file share this budget", e.Message, StringComparison.Ordinal);
    }

    // Each document has 55 nodes and each copy of the aliased list counts 102, so the file as parsed has room for
    // one copy in each of ten documents and no more. The copies double the file, which must not double the room.
    [Fact]
    public void Copies_made_by_patches_do_not_raise_the_budget()
    {
        string one = "---\ns: &s " + List("1", 50) + "\nb: *s\n";
        using YamlDocument doc = Parse(Times(one, 10), YamlLimits.Untrusted with { AliasNodeFloor = 0 });
        for (int d = 0; d < 10; d++)
        {
            doc.ApplyPatch(Copies("/b", "/c"), d);
        }

        Assert.All(doc.Documents, d => Assert.NotNull(d.Deserialize<object>()));
        AssertRefused(() => doc.ApplyPatch(Copies("/b", "/e", "/f"), 0));
        Assert.All(doc.Documents, d => Assert.NotNull(d.Deserialize<object>()));
    }

    [Fact]
    public void The_nodes_a_patch_copies_count_in_the_shared_total()
    {
        var limits = YamlLimits.Untrusted with { AliasNodeFactor = 0, AliasNodeFloor = 101, AliasByteFloor = long.MaxValue };
        using YamlDocument doc = Parse(Times("---\na: " + List("1", 50) + "\n", 2), limits);
        doc.ApplyPatch(Copies("/a", "/c"), 0);
        AssertRefused(() => doc.ApplyPatch(Copies("/a", "/c"), 1));
    }

    // Two of the three copies fit before the third is refused; none of them stays counted.
    [Fact]
    public void A_patch_refused_part_way_leaves_nothing_counted()
    {
        var limits = YamlLimits.Untrusted with { AliasNodeFactor = 0, AliasNodeFloor = 105 };
        using YamlDocument doc = Parse(Times("---\na: " + List("1", 50) + "\n", 3), limits);
        string before = doc.ToString();
        AssertRefused(() => doc.ApplyPatch(Copies("/a", "/c", "/d", "/e"), 0));
        Assert.Equal(before, doc.ToString());
        doc.ApplyPatch(Copies("/a", "/c"), 1);
        doc.ApplyPatch(Copies("/a", "/c"), 2);
        Assert.All(doc.Documents, d => Assert.NotNull(d.Deserialize<object>()));
    }

    public static TheoryData<string> CopyingWays => ["set", "add", "set in a list", "node", "key indexer", "index indexer", "copy", "move deeper", "patch value"];

    [Theory]
    [MemberData(nameof(CopyingWays))]
    public void Nothing_copied_from_the_file_raises_the_figures_the_budget_comes_from(string how)
    {
        string one = "---\na:\n  - " + string.Join("\n  - ", Enumerable.Repeat("1", 20)) + "\nk: 0\nl: [0]\nm:\n  n:\n    o: 0\n";
        using YamlDocument doc = Parse(Times(one, 2), YamlLimits.Untrusted);
        (int nodes, int length) = (doc.State.GivenNodes, doc.State.GivenLength);
        YamlNode list = doc.Documents[0]["a"];
        switch (how)
        {
            case "set":
                doc.Set("/k", list);
                break;
            case "add":
                doc.Add("/q", list);
                break;
            case "set in a list":
                doc.Set("/q", new object[] { list, list });
                break;
            case "node":
                doc.Documents[0]["k"].Set(list);
                break;
            case "key indexer":
                doc.Documents[0]["q"] = list;
                break;
            case "index indexer":
                doc.Documents[0]["l"][0] = list;
                break;
            case "copy":
                doc.ApplyPatch(Copies("/a", "/q"));
                break;
            case "move deeper":
                doc.ApplyPatch("[{\"op\": \"move\", \"from\": \"/a\", \"path\": \"/m/n/o\"}]");
                break;
            default:
                doc.ApplyPatch(new YamlPatch().Add("/q", list));
                break;
        }

        Assert.True(doc.State.Length > length);
        Assert.Equal((nodes, length), (doc.State.GivenNodes, doc.State.GivenLength));
    }

    // Twelve aliases to a list of ten items are too many for the file as parsed, and fit once the program has
    // written a large value of its own.
    [Fact]
    public void What_the_program_writes_raises_the_budget_and_removing_it_does_not_lower_it()
    {
        string one = "---\na: &a " + List("1", 10) + "\nb: " + List("*a", 12) + "\n";
        var limits = YamlLimits.Untrusted with { AliasNodeFloor = 0, AliasNodeFactor = 1 };
        using YamlDocument doc = Parse(Times(one, 2), limits);
        AssertRefused(() => doc.Documents[0].Deserialize<object>());
        doc.Set("/own", Enumerable.Repeat(1, 1_000).ToArray(), 1);
        Assert.NotNull(doc.Documents[0].Deserialize<object>());
        doc.Remove("/own", 1);
        Assert.NotNull(doc.Documents[1].Deserialize<object>());
    }

    // An alias has an anchor only in its own document, so there is no document to read part of.
    [Theory]
    [InlineData("&n !t 1\n---\n- *n\n")]
    [InlineData("a: &n one\n---\nb: [*n ]\n")]
    public void An_alias_to_an_anchor_of_an_earlier_document_is_refused_before_anything_is_read(string text)
    {
        foreach (YamlLimits limits in new[] { YamlLimits.Default, YamlLimits.Untrusted })
        {
            YamlException parsed = Assert.Throws<YamlException>(() => Parse(text, limits).Dispose());
            YamlException read = Assert.Throws<YamlException>(() => YamlSerializer.DeserializeAll<object>(text, new YamlSerializerOptions { Limits = limits }));
            Assert.Equal(YamlErrorCategory.Syntax, parsed.Category);
            Assert.Equal(YamlErrorCategory.Syntax, read.Category);
        }
    }
}
