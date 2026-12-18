// <copyright file="IPriceProvider.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Prices
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Threading;
    using System.Threading.Tasks;
    using GameHelper.Utils;
    using Newtonsoft.Json;

    /// <summary>
    ///     How a provider refresh ended. Success and Partial count as success; ZeroRows, BackOff and Failed
    ///     as failure (back-off counter); Deferred and NotAvailable as neither.
    /// </summary>
    internal enum ProviderOutcome
    {
        /// <summary>All requested data arrived.</summary>
        Success,

        /// <summary>Some types failed or were empty, at least one row was parsed.</summary>
        Partial,

        /// <summary>The API answered but no row could be priced.</summary>
        ZeroRows,

        /// <summary>The API asked clients to back off.</summary>
        BackOff,

        /// <summary>Not started because the provider's back-off is still running.</summary>
        Deferred,

        /// <summary>The provider does not offer this league.</summary>
        NotAvailable,

        /// <summary>Network or parsing failure.</summary>
        Failed,
    }

    /// <summary>
    ///     Result of one provider cache read or refresh.
    /// </summary>
    /// <param name="Data">The data (null unless success or a cache hit).</param>
    /// <param name="Outcome">How it ended.</param>
    /// <param name="Error">Failure or partial text, empty when none.</param>
    /// <param name="FromCache">True when the data came from the disk cache.</param>
    internal sealed record ProviderResult(ProviderData? Data, ProviderOutcome Outcome, string Error, bool FromCache);

    /// <summary>
    ///     One price source. Methods run on a background task and never touch settings or the render thread.
    /// </summary>
    internal interface IPriceProvider
    {
        /// <summary>Gets the short id used in logs and errors ("ninja" or "scout").</summary>
        string Id { get; }

        /// <summary>Gets the disk cache path.</summary>
        string CachePath { get; }

        /// <summary>Gets the back-off end of this provider's request gate.</summary>
        DateTimeOffset RetryAt { get; }

        /// <summary>Reads the cache when it matches the league and schema; null otherwise.</summary>
        /// <param name="league">Effective league.</param>
        /// <param name="futureStamp">True when the stored time lies in the future (data is then treated as stale).</param>
        /// <returns>The cached data or null.</returns>
        ProviderData? TryReadCache(string league, out bool futureStamp);

        /// <summary>Writes the cache atomically (unique temp file, then move).</summary>
        /// <param name="data">Data to store.</param>
        void WriteCache(ProviderData data);

        /// <summary>Drops provider state kept besides the data (league and category lists). Called by Clear cache.</summary>
        void ClearMemory();

        /// <summary>Downloads a fresh data set.</summary>
        /// <param name="league">Effective league.</param>
        /// <param name="ct">Cancels the refresh (newer generation or shutdown).</param>
        /// <returns>The result.</returns>
        Task<ProviderResult> FetchAsync(string league, CancellationToken ct);
    }

    /// <summary>
    ///     JSON shape of a provider cache file. poe2scout fills the optional lists.
    /// </summary>
    internal sealed class ProviderCacheDto
    {
        public int SchemaVersion { get; set; }

        public string League { get; set; } = string.Empty;

        public DateTime UpdatedUtc { get; set; }

        public double DivineToExalted { get; set; }

        public double ChaosToExalted { get; set; }

        public Dictionary<string, double>? ByName { get; set; }

        public Dictionary<string, double>? ByArt { get; set; }

        public Dictionary<string, string>? ArtNames { get; set; }

        public Dictionary<string, string>? ByMeta { get; set; }

        public List<string>? CurrencyCategories { get; set; }

        public List<string>? UniqueCategories { get; set; }

        public DateTime LeaguesFetchedUtc { get; set; }

        public List<ScoutLeagueDto>? Leagues { get; set; }

        /// <summary>One poe2scout league entry (name and its own rates).</summary>
        internal sealed class ScoutLeagueDto
        {
            public string Value { get; set; } = string.Empty;

            public double DivinePrice { get; set; }

            public double ChaosDivinePrice { get; set; }
        }

        /// <summary>Reads and deserialises a cache file; null when missing or unreadable.</summary>
        /// <param name="id">Provider id for the log.</param>
        /// <param name="path">File path.</param>
        /// <returns>The DTO or null.</returns>
        internal static ProviderCacheDto? Read(string id, string path)
        {
            try
            {
                return File.Exists(path) ? JsonConvert.DeserializeObject<ProviderCacheDto>(File.ReadAllText(path)) : null;
            }
            catch (Exception ex)
            {
                Log.Warning($"{id}: cache unreadable: {ex.Message}", "Prices");
                return null;
            }
        }

        /// <summary>Builds the data of a DTO that matches the league and schema; null otherwise.</summary>
        /// <param name="id">Provider id for the log.</param>
        /// <param name="dto">The DTO.</param>
        /// <param name="league">Effective league.</param>
        /// <param name="schema">Expected schema version.</param>
        /// <param name="futureStamp">True when the stored time lies in the future.</param>
        /// <returns>The data or null.</returns>
        internal static ProviderData? ToData(string id, ProviderCacheDto? dto, string league, int schema, out bool futureStamp)
        {
            futureStamp = false;
            if (dto == null
                || dto.SchemaVersion != schema
                || dto.ByName == null
                || dto.ByName.Count == 0
                || !string.Equals(dto.League, league, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var updated = dto.UpdatedUtc.Kind == DateTimeKind.Utc ? dto.UpdatedUtc : dto.UpdatedUtc.ToUniversalTime();
            if (updated > DateTime.UtcNow)
            {
                // Clock moved back or a bad file: use the data but download anew.
                futureStamp = true;
                updated = DateTime.UtcNow;
            }

            Log.Info($"{id}: cache loaded: league \"{league}\", age {(int)(DateTime.UtcNow - updated).TotalMinutes} min, {dto.ByName.Count} name keys", "Prices");
            return new ProviderData(
                league,
                updated,
                dto.DivineToExalted,
                dto.ChaosToExalted,
                dto.ByName,
                dto.ByArt ?? new Dictionary<string, double>(),
                dto.ArtNames ?? new Dictionary<string, string>(),
                dto.ByMeta ?? new Dictionary<string, string>(),
                schema);
        }

        /// <summary>Fills the shared fields from <paramref name="data"/>.</summary>
        /// <param name="data">Data to store.</param>
        /// <returns>The DTO.</returns>
        internal static ProviderCacheDto From(ProviderData data) => new()
        {
            SchemaVersion = data.SchemaVersion,
            League = data.League,
            UpdatedUtc = data.UpdatedUtc,
            DivineToExalted = data.DivineToExalted,
            ChaosToExalted = data.ChaosToExalted,
            ByName = data.ByName,
            ByArt = data.ByArt,
            ArtNames = data.ArtNames,
            ByMeta = data.ByMeta,
        };
    }
}
