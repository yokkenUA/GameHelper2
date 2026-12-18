// <copyright file="PoeNinjaRequests.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Utils
{
    using System;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>Shares poe.ninja request pacing and rate limits across plugins.</summary>
    public static class PoeNinjaRequests
    {
        private static readonly RequestGate Shared = new();

        public static DateTimeOffset RetryAt => Shared.RetryAt;

        /// <summary>Returns null when poe.ninja asks clients to back off. The caller owns any response.</summary>
        public static Task<HttpResponseMessage?> GetAsync(HttpClient client, string url, CancellationToken token = default) =>
            Shared.GetAsync(client, url, token);
    }
}
