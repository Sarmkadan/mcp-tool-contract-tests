using System.Text;

namespace McpToolContractTests.Tests;

public sealed class StderrCaptureTests
{
    [Fact]
    public void StderrCapture_ShortInput_IsKeptVerbatim()
    {
        var capture = new StderrCapture();

        capture.Append("first");
        capture.Append("second");

        Assert.Equal("first\nsecond\n", capture.ToString());
    }

    [Fact]
    public void StderrCapture_LongInput_KeepsHeadAndTail()
    {
        var capture = new StderrCapture();
        const int lineCount = 5000;
        const string padding = "0123456789012345678901234";
        string Line(int n) => $"numbered line {n:D6} {padding}";

        for (var n = 1; n <= lineCount; n++)
        {
            capture.Append(Line(n));
        }

        var text = capture.ToString();
        Assert.Contains(Line(1) + "\n", text, StringComparison.Ordinal);
        Assert.EndsWith(Line(lineCount) + "\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Line(2500) + "\n", text, StringComparison.Ordinal);
        Assert.Contains("characters omitted", text, StringComparison.Ordinal);
        Assert.True(text.Length < 70 * 1024, $"Captured {text.Length} characters.");
    }

    [Fact]
    public async Task StderrCapture_ConcurrentAppends_DoNotThrow()
    {
        var capture = new StderrCapture();

        var writers = Enumerable.Range(0, 8).Select(task => Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++)
            {
                capture.Append($"task {task} line {i:D4} {new string('x', 40)}");
            }
        }));

        await Task.WhenAll(writers);

        Assert.Contains("characters omitted", capture.ToString(), StringComparison.Ordinal);
    }
}
