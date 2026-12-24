using OneYaml.Compat.YamlDotNet.Core;
using OneYaml.Compat.YamlDotNet.Core.Events;
using OneYaml.Compat.YamlDotNet.Serialization;
using Xunit;
using YamlLimits = OneYaml.YamlLimits;

namespace OneYaml.Compat.Tests;

// A parser under the untrusted limits holds one alias budget for all the documents read from it.
public class SharedAliasBudgetTests
{
    private static int ReadAll(YamlLimits limits, int documents)
    {
        string one = "a: &a [" + string.Join(", ", Enumerable.Repeat("1", 50)) + "]\nb: [" + string.Join(", ", Enumerable.Repeat("*a", 20)) + "]\n";
        using var parser = new Parser(new StringReader(string.Concat(Enumerable.Repeat("---\n" + one, documents))), limits);
        IDeserializer deserializer = new DeserializerBuilder().Build();
        parser.Consume<StreamStart>();
        int read = 0;
        while (parser.Current is DocumentStart)
        {
            deserializer.Deserialize<object>(parser);
            read++;
        }

        return read;
    }

    [Fact]
    public void Documents_read_one_by_one_from_a_parser_share_the_budget()
    {
        Assert.Equal(90, ReadAll(YamlLimits.Untrusted, 90));
        Assert.Equal(150, ReadAll(YamlLimits.Default, 150));
        var e = Assert.ThrowsAny<OneYaml.Compat.YamlDotNet.Core.YamlException>(() => ReadAll(YamlLimits.Untrusted, 150));
        Assert.Contains("All documents of a file share this budget", e.Message, StringComparison.Ordinal);
    }
}
