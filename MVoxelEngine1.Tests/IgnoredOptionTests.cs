using System.Globalization;
using MVoxelEngine1.Infrastructure.Flags;

namespace MVoxelEngine1.Tests;

public sealed class IgnoredOptionTests
{
    [Theory]
    [InlineData("--sede 5", "sede")]
    [InlineData("--seed", "seed")]
    [InlineData("--seed abc", "abc")]
    [InlineData("stray", "stray")]
    public void AnIgnoredOptionIsReportedOnOneLine(string commandLine, string offendingText)
    {
        using var messages = new StringWriter(CultureInfo.InvariantCulture);
        try
        {
            ConsoleFlags.Parse(commandLine.Split(' '), messages);
            string line = Assert.Single(messages.ToString().Split(messages.NewLine, StringSplitOptions.RemoveEmptyEntries));
            Assert.Contains(offendingText, line, StringComparison.Ordinal);
        }
        finally
        {
            ConsoleFlags.Parse([]);
        }
    }

    [Fact]
    public void AValidCommandLineIsNotReported()
    {
        using var messages = new StringWriter(CultureInfo.InvariantCulture);
        try
        {
            ConsoleFlags.Parse([
                "--game", "Default",
                "--seed", "5",
                "--faceGenerationMode", "Optimized",
                "--renderStreamingIfAllowed", "false",
                "--worldGenWorkersPerCore", "0.5"], messages);
            Assert.Equal(string.Empty, messages.ToString());
        }
        finally
        {
            ConsoleFlags.Parse([]);
        }
    }

    [Fact]
    public void AnUnreadableValueKeepsTheEarlierValue()
    {
        using var messages = new StringWriter(CultureInfo.InvariantCulture);
        try
        {
            ConsoleFlags.Parse(["--seed", "5", "--seed", "abc"], messages);
            Assert.Equal(5, ConsoleFlags.consoleFlags.seed);
        }
        finally
        {
            ConsoleFlags.Parse([]);
        }
    }
}
