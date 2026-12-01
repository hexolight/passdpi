using System.Diagnostics;
using System.Net;

namespace PassDpi.Probe;

/// <summary>
/// Short download from Cloudflare's public speed-test endpoint. That endpoint rate-limits (429 with a
/// Retry-After of many minutes after roughly 250 MB in quick succession), so transfers are small and time-boxed,
/// the test makes only a few of them, and after a refusal none are made until the server allows it again.
/// </summary>
public static class SpeedMeter
{
    private const int MaxBytes = 5_000_000;
    private const int MinBytes = 500_000; // less than this says nothing about speed
    private static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultBackoff = TimeSpan.FromMinutes(30);
    private static long _blockedUntilTicks;

    /// <summary>Megabits per second, or null when it couldn't be measured (never an error for the caller).</summary>
    public static async Task<double?> MeasureAsync(HttpClient http, CancellationToken ct)
    {
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _blockedUntilTicks)) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(MaxTime + TimeSpan.FromSeconds(1)); // connect + headers + body
        long got = 0;
        var body = new Stopwatch();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://speed.cloudflare.com/__down?bytes={MaxBytes}");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500)
            {
                var wait = Backoff(resp.Headers.RetryAfter?.Delta, resp.Headers.RetryAfter?.Date, DateTimeOffset.UtcNow);
                Interlocked.Exchange(ref _blockedUntilTicks, (DateTime.UtcNow + wait).Ticks);
                return null;
            }
            if (!resp.IsSuccessStatusCode) return null;

            body.Start();
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            int n;
            while (body.Elapsed < MaxTime && (n = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0) got += n;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Timeout or broken connection: use what arrived, if it is enough to mean something.
        }
        return got >= MinBytes ? got * 8 / body.Elapsed.TotalSeconds / 1e6 : null;
    }

    /// <summary>How long to stay away after a refusal: what the server asked for, at least one minute.</summary>
    internal static TimeSpan Backoff(TimeSpan? delta, DateTimeOffset? date, DateTimeOffset now)
    {
        var wait = delta ?? (date - now) ?? DefaultBackoff;
        return wait < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait;
    }
}
