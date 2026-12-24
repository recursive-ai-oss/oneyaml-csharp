using Xunit;

namespace OneYaml.Tests;

// A known fault, present in earlier releases too: how much stack one level of a write takes depends on what the runtime
// has learned about the process by the time of the write. On some runs a value nested close to the depth limit is
// refused on a 1 MB stack, cleanly, with a Limit error. The tests that write that deep accept exactly that refusal on
// the runtimes where it has been measured, or that lie between two of those, and nothing else. Delete this file with the fix.
internal static class KnownStackRefusal
{
    private const string Message = "The value is nested too deeply for the stack available.";

    // The write gives the expected text, or, on one of these major versions of .NET, is refused in the documented way.
    public static void AssertWrites(string expected, Func<string> write, params int[] mayRefuseOn)
    {
        string written;
        try
        {
            written = write();
        }
        catch (Exception e) when (mayRefuseOn.Contains(Environment.Version.Major) && IsRefusal(e))
        {
            return;
        }

        Assert.Equal(expected, written);
    }

    // The SharpYaml adapter has its own exception type, without a category, and puts the position before the message.
    // It is told by name, so that this file does not need the adapter.
    private static bool IsRefusal(Exception e) => e switch
    {
        YamlException own => own.Category == YamlErrorCategory.Limit && own.Message == Message,
        _ => e.GetType().FullName == "OneYaml.Compat.SharpYaml.YamlException" && e.Message.EndsWith(": " + Message, StringComparison.Ordinal),
    };
}
