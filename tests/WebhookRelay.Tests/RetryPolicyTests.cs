using System.Net;
using WebhookRelay.Delivery;

namespace WebhookRelay.Tests;

public class RetryPolicyTests
{
    [Theory]
    [InlineData(200, Outcome.Success)]
    [InlineData(204, Outcome.Success)]
    [InlineData(400, Outcome.DeadLetter)]
    [InlineData(401, Outcome.DeadLetter)]
    [InlineData(404, Outcome.DeadLetter)]
    [InlineData(408, Outcome.Retry)]
    [InlineData(429, Outcome.Retry)]
    [InlineData(500, Outcome.Retry)]
    [InlineData(503, Outcome.Retry)]
    public void Classifies_status_codes(int code, Outcome expected) =>
        Assert.Equal(expected, RetryPolicy.Classify((HttpStatusCode)code));

    [Fact]
    public void Network_error_is_retried() => Assert.Equal(Outcome.Retry, RetryPolicy.Classify(null));

    [Fact]
    public void Backoff_grows_exponentially_within_jitter_bounds_and_is_capped()
    {
        var rnd = new Random(1);
        var b = TimeSpan.FromSeconds(10);
        var max = TimeSpan.FromSeconds(60);
        for (var i = 0; i < 200; i++)
        {
            var d1 = RetryPolicy.NextDelay(1, b, max, rnd);
            var d3 = RetryPolicy.NextDelay(3, b, max, rnd);
            var d10 = RetryPolicy.NextDelay(10, b, max, rnd);
            Assert.InRange(d1.TotalSeconds, 5, 10);
            Assert.InRange(d3.TotalSeconds, 20, 40);
            Assert.InRange(d10.TotalSeconds, 30, 60);
        }
    }

    [Fact]
    public void Retry_after_is_honoured_but_capped()
    {
        var rnd = new Random(1);
        Assert.Equal(TimeSpan.FromSeconds(45), RetryPolicy.NextDelay(1, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), rnd, TimeSpan.FromSeconds(45)));
        Assert.Equal(TimeSpan.FromSeconds(60), RetryPolicy.NextDelay(1, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), rnd, TimeSpan.FromHours(1)));
    }
}
