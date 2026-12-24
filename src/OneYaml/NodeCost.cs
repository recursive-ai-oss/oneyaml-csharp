using System;
using OneYaml.Parsing;

namespace OneYaml;

/// <summary>
/// The most text any call can hand out for one node, as the alias byte budget counts it: its value, its anchor name
/// and its tag. A collection adds the costs of the nodes below it. The reader and the document both take it from here,
/// so they count a node alike. <c>YamlNode.ToString</c> hands out source text, which can be
/// longer, and counts it separately.
/// </summary>
internal static class NodeCost
{
    /// <summary>The anchor name and the tag: the tag written out or as it stands, whichever is longer, since a caller may be handed either.</summary>
    /// <param name="anchor">The bytes of the anchor name.</param>
    /// <param name="writtenOut">The written-out length of a tag that uses a declared handle; zero otherwise.</param>
    /// <param name="asWritten">The length of the tag as it stands in the text.</param>
    public static long Properties(int anchor, int writtenOut, int asWritten) => (long)anchor + Math.Max(writtenOut, asWritten);

    /// <summary>
    /// The bytes of a scalar's value. Decoding only shortens a scalar's content, but for the two escapes that give three
    /// bytes for two, <c>\L</c> and <c>\P</c>, in double quotes.
    /// </summary>
    /// <param name="content">The scalar's content as it stands in the text.</param>
    /// <param name="style">How it is written.</param>
    /// <param name="escaped">Whether decoding changes the content.</param>
    public static int Value(ReadOnlySpan<byte> content, ScalarStyle style, bool escaped) =>
        escaped && style == ScalarStyle.DoubleQuoted ? content.Length + content.Count("\\L"u8) + content.Count("\\P"u8) : content.Length;

    /// <summary>The cost of one node, not counting nodes below it. Every node costs at least one.</summary>
    /// <param name="value">What <see cref="Value"/> gave; zero for a collection.</param>
    /// <param name="properties">What <see cref="Properties"/> gave.</param>
    public static long Of(int value, long properties) => 1 + value + properties;
}
