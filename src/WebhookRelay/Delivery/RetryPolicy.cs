using System.Net;

namespace WebhookRelay.Delivery;

public enum Outcome { Success, Retry, DeadLetter }

public static class RetryPolicy
{
    /// <summary>2xx = done. 408/425/429/5xx and network errors = retry. Other 4xx = permanent failure.</summary>
    public static Outcome Classify(HttpStatusCode? status) => status switch
    {
        null => Outcome.Retry,
        var s when (int)s is >= 200 and < 300 => Outcome.Success,
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or (HttpStatusCode)425 => Outcome.Retry,
        var s when (int)s >= 500 => Outcome.Retry,
        _ => Outcome.DeadLetter,
    };

    /// <summary>
    /// Exponential backoff with "equal jitter": half the delay is fixed, half random. <paramref name="attempt"/> is
    /// the number of attempts already made (1 after the first failure). A Retry-After hint wins if it is longer.
    /// </summary>
    public static TimeSpan NextDelay(int attempt, TimeSpan baseDelay, TimeSpan maxDelay, Random random, TimeSpan? retryAfter = null)
    {
        var exp = baseDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, attempt - 1));
        var capped = Math.Min(exp, maxDelay.TotalMilliseconds);
        var delay = TimeSpan.FromMilliseconds(capped / 2 + random.NextDouble() * capped / 2);
        if (retryAfter is { } ra && ra > delay) delay = ra > maxDelay ? maxDelay : ra;
        return delay;
    }
}
