// <copyright file="PoeNinjaProvider.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Prices
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using GameHelper.Utils;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    /// <summary>
    ///     poe.ninja economy API (exchange + stash overviews), paced by the shared <see cref="PoeNinjaRequests"/> gate.
    /// </summary>
    internal sealed class PoeNinjaProvider : IPriceProvider
    {
        internal const int Schema = 1;

        // poe.ninja route slug -> API type: currency->Currency fragments->Fragments abyssal-bones->Abyss
        // uncut-gems->UncutGems lineage-support-gems->LineageSupportGems essences->Essences soul-cores->SoulCores
        // idols->Idols runes->Runes omens->Ritual expedition->Expedition liquid-emotions->Delirium
        // breach-catalyst->Breach verisium->Verisium forgemarks->Forgemarks.
        private static readonly string[] ExchangeTypes =
        {
            "Currency", "Fragments", "Abyss", "UncutGems", "LineageSupportGems", "Essences",
            "SoulCores", "Idols", "Runes", "Ritual", "Expedition", "Delirium", "Breach", "Verisium", "Forgemarks",
        };

        // Individually listed gear (lines carry name/icon/variant inline, no items[] join).
        private static readonly string[] StashTypes =
        {
            "UniqueWeapons", "UniqueArmours", "UniqueAccessories", "UniqueFlasks", "UniqueCharms",
            "UniqueJewels", "UniqueSanctumRelics", "UniqueTablets", "PrecursorTablets",
        };

        /// <inheritdoc/>
        public string Id => "ninja";

        /// <inheritdoc/>
        public string CachePath => "configs/prices/ninja.json";

        /// <inheritdoc/>
        public DateTimeOffset RetryAt => PoeNinjaRequests.RetryAt;

        /// <inheritdoc/>
        public ProviderData? TryReadCache(string league, out bool futureStamp) =>
            ProviderCacheDto.ToData(this.Id, ProviderCacheDto.Read(this.Id, this.CachePath), league, Schema, out futureStamp);

        /// <inheritdoc/>
        public void WriteCache(ProviderData data) =>
            PriceService.WriteAtomic(this.CachePath, JsonConvert.SerializeObject(ProviderCacheDto.From(data)));

        /// <inheritdoc/>
        public void ClearMemory()
        {
        }

        /// <inheritdoc/>
        public async Task<ProviderResult> FetchAsync(string league, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var builder = new ProviderDataBuilder();
            var failed = new List<string>();
            var empty = new List<string>();
            var leagueParam = Uri.EscapeDataString(league.Trim()).Replace("%20", "+");

            foreach (var exchange in new[] { true, false })
            {
                foreach (var type in exchange ? ExchangeTypes : StashTypes)
                {
                    var family = exchange ? "exchange/current/overview" : "stash/current/item/overview";
                    var url = $"https://poe.ninja/poe2/api/economy/{family}?league={leagueParam}&type={type}";
                    var (backoff, json, error) = await FetchJsonAsync(url, ct).ConfigureAwait(false);
                    if (backoff)
                    {
                        var msg = $"poe.ninja asked to back off; next attempt after {this.RetryAt.LocalDateTime:HH:mm:ss}";
                        Log.Warning($"ninja: refresh aborted: {msg}", "Prices");
                        return new ProviderResult(null, ProviderOutcome.BackOff, msg, false);
                    }

                    if (json == null)
                    {
                        failed.Add($"{type}: {error}");
                        Log.Warning($"ninja: type {type} failed: {error}", "Prices");
                        continue;
                    }

                    try
                    {
                        var rows = exchange ? builder.AddExchange(type, json) : builder.AddStash(type, json);
                        if (rows == 0)
                        {
                            empty.Add(type);
                        }
                    }
                    catch (Exception ex)
                    {
                        failed.Add($"{type}: {ex.Message}");
                        Log.Warning($"ninja: type {type} unusable: {ex.Message}", "Prices");
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            var data = builder.Build(league, DateTime.UtcNow, Schema);
            var totalRows = builder.ExchangeRows + builder.StashRows;
            var okTypes = builder.ExchangeOk + builder.StashOk;
            if (data == null)
            {
                var breakdown = $"exchange {builder.ExchangeOk} ok/{builder.ExchangeRows} rows, item {builder.StashOk} ok/{builder.StashRows} rows";
                var text = okTypes > 0 && totalRows == 0
                    ? $"league \"{league}\": API answered 200 for {okTypes} type(s) but returned 0 rows - wrong league name (use the API name, not the web slug) or no economy data for this league [{breakdown}]"
                    : $"league \"{league}\": no prices fetched - {okTypes} type(s) answered, {totalRows} row(s) total [{breakdown}]; failures: {string.Join("; ", failed)}";
                Log.Warning($"ninja: refresh end: {text} ({sw.ElapsedMilliseconds} ms)", "Prices");
                return new ProviderResult(null, ProviderOutcome.ZeroRows, text, false);
            }

            string partial = string.Empty;
            if (failed.Count > 0 || empty.Count > 0)
            {
                var parts = new List<string>();
                if (failed.Count > 0)
                {
                    parts.Add($"failed: {string.Join(", ", failed)}");
                }

                if (empty.Count > 0)
                {
                    parts.Add($"empty: {string.Join(", ", empty)}");
                }

                partial = $"league \"{league}\": partial - {string.Join("; ", parts)}";
            }

            var failedNames = string.Join(", ", failed.Select(f => f.Split(':')[0]));
            Log.Info(
                $"ninja: refresh end: league \"{league}\", ok {okTypes - empty.Count} type(s), empty [{string.Join(", ", empty)}], failed [{failedNames}], rows {totalRows}, name keys {data.ByName.Count}, {sw.ElapsedMilliseconds} ms",
                "Prices");
            return new ProviderResult(data, partial.Length > 0 ? ProviderOutcome.Partial : ProviderOutcome.Success, partial, false);
        }

        // Backoff = PoeNinjaRequests returned null; Json null with an error text = per-type failure.
        private static async Task<(bool Backoff, JObject? Json, string Error)> FetchJsonAsync(string url, CancellationToken token)
        {
            try
            {
                using var resp = await PoeNinjaRequests.GetAsync(PriceService.Http, url, token).ConfigureAwait(false);
                if (resp == null)
                {
                    return (true, null, string.Empty);
                }

                if (!resp.IsSuccessStatusCode)
                {
                    return (false, null, $"HTTP {(int)resp.StatusCode}");
                }

                var text = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                return (false, JObject.Parse(text), string.Empty);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }
    }
}
