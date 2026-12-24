using System.Text;
using Xunit;
using Cm = global::OneYaml.Compat.YamlDotNet.RepresentationModel;
using CmS = global::OneYaml.Compat.YamlDotNet.Serialization;
using Core = global::OneYaml.Compat.YamlDotNet.Core;
using Internal = global::OneYaml.Compat.YamlDotNet.Internal;

namespace OneYaml.Compat.Tests;

// Work that hands out no text is counted, not timed.
public class TextWorkTests
{
    [Theory]
    [InlineData("")]
    [InlineData("!<tag:x.org,2000:t> ")]
    public void A_scalar_key_that_many_aliases_use_is_hashed_once_in_a_load(string tag)
    {
        string yaml = "- &a " + tag + new string('k', 100_000) + "\n" + string.Concat(Enumerable.Repeat("- {*a : 1}\n", 2_000));

        long before = Cm.YamlNode.CharsHashedOnThisThread;
        new Cm.YamlStream().Load(new StringReader(yaml), global::OneYaml.YamlLimits.Untrusted);

        Assert.InRange(Cm.YamlNode.CharsHashedOnThisThread - before, 0, 200_000);
    }

    [Fact]
    public void A_parser_on_one_long_line_does_not_walk_it_from_the_start_for_every_event()
    {
        string yaml = "[" + string.Join(",", Enumerable.Repeat("\u00e9", 20_000)) + "]\n";
        var parser = new Core.Parser(new StringReader(yaml));

        long before = Internal.LineMap.SteppedOnThisThread;
        int column = 0;
        while (parser.MoveNext())
        {
            if (parser.Current is Core.Events.Scalar scalar)
            {
                Assert.True((int)scalar.Start.Column > column);
                column = (int)scalar.Start.Column;
            }
        }

        Assert.Equal(40_000, column);

        // Two marks an event, each at most one checkpoint's spacing of steps.
        Assert.InRange(Internal.LineMap.SteppedOnThisThread - before, 0, 20_003L * 2 * 256);
    }

    // Nine documents of a million bytes each through aliases: one budget of 8 MiB holds eight of them.
    private static int ReadDocuments(global::OneYaml.YamlLimits limits)
    {
        string one = "---\n- &a " + new string('v', 100_000) + "\n" + string.Concat(Enumerable.Repeat("- *a\n", 10));
        var parser = new Core.Parser(new StringReader(string.Concat(Enumerable.Repeat(one, 9))), limits);
        var deserializer = new CmS.DeserializerBuilder().WithLimits(limits).Build();
        Core.ParserExtensions.Consume<Core.Events.StreamStart>(parser);

        int documents = 0;
        while (parser.Current is Core.Events.DocumentStart)
        {
            Assert.Equal(11, deserializer.Deserialize<List<string>>(parser).Count);
            documents++;
        }

        return documents;
    }

    [Fact]
    public void Each_document_of_a_stream_has_a_budget_of_its_own_for_one_parser()
    {
        // The numbers of the untrusted preset in limits built anew, which stay per document.
        var perDocument = new global::OneYaml.YamlLimits { AliasByteFactor = 2, AliasByteFloor = 8L * 1024 * 1024 };
        Assert.Equal(9, ReadDocuments(perDocument));
    }

    [Fact]
    public void Under_the_untrusted_preset_the_documents_of_one_parser_share_a_budget()
    {
        var e = Assert.Throws<Core.AliasExpansionLimitExceededException>(() => ReadDocuments(global::OneYaml.YamlLimits.Untrusted));
        Assert.Contains("All documents of a file share this budget", e.Message, StringComparison.Ordinal);
    }

    private sealed class Empty
    {
    }

    private sealed class Used
    {
        public List<List<string>>? use { get; set; }
    }

    // The aliases inside *b are paid for with it, whether the binder reads them or skips the members before.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_alias_below_one_already_paid_for_costs_nothing_more(bool read)
    {
        string yaml = "x-a: &a " + new string('v', 1_000_000) + "\nx-b: &b [*a,*a,*a,*a,*a]\nuse: [*b]\n";
        CmS.IDeserializer deserializer = new CmS.DeserializerBuilder().WithLimits(global::OneYaml.YamlLimits.Untrusted).IgnoreUnmatchedProperties().Build();

        if (read)
        {
            Assert.Equal(5, deserializer.Deserialize<Used>(yaml).use![0].Count);
        }
        else
        {
            Assert.NotNull(deserializer.Deserialize<Empty>(yaml));
        }
    }
}
