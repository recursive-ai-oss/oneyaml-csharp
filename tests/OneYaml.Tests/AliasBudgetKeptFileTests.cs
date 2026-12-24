using Xunit;

namespace OneYaml.Tests;

// A parsed file that is kept, edited and read again under a budget its documents share.
public class AliasBudgetKeptFileTests
{
    private static YamlDocument Parse(string text, YamlLimits limits) =>
        YamlDocument.Parse(text, new YamlDocumentOptions { Limits = limits });

    private static string Times(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    private static string List(string item, int count) => "[" + string.Join(", ", Enumerable.Repeat(item, count)) + "]";

    private static void AssertRefused(Action action)
    {
        YamlException e = Assert.Throws<YamlException>(action);
        Assert.Equal(YamlErrorCategory.Limit, e.Category);
        Assert.Contains("All documents of a file share this budget", e.Message, StringComparison.Ordinal);
    }

    // Removing content shrinks the file, which must not shrink the room that has already been used.
    [Fact]
    public void A_file_that_edits_have_shortened_is_still_read_patched_and_copied()
    {
        string one = "---\na: &a " + List("1", 50) + "\nb: " + List("*a", 20) + "\nlog: " + List("1", 600) + "\n";
        using YamlDocument doc = Parse(Times(one, 200), YamlLimits.Untrusted);
        Assert.All(doc.Documents, d => Assert.NotNull(d.Deserialize<object>()));
        for (int i = 0; i < 200; i++)
        {
            doc.Remove("/log", i);
        }

        doc.Set("/c", 1, 0);
        doc.ApplyPatch("[{\"op\": \"copy\", \"from\": \"/a\", \"path\": \"/z\"}]", 0);
        using YamlDocument target = YamlDocument.Parse("x: 0\n");
        target.Set("/x", doc.Documents[1]["a"]);
        Assert.All(doc.Documents, d =>
        {
            Assert.NotNull(d.Deserialize<object>());
            Assert.Equal(20, d["b"].Items.Count(item => item.Items.Count() == 50));
            Assert.Equal("1", d["b"][0][0].ToString());
        });
    }

    [Fact]
    public void Tags_are_still_within_the_budget_after_the_file_is_shortened()
    {
        string one = "---\nt: [" + string.Join(", ", Enumerable.Repeat("!e!x 1", 4)) + "]\npad: " + List("1", 300) + "\n";
        string text = Times("%TAG !e! tag:example.org,2000:a-rather-long-prefix-for-so-short-a-tag:\n" + one + "...\n", 3);
        var limits = YamlLimits.Untrusted with { AliasByteFactor = 1, AliasByteFloor = 0 };
        using YamlDocument doc = Parse(text, limits with { AliasByteFloor = 1_000_000 });
        var strict = new YamlSerializerOptions { Limits = limits };
        Assert.NotNull(doc.Documents[0].Deserialize<object>(strict));
        for (int i = 0; i < 3; i++)
        {
            doc.Remove("/pad", i);
        }

        Assert.NotNull(doc.Documents[0].Deserialize<object>(strict));
    }

    [Fact]
    public void A_document_read_under_stricter_options_is_read_so_again_after_the_others_have_used_more()
    {
        string one = "---\na: &a " + List("1", 50) + "\nb: " + List("*a", 20) + "\n";
        using YamlDocument doc = Parse(Times(one, 150), YamlLimits.Untrusted with { AliasNodeFloor = 1_000_000 });
        var strict = new YamlSerializerOptions { Limits = YamlLimits.Untrusted };
        Assert.NotNull(doc.Documents[0].Deserialize<object>(strict));
        Assert.All(doc.Documents, d => Assert.NotNull(d.Deserialize<object>()));
        Assert.NotNull(doc.Documents[0].Deserialize<object>(strict));
    }

    // Both copies take their room before either has recorded it: each waits at the lock of the source's alias counts,
    // which the test holds. Only one of the two fits.
    [Fact]
    public void Copies_made_at_the_same_time_do_not_both_fit_where_one_does()
    {
        string one = "---\nt: &t 1\na: [" + string.Join(",", Enumerable.Repeat("1", 100)) + ", *t]\n";
        using YamlDocument source = Parse(Times(one, 2), YamlLimits.Untrusted with { AliasNodeFactor = 0, AliasNodeFloor = 150 });
        YamlNode[] nodes = [source.Documents[0]["a"], source.Documents[1]["a"]];
        object reads = typeof(Documents.AliasReads)
            .GetField("_costs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(source.State.Reads)!;
        var errors = new Exception?[2];
        Thread[] threads = [.. Enumerable.Range(0, 2).Select(i => new Thread(() =>
        {
            using YamlDocument target = YamlDocument.Parse("x: 0\n");
            errors[i] = Record.Exception(() => target.Set("/x", nodes[i]));
        }))];
        lock (reads)
        {
            foreach (Thread thread in threads)
            {
                thread.Start();
                while ((thread.ThreadState & ThreadState.WaitSleepJoin) == 0 && thread.IsAlive)
                {
                    Thread.Yield();
                }
            }
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Exception refused = Assert.Single(errors, e => e is not null)!;
        AssertRefused(() => throw refused);
        int kept = Array.IndexOf(errors, null);
        using YamlDocument again = YamlDocument.Parse("x: 0\n");
        again.Set("/x", nodes[kept]);
    }

    // Each write below puts thirty lines a hundred spaces deep: about 3,000 bytes of indentation.
    private static readonly string Deep = "---\ndeep:\n" + new string(' ', 100) + "k: |\n" + new string(' ', 102) + "l\n" + new string(' ', 100) + "s:\n" + new string(' ', 100) + "- |\n" + new string(' ', 102) + "l\n";
    private static readonly string Lines = Times("x\n", 30);

    public static TheoryData<string> Writes => ["set", "add", "merge patch", "node", "key indexer", "index indexer"];

    [Theory]
    [MemberData(nameof(Writes))]
    public void Every_way_of_writing_counts_towards_the_shared_budget(string how)
    {
        using YamlDocument doc = Parse(Times(Deep, 10), YamlLimits.Untrusted with { AliasByteFactor = 0, AliasByteFloor = 5_000 });
        void Write(int d)
        {
            switch (how)
            {
                case "set":
                    doc.Set("/deep/k", Lines, d);
                    break;
                case "add":
                    doc.Add("/deep/k", Lines, d);
                    break;
                case "merge patch":
                    doc.ApplyMergePatch("{\"deep\": {\"k\": \"" + Lines.Replace("\n", "\\n", StringComparison.Ordinal) + "\"}}", d);
                    break;
                case "node":
                    doc.Documents[d]["deep"]["k"].Set(Lines);
                    break;
                case "key indexer":
                    doc.Documents[d]["deep"]["k"] = Lines;
                    break;
                default:
                    doc.Documents[d]["deep"]["s"][0] = Lines;
                    break;
            }
        }

        Write(0);
        AssertRefused(() => Write(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Writing_into_an_empty_document_counts_too(bool item)
    {
        using YamlDocument source = YamlDocument.Parse("v:\n  - a:\n      - 1\n      - 2\n");
        using YamlDocument doc = Parse(Times("---\n", 4), YamlLimits.Untrusted with { AliasByteFactor = 0, AliasByteFloor = 20 });
        void Write(int d)
        {
            if (item)
            {
                doc.Documents[d][0] = source.Root["v"];
            }
            else
            {
                doc.Documents[d]["k"] = source.Root["v"];
            }
        }

        Write(0);
        AssertRefused(() =>
        {
            Write(1);
            Write(2);
            Write(3);
        });
    }

    // The source of the aliased node is mostly a comment, which only the count of source text sees.
    [Fact]
    public void Source_text_of_commented_nodes_read_through_aliases_shares_one_count()
    {
        string one = "---\n- &a [[1, # " + new string('x', 200) + "\n  2]]\n- *a\n";
        using YamlDocument doc = Parse(Times(one, 3), YamlLimits.Untrusted with { AliasByteFactor = 0, AliasByteFloor = 500 });
        Assert.NotNull(doc.Documents[0][1][0].ToString());
        Assert.NotNull(doc.Documents[1][1][0].ToString());
        AssertRefused(() => doc.Documents[2][1][0].ToString());
        Assert.NotNull(doc.Documents[0][1][0].ToString());
    }

    public sealed class Trigger;

    public sealed class AliasesThenTrigger
    {
        public List<List<int>>? B { get; set; }

        public Trigger? T { get; set; }
    }

    private sealed class Seen : YamlConverter<Trigger>
    {
        public int Count { get; private set; }

        public override Trigger Read(ref Utf8YamlReader reader, Type typeToConvert, YamlSerializerOptions options)
        {
            reader.Skip();
            Count++;
            return new Trigger();
        }

        public override void Write(Utf8YamlEmitter writer, Trigger value, YamlSerializerOptions options) => throw new NotSupportedException();
    }

    // A binding starts from what the other documents used, so it stops where the budget runs out, not at its end.
    [Fact]
    public void A_binding_is_refused_as_soon_as_it_passes_what_the_others_left()
    {
        string one = "---\na: &a " + List("1", 50) + "\nb: " + List("*a", 20) + "\nt: 1\n";
        using YamlDocument doc = Parse(Times(one, 3), YamlLimits.Untrusted with { AliasNodeFactor = 0, AliasNodeFloor = 2_500 });
        var seen = new Seen();
        var options = new YamlSerializerOptions { Limits = YamlLimits.Untrusted with { AliasNodeFactor = 0, AliasNodeFloor = 2_500 } };
        options.Converters.Add(seen);
        Assert.NotNull(doc.Documents[0].Deserialize<AliasesThenTrigger>(options));
        Assert.NotNull(doc.Documents[1].Deserialize<AliasesThenTrigger>(options));
        AssertRefused(() => doc.Documents[2].Deserialize<AliasesThenTrigger>(options));
        Assert.Equal(2, seen.Count);
    }

    // The aliases of all documents add up past the floor, but stay under twice the nodes read so far.
    [Fact]
    public void The_node_budget_of_a_stream_grows_with_every_document_read()
    {
        string one = "---\na: &a " + List("1", 50) + "\nb: *a\n";
        string text = Times(one, 2_500);
        Assert.Equal(2_500, YamlSerializer.DeserializeAll<object>(text, new YamlSerializerOptions { Limits = YamlLimits.Untrusted }).Count);
    }
}
