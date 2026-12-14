using System.Net.Sockets;
using AutoOrg.Server;
using Xunit;

namespace AutoOrg.Tests;

public class StartupRetryTests
{
    [Fact]
    public async Task Retries_transient_failures_with_backoff_then_succeeds()
    {
        var attempts = 0;
        var waits = new List<TimeSpan>();
        var log = new StringWriter();
        var result = await StartupRetry.RunAsync(
            _ =>
            {
                attempts++;
                if (attempts < 4) throw new InvalidOperationException("wrap", new SocketException((int)SocketError.ConnectionRefused));
                return Task.FromResult("up");
            },
            TimeSpan.FromSeconds(60),
            log,
            delay: (d, _) => { waits.Add(d); return Task.CompletedTask; },
            elapsed: () => TimeSpan.FromSeconds(waits.Sum(w => w.TotalSeconds)));

        Assert.Equal("up", result);
        Assert.Equal(4, attempts);
        Assert.Equal(new[] { 1.0, 2.0, 4.0 }, waits.Select(w => w.TotalSeconds));
        Assert.Contains("startup attempt 1 failed", log.ToString());
    }

    [Fact]
    public async Task Gives_up_when_the_budget_is_spent()
    {
        var waited = TimeSpan.Zero;
        var attempts = 0;
        await Assert.ThrowsAsync<TimeoutException>(() => StartupRetry.RunAsync<string>(
            _ => { attempts++; throw new TimeoutException("db"); },
            TimeSpan.FromSeconds(10),
            TextWriter.Null,
            delay: (d, _) => { waited += d; return Task.CompletedTask; },
            elapsed: () => waited));
        Assert.Equal(4, attempts); // waits 1 + 2 + 4 = 7s; the next 8s wait would pass 10s
    }

    [Fact]
    public async Task Does_not_retry_configuration_errors()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<ArgumentException>(() => StartupRetry.RunAsync<string>(
            _ => { attempts++; throw new ArgumentException("bad flag"); },
            TimeSpan.FromSeconds(60),
            TextWriter.Null,
            delay: (_, _) => Task.CompletedTask));
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(null, 120)]
    [InlineData("0", 0)]
    [InlineData("30", 30)]
    public void Budget_comes_from_AORG_STARTUP_RETRY_SEC(string? raw, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), StartupRetry.BudgetFromEnvironment(raw));
}
