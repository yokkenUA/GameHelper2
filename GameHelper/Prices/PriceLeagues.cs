// <copyright file="PriceLeagues.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Prices
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using GameHelper.Utils;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    /// <summary>
    ///     Immutable view of the poe.ninja league list, replaced as a whole by the background task.
    /// </summary>
    internal sealed class PriceLeagueListState
    {
        internal PriceLeagueListState(
            IReadOnlyList<PriceLeague> leagues,
            bool isLoaded,
            DateTime fetchedUtc,
            string source,
            string lastError)
        {
            this.Leagues = leagues;
            this.IsLoaded = isLoaded;
            this.FetchedUtc = fetchedUtc;
            this.Source = source;
            this.LastError = lastError;
        }

        /// <summary>Gets the list including the always-offered Standard/Hardcore.</summary>
        internal IReadOnlyList<PriceLeague> Leagues { get; }

        /// <summary>Gets a value indicating whether the list came from the network or the disk cache.</summary>
        internal bool IsLoaded { get; }

        /// <summary>Gets when the list was produced; MinValue for the built-in fallback.</summary>
        internal DateTime FetchedUtc { get; }

        /// <summary>Gets "builtin", "disk" or "network".</summary>
        internal string Source { get; }

        /// <summary>Gets the last failed fetch's reason, empty when none.</summary>
        internal string LastError { get; }
    }

    /// <summary>
    ///     The poe.ninja PoE2 economy league list: index-state fetch, disk cache and built-in fallback.
    ///     State is posted by the background task; the tick (render thread) reads it.
    /// </summary>
    internal sealed class PriceLeagueList
    {
        private const string IndexStateUrl = "https://poe.ninja/poe2/api/data/index-state";
        private const int TtlHours = 12;

        // Offline fallback. Indexed is false on purpose: a hardcoded true would go stale one league later.
        private static readonly PriceLeague[] BuiltIn =
        {
            new("Conquerors of Wraeclast", "Conquerors of Wraeclast", false, false),
            new("HC Conquerors of Wraeclast", "HC Conquerors of Wraeclast", true, false),
            new("Standard", "Standard", false, false),
            new("Hardcore", "Hardcore", true, false),
        };

        private static readonly string[] AlwaysOffered = { "Standard", "Hardcore" };

        private readonly string filePath;
        private PriceLeagueListState state = new(WithAlwaysOffered(BuiltIn), false, DateTime.MinValue, "builtin", string.Empty);
        private int stateVersion;
        private bool diskTried;

        internal PriceLeagueList(string filePath)
        {
            this.filePath = filePath;
        }

        /// <summary>Gets the current list state.</summary>
        internal PriceLeagueListState State => Volatile.Read(ref this.state);

        /// <summary>Gets a counter that changes whenever <see cref="State"/> is replaced.</summary>
        internal int StateVersion => Volatile.Read(ref this.stateVersion);

        /// <summary>
        ///     Loads the disk copy once, then fetches the list unless the disk copy is fresh. Background task.
        /// </summary>
        internal async Task RefreshAsync(HttpClient http, CancellationToken token)
        {
            try
            {
                var freshFromDisk = false;
                if (!this.diskTried)
                {
                    this.diskTried = true;
                    freshFromDisk = this.TryLoadDisk();
                }

                if (freshFromDisk)
                {
                    return;
                }

                using var resp = await PoeNinjaRequests.GetAsync(http, IndexStateUrl, token).ConfigureAwait(false);
                if (resp == null)
                {
                    this.Fail($"poe.ninja asked to back off until {PoeNinjaRequests.RetryAt.LocalDateTime:HH:mm:ss}");
                    return;
                }

                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);

                // Only economyLeagues: build leagues carry SSF variants without economy, old ones are finished.
                var raw = JObject.Parse(json)["economyLeagues"]?.ToObject<List<LeagueDto>>();
                var clean = Sanitize(raw);
                if (clean.Count == 0)
                {
                    this.Fail("index-state returned no economyLeagues entries");
                    return;
                }

                var fetched = DateTime.UtcNow;
                this.Post(new PriceLeagueListState(WithAlwaysOffered(clean), true, fetched, "network", string.Empty));
                Log.Info($"League list fetched: {clean.Count} leagues", "Prices");
                PriceService.WriteAtomic(
                    this.filePath,
                    JsonConvert.SerializeObject(new LeagueCacheDto { FetchedUtc = fetched, Leagues = raw ?? new List<LeagueDto>() }));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // shutdown / newer request; nothing to report
            }
            catch (Exception ex)
            {
                this.Fail(ex.Message);
            }
        }

        private static IReadOnlyList<PriceLeague> WithAlwaysOffered(IEnumerable<PriceLeague> leagues)
        {
            var list = leagues.ToList();
            foreach (var name in AlwaysOffered)
            {
                if (!list.Any(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add(new PriceLeague(name, name, name == "Hardcore", false));
                }
            }

            return list;
        }

        private static List<PriceLeague> Sanitize(List<LeagueDto>? raw)
        {
            var result = new List<PriceLeague>();
            if (raw == null)
            {
                return result;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var lg in raw)
            {
                var name = lg?.Name?.Trim();
                if (string.IsNullOrEmpty(name) || !seen.Add(name))
                {
                    continue;
                }

                var display = string.IsNullOrWhiteSpace(lg!.DisplayName) ? name : lg.DisplayName!.Trim();
                result.Add(new PriceLeague(name, display, lg.Hardcore, lg.Indexed));
            }

            return result;
        }

        // True when a disk copy was loaded and is within the TTL.
        private bool TryLoadDisk()
        {
            try
            {
                if (!File.Exists(this.filePath))
                {
                    return false;
                }

                var dto = JsonConvert.DeserializeObject<LeagueCacheDto>(File.ReadAllText(this.filePath));
                var clean = Sanitize(dto?.Leagues);
                if (dto == null || clean.Count == 0)
                {
                    return false;
                }

                var fetched = dto.FetchedUtc;
                var age = DateTime.UtcNow - fetched;
                this.Post(new PriceLeagueListState(WithAlwaysOffered(clean), true, fetched, "disk", string.Empty));
                Log.Info($"League list loaded from disk cache: {clean.Count} leagues, age {(int)age.TotalMinutes} min", "Prices");
                return age <= TimeSpan.FromHours(TtlHours) && age >= TimeSpan.Zero;
            }
            catch (Exception ex)
            {
                Log.Warning($"League list cache unreadable: {ex.Message}", "Prices");
                return false;
            }
        }

        // Keeps the previous list, records the reason.
        private void Fail(string reason)
        {
            var cur = this.State;
            this.Post(new PriceLeagueListState(cur.Leagues, cur.IsLoaded, cur.FetchedUtc, cur.Source, reason));
            Log.Warning($"League list fetch failed: {reason}", "Prices");
        }

        private void Post(PriceLeagueListState next)
        {
            Volatile.Write(ref this.state, next);
            Interlocked.Increment(ref this.stateVersion);
        }

        private sealed class LeagueDto
        {
            public string? Name { get; set; }

            public string? DisplayName { get; set; }

            public bool Hardcore { get; set; }

            public bool Indexed { get; set; }
        }

        private sealed class LeagueCacheDto
        {
            public DateTime FetchedUtc { get; set; }

            public List<LeagueDto>? Leagues { get; set; }
        }
    }
}
