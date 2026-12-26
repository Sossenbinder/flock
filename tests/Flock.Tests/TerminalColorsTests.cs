namespace Flock.Tests;

public class TerminalColorsTests
{
    [Theory]
    [InlineData("PASSED: 3 passed, 0 failed", "<1;32>PASSED<>: 3 passed, 0 failed")]
    [InlineData("FAILED: 1 shard did not run to the end; 3 passed", "<1;31>FAILED<>: 1 shard did not run to the end; 3 passed")]
    [InlineData("warning: no test results from A", "<33>warning<>: no test results from A")]
    [InlineData("12:00:01 [server] Shop.Tests-1 passed (3 s)", "<2>12:00:01<> [server] Shop.Tests-1 <32>passed<> (3 s)")]
    [InlineData("12:00:01 [server] Shop.Tests-1 failed (3 s, exit 2); retrying 1 failed test", "<2>12:00:01<> [server] Shop.Tests-1 <31>failed<> (3 s, exit 2); retrying 1 failed test")]
    [InlineData("12:00:01 [server] Shop.Tests-1 started (attempt 2, 1 failed test only)", "<2>12:00:01<> [server] Shop.Tests-1 started (attempt 2, 1 failed test only)")]
    [InlineData("Shop.Tests-1  server  3s        6       0       passed (attempt 2: retried 1 failed test)  1", "Shop.Tests-1  server  3s        6       0       <32>passed<> (attempt 2: retried 1 failed test)  1")]
    [InlineData("SHARD  MACHINE  DURATION  PASSED  FAILED  RESULT  FLAKY", "SHARD  MACHINE  DURATION  PASSED  FAILED  RESULT  FLAKY")]
    [InlineData("  FAIL docker: not running", "  <31>FAIL<> docker: not running")]
    [InlineData("  ok   ssh: me@server", "  <32>ok<>   ssh: me@server")]
    [InlineData("  \"outcome\": \"passed\",", "  \"outcome\": \"passed\",")]
    public void A_line_is_coloured_by_what_it_says(string line, string expected) =>
        Assert.Equal(expected, System.Text.RegularExpressions.Regex.Replace(TerminalColors.Line(line).Replace("\e[0m", "<>"), "\e\\[([0-9;]+)m", "<$1>"));

    [Fact]
    public void Every_line_of_a_message_is_looked_at()
    {
        var plain = new StringWriter { NewLine = "\n" };
        new TerminalColors(plain).WriteLine("a\n  ok   b");
        Assert.Equal("a\n  \e[32mok\e[0m   b\n", plain.ToString());
    }
}
