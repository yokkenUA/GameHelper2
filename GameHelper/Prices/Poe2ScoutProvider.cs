// <copyright file="Poe2ScoutProvider.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Prices
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using GameHelper.Utils;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    /// <summary>
    ///     poe2scout.com API (realm poe2) with its own request gate. Fills items poe.ninja does not list and
    ///     supplies metadata paths for currency. All state here is touched by the provider's one background task only.
    /// </summary>
    internal sealed class Poe2ScoutProvider : IPriceProvider
    {
        internal const int Schema = 1;

        private const string Base = "https://api.poe2scout.com/poe2";
        private const int PerPage = 250;
        private const int MaxPages = 20;
        private static readonly TimeSpan LeagueTtl = TimeSpan.FromHours(12);

        private readonly RequestGate gate = new();
        private List<ProviderCacheDto.ScoutLeagueDto>? leagues;
        private DateTime leaguesFetchedUtc = DateTime.MinValue;
        private List<string>? currencyCategories;
        private List<string>? uniqueCategories;

        private enum Kind
        {
            Ok,
            BackOff,
            BadLeague,
            Error,
        }

        /// <inheritdoc/>
        public string Id => "scout";

        /// <inheritdoc/>
        public string CachePath => "configs/prices/scout.json";

        /// <inheritdoc/>
        public DateTimeOffset RetryAt => this.gate.RetryAt;

        /// <inheritdoc/>
        public ProviderData? TryReadCache(string league, out bool futureStamp)
        {
            var dto = ProviderCacheDto.Read(this.Id, this.CachePath);
            if (dto != null && this.leagues == null && dto.Leagues is { Count: > 0 })
            {
                // League and category lists survive a league mismatch: they are not league data.
                this.leagues = dto.Leagues;
                this.leaguesFetchedUtc = dto.LeaguesFetchedUtc;
            }

            if (dto != null && this.currencyCategories == null && dto.CurrencyCategories is { Count: > 0 })
            {
                this.currencyCategories = dto.CurrencyCategories;
                this.uniqueCategories = dto.UniqueCategories ?? new List<string>();
            }

            return ProviderCacheDto.ToData(this.Id, dto, league, Schema, out futureStamp);
        }

        /// <inheritdoc/>
        public void WriteCache(ProviderData data)
        {
            var dto = ProviderCacheDto.From(data);
            dto.CurrencyCategories = this.currencyCategories;
            dto.UniqueCategories = this.uniqueCategories;
            dto.Leagues = this.leagues;
            dto.LeaguesFetchedUtc = this.leaguesFetchedUtc;
            PriceService.WriteAtomic(this.CachePath, JsonConvert.SerializeObject(dto));
        }

        /// <inheritdoc/>
        public void ClearMemory()
        {
            this.leagues = null;
            this.leaguesFetchedUtc = DateTime.MinValue;
            this.currencyCategories = null;
            this.uniqueCategories = null;
        }

        /// <inheritdoc/>
        public async Task<ProviderResult> FetchAsync(string league, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();

            // 1. League list: the league must exist on poe2scout, otherwise no further request is made.
            var entry = await this.FindLeagueAsync(league, ct).ConfigureAwait(false);
            if (entry.Abort != null)
            {
                return entry.Abort;
            }

            var info = entry.Entry!;
            var leagueEsc = Uri.EscapeDataString(info.Value);

            // 2. Categories (they vary by league).
            var catUrl = $"{Base}/Leagues/{leagueEsc}/Items/Categories";
            var (catKind, catJson, catError) = await this.GetJsonAsync(catUrl, ct).ConfigureAwait(false);
            switch (catKind)
            {
                case Kind.BackOff:
                    return this.BackOff();
                case Kind.BadLeague:
                    return this.NotOnScout(league);
            }

            List<string> currencyCats;
            List<string> uniqueCats;
            if (catKind == Kind.Ok && catJson is JObject catObj)
            {
                currencyCats = ApiIds(catObj["CurrencyCategories"]);
                uniqueCats = ApiIds(catObj["UniqueCategories"]);
                this.currencyCategories = currencyCats;
                this.uniqueCategories = uniqueCats;
            }
            else if (this.currencyCategories != null)
            {
                Log.Warning($"scout: category list failed ({catError}); using the cached list", "Prices");
                currencyCats = this.currencyCategories;
                uniqueCats = this.uniqueCategories ?? new List<string>();
            }
            else
            {
                var msg = $"category list failed: {(catKind == Kind.Ok ? "unexpected reply" : catError)}";
                Log.Warning($"scout: refresh end: {msg}", "Prices");
                return new ProviderResult(null, ProviderOutcome.Failed, msg, false);
            }

            // 3. Rows.
            var builder = new ProviderDataBuilder();
            var failed = new List<string>();
            double divine = 0;
            double chaos = 0;
            var rowCount = 0;
            foreach (var cat in currencyCats)
            {
                var (kind, rows, error) = await this.FetchRowsAsync("Currencies", leagueEsc, cat, ct).ConfigureAwait(false);
                if (kind == Kind.BackOff)
                {
                    return this.BackOff();
                }

                if (kind != Kind.Ok)
                {
                    failed.Add($"{cat}: {error}");
                    Log.Warning($"scout: category {cat} failed: {error} ({rows.Count} row(s) kept)", "Prices");
                    if (rows.Count == 0)
                    {
                        continue;
                    }
                }

                rowCount += rows.Count;
                var items = new JArray();
                var lines = new JArray();
                var metas = new List<(string Meta, string Name)>();
                foreach (var row in rows)
                {
                    var apiId = ProviderDataBuilder.Str(row["ApiId"]);
                    var text = ProviderDataBuilder.Str(row["Text"]);
                    var price = ParseNumber(row["CurrentPrice"]);
                    if (string.IsNullOrEmpty(apiId) || string.IsNullOrEmpty(text) || price <= 0)
                    {
                        continue;
                    }

                    items.Add(new JObject { ["id"] = apiId, ["name"] = text, ["image"] = ProviderDataBuilder.Str(row["IconUrl"]) });
                    lines.Add(new JObject { ["id"] = apiId, ["primaryValue"] = price });
                    metas.Add((ProviderData.Normalize(ProviderDataBuilder.Str(row["BaseItemTypeId"])), ProviderData.Normalize(text)));
                    if (apiId == "divine")
                    {
                        divine = price;
                    }
                    else if (apiId == "chaos")
                    {
                        chaos = price;
                    }
                }

                // The same exchange key builder as poe.ninja: one synthetic response per category (tier grouping per category).
                builder.AddExchange("scout:" + cat, Synthetic(items, lines));
                foreach (var (meta, name) in metas)
                {
                    builder.AddMeta(meta, name);
                }
            }

            foreach (var cat in uniqueCats)
            {
                var (kind, rows, error) = await this.FetchRowsAsync("Uniques", leagueEsc, cat, ct).ConfigureAwait(false);
                if (kind == Kind.BackOff)
                {
                    return this.BackOff();
                }

                if (kind != Kind.Ok)
                {
                    failed.Add($"{cat}: {error}");
                    Log.Warning($"scout: unique category {cat} failed: {error} ({rows.Count} row(s) kept)", "Prices");
                    if (rows.Count == 0)
                    {
                        continue;
                    }
                }

                rowCount += rows.Count;
                var lines = new JArray();
                foreach (var row in rows)
                {
                    // Name only: Type/Text carry the base type.
                    var name = ProviderDataBuilder.Str(row["Name"]);
                    var price = ParseNumber(row["CurrentPrice"]);
                    if (string.IsNullOrEmpty(name) || price <= 0)
                    {
                        continue;
                    }

                    lines.Add(new JObject { ["name"] = name, ["icon"] = ProviderDataBuilder.Str(row["IconUrl"]), ["primaryValue"] = price });
                }

                builder.AddStash("scout:" + cat, Synthetic(new JArray(), lines));
            }

            ct.ThrowIfCancellationRequested();

            // Rates: the Divine/Chaos rows, else the league entry (ex per div; ex per chaos = div / chaos-per-div).
            if (divine <= 0)
            {
                divine = info.DivinePrice;
            }

            if (chaos <= 0 && info.ChaosDivinePrice > 0)
            {
                chaos = info.DivinePrice / info.ChaosDivinePrice;
            }

            builder.SetRates(divine, chaos);
            var data = builder.Build(league, DateTime.UtcNow, Schema);
            if (data == null)
            {
                var text = $"league \"{league}\": poe2scout returned no priced rows ({rowCount} row(s)); failures: {string.Join("; ", failed)}";
                Log.Warning($"scout: refresh end: {text} ({sw.ElapsedMilliseconds} ms)", "Prices");
                return new ProviderResult(null, ProviderOutcome.ZeroRows, text, false);
            }

            var partial = failed.Count > 0 ? $"league \"{league}\": partial - failed: {string.Join(", ", failed)}" : string.Empty;
            Log.Info(
                $"scout: refresh end: league \"{league}\", failed [{string.Join(", ", failed.Select(f => f.Split(':')[0]))}], rows {rowCount}, name keys {data.ByName.Count}, {sw.ElapsedMilliseconds} ms",
                "Prices");
            return new ProviderResult(data, partial.Length > 0 ? ProviderOutcome.Partial : ProviderOutcome.Success, partial, false);
        }

        private static JObject Synthetic(JArray items, JArray lines) => new()
        {
            ["core"] = new JObject { ["primary"] = "exalted", ["rates"] = new JObject() },
            ["items"] = items,
            ["lines"] = lines,
        };

        private static List<string> ApiIds(JToken? token) =>
            (token as JArray)?.OfType<JObject>()
                .Select(o => ProviderDataBuilder.Str(o["ApiId"]))
                .Where(s => !string.IsNullOrEmpty(s))
                .Select(s => s!)
                .ToList() ?? new List<string>();

        // Numbers may arrive as numbers or numeric strings; anything else is 0.
        private static double ParseNumber(JToken? token)
        {
            if (token is not JValue v)
            {
                return 0;
            }

            double d;
            switch (v.Type)
            {
                case JTokenType.Integer:
                case JTokenType.Float:
                    d = Convert.ToDouble(v.Value, CultureInfo.InvariantCulture);
                    break;
                case JTokenType.String:
                    if (!double.TryParse((string?)v.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                    {
                        return 0;
                    }

                    break;
                default:
                    return 0;
            }

            return double.IsFinite(d) ? d : 0;
        }

        private ProviderResult BackOff()
        {
            var msg = $"poe2scout asked to back off; next attempt after {this.RetryAt.LocalDateTime:HH:mm:ss}";
            Log.Warning($"scout: refresh aborted: {msg}", "Prices");
            return new ProviderResult(null, ProviderOutcome.BackOff, msg, false);
        }

        private ProviderResult NotOnScout(string league)
        {
            // Re-read the league list on the next attempt.
            this.leaguesFetchedUtc = DateTime.MinValue;
            Log.Info($"scout: league \"{league}\" not on poe2scout", "Prices");
            return new ProviderResult(null, ProviderOutcome.NotAvailable, "league not on poe2scout", false);
        }

        private async Task<(ProviderResult? Abort, ProviderCacheDto.ScoutLeagueDto? Entry)> FindLeagueAsync(string league, CancellationToken ct)
        {
            if (this.leagues == null || DateTime.UtcNow - this.leaguesFetchedUtc >= LeagueTtl)
            {
                var (kind, json, error) = await this.GetJsonAsync($"{Base}/Leagues", ct).ConfigureAwait(false);
                if (kind == Kind.BackOff)
                {
                    return (this.BackOff(), null);
                }

                if (kind == Kind.Ok && json is JArray arr)
                {
                    var list = new List<ProviderCacheDto.ScoutLeagueDto>();
                    foreach (var o in arr.OfType<JObject>())
                    {
                        var name = ProviderDataBuilder.Str(o["Value"])?.Trim();
                        if (!string.IsNullOrEmpty(name))
                        {
                            list.Add(new ProviderCacheDto.ScoutLeagueDto
                            {
                                Value = name,
                                DivinePrice = ParseNumber(o["DivinePrice"]),
                                ChaosDivinePrice = ParseNumber(o["ChaosDivinePrice"]),
                            });
                        }
                    }

                    if (list.Count > 0)
                    {
                        this.leagues = list;
                        this.leaguesFetchedUtc = DateTime.UtcNow;
                        Log.Info($"scout: league list fetched: {list.Count} leagues", "Prices");
                    }
                }

                if (this.leagues == null)
                {
                    var msg = $"league list failed: {(kind == Kind.Ok ? "unexpected reply" : error)}";
                    Log.Warning($"scout: refresh end: {msg}", "Prices");
                    return (new ProviderResult(null, ProviderOutcome.Failed, msg, false), null);
                }
            }

            var found = this.leagues.FirstOrDefault(l => string.Equals(l.Value, league.Trim(), StringComparison.OrdinalIgnoreCase));
            return found == null ? (this.NotOnScout(league), null) : (null, found);
        }

        // Pages through a ByCategory endpoint; Kind.Ok with all rows, or the first failure together with the rows
        // of the earlier pages. BackOff is the only kind whose rows the caller drops.
        private async Task<(Kind Kind, List<JObject> Rows, string Error)> FetchRowsAsync(
            string path, string leagueEsc, string category, CancellationToken ct)
        {
            var rows = new List<JObject>();
            var catEsc = Uri.EscapeDataString(category);
            for (var page = 1; page <= MaxPages; page++)
            {
                var url = $"{Base}/Leagues/{leagueEsc}/{path}/ByCategory?Category={catEsc}&ReferenceCurrency=exalted&PerPage={PerPage}&Page={page}";
                var (kind, json, error) = await this.GetJsonAsync(url, ct, false).ConfigureAwait(false);
                if (kind != Kind.Ok)
                {
                    return (kind, rows, $"page {page}: {error}");
                }

                if (json is not JObject obj)
                {
                    return (Kind.Error, rows, $"page {page}: unexpected reply");
                }

                var items = obj["Items"];
                if (items is JValue { Type: JTokenType.String } sv)
                {
                    try
                    {
                        items = JToken.Parse((string)sv.Value!);
                    }
                    catch (JsonException ex)
                    {
                        return (Kind.Error, rows, $"page {page}: {ex.Message}");
                    }
                }

                var count = 0;
                if (items is JArray arr)
                {
                    foreach (var o in arr.OfType<JObject>())
                    {
                        rows.Add(o);
                        count++;
                    }
                }

                var pages = (int)ParseNumber(obj["Pages"]);
                if (count == 0 || page >= pages)
                {
                    break;
                }
            }

            return (Kind.Ok, rows, string.Empty);
        }

        // The reply may be a JSON object/array or JSON text inside a string; both are accepted.
        // map400: HTTP 400 means "league unknown" (league list and categories only); elsewhere it is a plain error.
        private async Task<(Kind Kind, JToken? Json, string Error)> GetJsonAsync(string url, CancellationToken ct, bool map400 = true)
        {
            try
            {
                using var resp = await this.gate.GetAsync(PriceService.Http, url, ct).ConfigureAwait(false);
                if (resp == null)
                {
                    return (Kind.BackOff, null, string.Empty);
                }

                if (map400 && (int)resp.StatusCode == 400)
                {
                    return (Kind.BadLeague, null, "HTTP 400");
                }

                if (!resp.IsSuccessStatusCode)
                {
                    return (Kind.Error, null, $"HTTP {(int)resp.StatusCode}");
                }

                var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var token = JToken.Parse(text);
                if (token is JValue { Type: JTokenType.String } sv)
                {
                    token = JToken.Parse((string)sv.Value!);
                }

                return (Kind.Ok, token, string.Empty);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (Kind.Error, null, ex.Message);
            }
        }
    }
}
