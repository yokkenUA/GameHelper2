// <copyright file="RequestGate.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Utils
{
    using System;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    ///     Paces requests to one web API (at least 1 s apart, one at a time) and honours 429 Retry-After
    ///     with an exponential fallback. One instance per API host.
    /// </summary>
    internal sealed class RequestGate
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private DateTimeOffset nextRequest;
        private long retryAtUtcTicks;
        private int fallbackMinutes = 1;

        /// <summary>Gets the time before which the API must not be called again (MinValue-like when none).</summary>
        internal DateTimeOffset RetryAt => new(Interlocked.Read(ref this.retryAtUtcTicks), TimeSpan.Zero);

        /// <summary>Returns null when the API asks clients to back off. The caller owns any response.</summary>
        /// <param name="client">HTTP client.</param>
        /// <param name="url">Request URL.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The response, or null during a back-off.</returns>
        internal async Task<HttpResponseMessage?> GetAsync(HttpClient client, string url, CancellationToken token = default)
        {
            await this.gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (DateTimeOffset.UtcNow < this.RetryAt)
                {
                    return null;
                }

                var delay = this.nextRequest - DateTimeOffset.UtcNow;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                }

                this.nextRequest = DateTimeOffset.UtcNow.AddSeconds(1);
                var response = await client.GetAsync(url, token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.TooManyRequests)
                {
                    if (response.IsSuccessStatusCode)
                    {
                        this.fallbackMinutes = 1;
                    }

                    return response;
                }

                using (response)
                {
                    var now = DateTimeOffset.UtcNow;
                    var retry = response.Headers.RetryAfter;
                    var delayUntil = retry?.Date ?? now.Add(retry?.Delta ?? TimeSpan.FromMinutes(this.fallbackMinutes));
                    if (delayUntil <= now)
                    {
                        delayUntil = now.AddSeconds(1);
                    }

                    Interlocked.Exchange(ref this.retryAtUtcTicks, delayUntil.UtcTicks);
                    this.fallbackMinutes = Math.Min(30, this.fallbackMinutes * 2);
                }

                return null;
            }
            finally
            {
                this.gate.Release();
            }
        }
    }
}
