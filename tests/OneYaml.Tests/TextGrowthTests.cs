using System.Text;
using System.Text.Json;
using Xunit;

namespace OneYaml.Tests;

/// <summary>
/// Other ways for text to outgrow the input: indentation at a deeper place, JSON escapes, and converters that read
/// their own values.
/// </summary>
public class TextGrowthTests
{
    private static long Allocated(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static void Refused(Action action, long most)
    {
        YamlException? error = null;
        WarmPools.Fill(most / 4);
        long allocated = Allocated(() => error = Assert.Throws<YamlException>(action));
        Assert.Equal(YamlErrorCategory.Limit, error!.Category);
        Assert.InRange(allocated, 0, most);
    }

    // A literal of 100,000 lines and a list of 100,000 items at the top, and a literal and a list to overwrite deep down.
    private static string Deep(int levels)
    {
        var yaml = new StringBuilder("text: |\n").Insert(8, "  x\n", 100_000);
        yaml.Append("list:\n").Insert(yaml.Length, "- 1\n", 100_000);
        for (int i = 0; i < levels; i++)
        {
            yaml.Append(' ', i).Append("k:\n");
        }

        yaml.Append(' ', levels).Append("t: |\n").Append(' ', levels + 1).Append("old\n");
        yaml.Append(' ', levels).Append("l:\n").Append(' ', levels).Append("- old\n");
        return yaml.ToString();
    }

    [Theory]
    [InlineData(false, 900, "/text", "/t")]
    [InlineData(false, 900, "/list", "/l")]
    [InlineData(true, 100, "/text", "/t")]
    [InlineData(true, 100, "/list", "/l")]
    public void A_copy_to_a_deep_place_counts_the_indentation_before_writing_it(bool untrusted, int levels, string from, string to)
    {
        YamlLimits limits = untrusted ? YamlLimits.Untrusted : YamlLimits.Default;
        string yaml = Deep(levels);
        string path = string.Concat(Enumerable.Repeat("/k", levels)) + to;
        var patch = new YamlPatch().Copy(from, path);
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = limits });

        // Reading the value to copy takes memory in proportion to it; the 20 to 180 MB of indentation must not be made.
        Refused(() => document.ApplyPatch(patch), 4 * limits.AliasByteBudget(yaml.Length));
        Assert.Equal(yaml, document.ToString());

        // The same through the node: a set from another node writes the text out again.
        Refused(() => document.Set(path, document.GetNode(from)), 4 * limits.AliasByteBudget(yaml.Length));
        Assert.Equal(yaml, document.ToString());
    }

    [Fact]
    public void A_copy_near_the_top_loads_as_before()
    {
        string yaml = Deep(4);
        using YamlDocument document = YamlDocument.Parse(yaml, new YamlDocumentOptions { Limits = YamlLimits.Untrusted });
        document.ApplyPatch(new YamlPatch().Copy("/text", "/k/k/k/k/t").Copy("/list", "/k/k/k/k/l"));
        Assert.Equal(100_000, document.GetNode("/k/k/k/k/l").Count);
    }

    [Theory]
    [InlineData('<')]
    [InlineData('\u00e9')]
    [InlineData('\u4e00')]
    public void JSON_text_that_aliases_repeat_counts_at_its_escaped_length(char c)
    {
        // 50 aliases of 100,000 bytes: 5 MB of values, which JSON writes as 10 to 30 MB.
        string yaml = "- &a " + new string(c, 100_000 / Encoding.UTF8.GetByteCount([c])) + "\n" + string.Concat(Enumerable.Repeat("- *a\n", 50));
        var options = new YamlSerializerOptions { Limits = YamlLimits.Untrusted };

        Assert.Equal(51, YamlSerializer.Deserialize<List<string>>(yaml, options)!.Count);
        Refused(() => YamlSerializer.Deserialize<JsonElement>(yaml, options), 8 * YamlLimits.Untrusted.AliasByteBudget(yaml.Length));
    }

    private sealed class Items(bool skip) : YamlConverter<List<int>>
    {
        public override List<int> Read(ref Utf8YamlReader reader, Type typeToConvert, YamlSerializerOptions options)
        {
            var read = new List<int>();
            if (skip)
            {
                reader.Skip();
                return read;
            }

            int open = 1;
            while (open > 0 && reader.Read())
            {
                open += reader.TokenType switch
                {
                    YamlTokenKind.SequenceStart or YamlTokenKind.MappingStart => 1,
                    YamlTokenKind.SequenceEnd or YamlTokenKind.MappingEnd => -1,
                    _ => 0,
                };
            }

            return read;
        }

        public override void Write(Utf8YamlEmitter emitter, List<int> value, YamlSerializerOptions options) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Aliases_inside_a_converter_value_count_their_nodes(bool skip)
    {
        string yaml = "- &a [" + string.Join(",", Enumerable.Repeat("[]", 30_000)) + "]\n" + string.Concat(Enumerable.Repeat("- {k: *a}\n", 300));
        foreach (YamlLimits limits in new[] { YamlLimits.Default, YamlLimits.Untrusted })
        {
            var options = new YamlSerializerOptions { Limits = limits, Converters = { new Items(skip) } };
            Refused(() => YamlSerializer.Deserialize<List<List<int>>>(yaml, options), 20_000_000);
        }
    }

    private sealed record Tree(string Text, Tree? Child);

    private sealed class Trees : YamlConverter<Tree>
    {
        public override Tree Read(ref Utf8YamlReader reader, Type typeToConvert, YamlSerializerOptions options)
        {
            reader.Read();
            reader.Read();
            string text = reader.GetString();
            Tree? child = null;
            reader.Read();
            if (reader.TokenType != YamlTokenKind.MappingEnd)
            {
                reader.Read();
                child = Read(ref reader, typeToConvert, options);
                reader.Read();
            }

            return new Tree(text, child);
        }

        public override void Write(Utf8YamlEmitter emitter, Tree value, YamlSerializerOptions options) => throw new NotSupportedException();
    }

    // A converter that reads its children itself, on 1 MB of text 200 levels deep, directly and through a document.
    [Fact]
    public void A_recursive_converter_does_not_copy_the_text_below_it_at_every_level()
    {
        string yaml = string.Concat(Enumerable.Repeat("{v: " + new string('x', 5_000) + ", c: ", 199)) + "{v: end" + new string('}', 200);
        var options = new YamlSerializerOptions { Converters = { new Trees() } };

        // Each string once, two bytes to a character, and small change.
        Assert.InRange(Allocated(() => Assert.NotNull(YamlSerializer.Deserialize<Tree>(yaml, options)!.Child)), 0, 6_000_000);
        using YamlDocument document = YamlDocument.Parse(yaml);
        Assert.InRange(Allocated(() => Assert.NotNull(document.Root.Deserialize<Tree>(options)!.Child)), 0, 6_000_000);
    }
}
