using Xunit;

namespace OneYaml.Tests;

// A known fault, present in earlier releases too: how much stack one level of a read or a write takes depends on what
// the runtime has learned about the process by the time. On some runs a value nested close to the depth limit is refused
// on a 1 MB stack, cleanly, with a Limit error. The tests that go that deep accept exactly that refusal, on the runtimes
// where it has been measured (or that lie between two of those) and no further from the limit than the floor they give,
// and nothing else. Delete this file with the fix.
internal static class KnownStackRefusal
{
    private const string WriteMessage = "The value is nested too deeply for the stack available.";
    private const string ReadMessage = "The nesting is too deep for the stack available.";

    // The write gives the expected text, or, on one of these major versions of .NET, is refused in the documented way.
    // A refusal carries no depth, so the floor is a second write, of the same kind of value nested less deeply, that has
    // to succeed: a refusal far below the measured depths still fails the test.
    public static void AssertWrites(string expected, Func<string> write, Action writeAtFloor, params int[] mayRefuseOn)
    {
        string written;
        try
        {
            written = write();
        }
        catch (Exception e) when (mayRefuseOn.Contains(Environment.Version.Major) && IsWriteRefusal(e))
        {
            writeAtFloor();
            return;
        }

        Assert.Equal(expected, written);
    }

    // The read, which checks what it got, succeeds, or is refused in the documented way at a level no lower than the floor.
    // The input nests by the line when charactersPerLevel is 0, and otherwise on one line with that many for each level.
    public static void AssertReads(Action read, int charactersPerLevel, int floor, params int[] mayRefuseOn)
    {
        try
        {
            read();
        }
        catch (YamlException e) when (mayRefuseOn.Contains(Environment.Version.Major) && IsReadRefusal(e))
        {
            int level = charactersPerLevel == 0 ? e.Line : ((e.Column - 1) / charactersPerLevel) + 1;
            Assert.True(level >= floor, $"Refused at level {level}, below the {floor} that has to be reached: {e.Message}");
        }
    }

    private static bool IsReadRefusal(YamlException e) =>
        e.Category == YamlErrorCategory.Limit && e.Message == $"{ReadMessage} (line {e.Line}, column {e.Column})";

    // The SharpYaml adapter has its own exception type, without a category, and puts the position before the message.
    // It is told by name, so that this file does not need the adapter.
    private static bool IsWriteRefusal(Exception e) => e switch
    {
        YamlException own => own.Category == YamlErrorCategory.Limit && own.Message == WriteMessage,
        _ => e.GetType().FullName == "OneYaml.Compat.SharpYaml.YamlException" && e.Message.EndsWith(": " + WriteMessage, StringComparison.Ordinal),
    };
}
