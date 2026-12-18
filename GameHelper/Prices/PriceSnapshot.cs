// <copyright file="ProviderData.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Prices
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Text;
    using GameHelper.RemoteEnums;
    using Newtonsoft.Json.Linq;

    /// <summary>
    ///     Immutable set of prices of ONE provider for one league. Never modified after construction,
    ///     so readers on any thread need no lock.
    /// </summary>
    internal sealed class ProviderData
    {
        internal ProviderData(
            string league,
            DateTime updatedUtc,
            double divineToExalted,
            double chaosToExalted,
            Dictionary<string, double> byName,
            Dictionary<string, double> byArt,
            Dictionary<string, string> artNames,
            Dictionary<string, string> byMeta,
            int schemaVersion)
        {
            this.League = league;
            this.UpdatedUtc = updatedUtc;
            this.DivineToExalted = divineToExalted;
            this.ChaosToExalted = chaosToExalted;
            this.ByName = byName;
            this.ByArt = byArt;
            this.ArtNames = artNames;
            this.ByMeta = byMeta;
            this.SchemaVersion = schemaVersion;
        }

        internal string League { get; }

        internal DateTime UpdatedUtc { get; }

        internal double DivineToExalted { get; }

        /// <summary>Chaos rate from the rates block (0 when absent); the service falls back to the "Chaos Orb" row price.</summary>
        internal double ChaosToExalted { get; }

        internal Dictionary<string, double> ByName { get; }

        internal Dictionary<string, double> ByArt { get; }

        internal Dictionary<string, string> ArtNames { get; }

        /// <summary>Gets normalised metadata path to normalised name key (poe2scout only; empty for poe.ninja).</summary>
        internal Dictionary<string, string> ByMeta { get; }

        /// <summary>Gets the schema version of the cache file this data belongs to.</summary>
        internal int SchemaVersion { get; }

        /// <summary>Gets a value indicating whether the snapshot has priced name keys.</summary>
        internal bool HasData => this.ByName.Count > 0;

        /// <summary>Lowercase and keep only a-z0-9 (matches game UI names against poe.ninja names).</summary>
        internal static string Normalize(string? s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return string.Empty;
            }

            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                if (c >= 'A' && c <= 'Z')
                {
                    sb.Append((char)(c + 32));
                }
                else if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        /// <summary>Art id: the image/icon file name without extension.</summary>
        internal static string ExtractArtId(string? imageUrl)
        {
            if (string.IsNullOrEmpty(imageUrl))
            {
                return string.Empty;
            }

            var s = imageUrl;
            var q = s.IndexOf('?');
            if (q >= 0)
            {
                s = s.Substring(0, q);
            }

            var slash = s.LastIndexOf('/');
            if (slash >= 0)
            {
                s = s.Substring(slash + 1);
            }

            var dot = s.LastIndexOf('.');
            if (dot > 0)
            {
                s = s.Substring(0, dot);
            }

            return s;
        }

        /// <summary>poe.ninja's tablet variant label for an item rarity.</summary>
        internal static string RarityVariant(Rarity rarity) => rarity switch
        {
            Rarity.Magic => "Magic",
            Rarity.Rare => "Rare",
            Rarity.Unique => "Unique",
            _ => "Normal",
        };

        internal bool TryGetByName(string? englishName, out ItemPrice price)
        {
            price = default;
            var key = Normalize(englishName);
            if (key.Length == 0 || !this.ByName.TryGetValue(key, out var ex) || ex <= 0)
            {
                return false;
            }

            price = new ItemPrice(englishName!, ex);
            return true;
        }

        internal bool TryGetByArt(string? artKey, out ItemPrice price)
        {
            price = default;
            var key = Normalize(artKey);
            if (key.Length == 0 || !this.ByArt.TryGetValue(key, out var ex) || ex <= 0)
            {
                return false;
            }

            price = new ItemPrice(this.ArtNames.TryGetValue(key, out var nm) && nm.Length > 0 ? nm : artKey!, ex);
            return true;
        }

        internal bool TryGetName(string? artKey, out string englishName)
        {
            englishName = string.Empty;
            var key = Normalize(artKey);
            return key.Length > 0 && this.ArtNames.TryGetValue(key, out englishName!) && englishName.Length > 0;
        }
    }

    /// <summary>
    ///     Accumulates poe.ninja-shaped responses (also synthesised from poe2scout rows) into a
    ///     <see cref="ProviderData"/>. Used by one background task only.
    /// </summary>
    internal sealed class ProviderDataBuilder
    {
        private readonly Dictionary<string, double> byName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double> byArt = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> artNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> byMeta = new(StringComparer.Ordinal);

        private double currencyDivToEx;
        private double currencyChaosToEx;
        private double firstDivToEx;
        private double firstChaosToEx;

        /// <summary>Gets the exchange responses that parsed.</summary>
        internal int ExchangeOk { get; private set; }

        /// <summary>Gets the rows in all exchange responses.</summary>
        internal int ExchangeRows { get; private set; }

        /// <summary>Gets the stash responses that parsed.</summary>
        internal int StashOk { get; private set; }

        /// <summary>Gets the rows in all stash responses.</summary>
        internal int StashRows { get; private set; }

        /// <summary>
        ///     poe.ninja quotes every <c>primaryValue</c> in the league's own base currency (<c>core.primary</c>);
        ///     <c>core.rates</c> lists how many of every OTHER currency one base unit buys, so the base is absent.
        /// </summary>
        internal static void ReadRates(JObject parsed, out double baseToEx, out double divToEx, out double chaosToEx)
        {
            var core = parsed["core"] as JObject;
            var rates = core?["rates"] as JObject;
            var primary = Str(core?["primary"]) ?? string.Empty;

            double Per(string ccy) => string.Equals(primary, ccy, StringComparison.OrdinalIgnoreCase)
                ? 1.0
                : Num(rates?[ccy]);

            baseToEx = Per("exalted");
            var divPerBase = Per("divine");
            var chaosPerBase = Per("chaos");
            divToEx = divPerBase > 0 ? baseToEx / divPerBase : 0;
            chaosToEx = chaosPerBase > 0 ? baseToEx / chaosPerBase : 0;
        }

        // Tolerant readers: anything that is not the expected JSON type yields null / 0.
        internal static string? Str(JToken? token) =>
            token is JValue { Type: JTokenType.String } v ? v.Value as string : null;

        internal static double Num(JToken? token) =>
            token is JValue { Type: JTokenType.Integer or JTokenType.Float } v
            && System.Convert.ToDouble(v.Value, CultureInfo.InvariantCulture) is var d
            && double.IsFinite(d)
                ? d
                : 0;

        /// <summary>Adds an exchange overview response (lines join items by id).</summary>
        /// <returns>Number of rows in the response.</returns>
        internal int AddExchange(string type, JObject parsed)
        {
            this.ExchangeOk++;
            var rows = (parsed["lines"] as JArray)?.Count ?? 0;
            this.ExchangeRows += rows;
            ReadRates(parsed, out var localRate, out var localDivToEx, out var localChaosToEx);
            this.NoteRates(type, localDivToEx, localChaosToEx);

            var nameById = new Dictionary<string, string>(StringComparer.Ordinal);
            var bareArtById = new Dictionary<string, string>(StringComparer.Ordinal);
            var gradeById = new Dictionary<string, int>(StringComparer.Ordinal);
            var gradesPerArt = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            var levelKeyById = new Dictionary<string, string>(StringComparer.Ordinal);
            if (parsed["items"] is JArray itemsArr)
            {
                foreach (var it in itemsArr.OfType<JObject>())
                {
                    var id = Str(it["id"]);
                    if (string.IsNullOrEmpty(id))
                    {
                        continue;
                    }

                    var name = Str(it["name"]);
                    if (!string.IsNullOrEmpty(name))
                    {
                        nameById[id] = name;
                    }

                    var art = ProviderData.ExtractArtId(Str(it["image"]));
                    if (string.IsNullOrEmpty(art))
                    {
                        continue;
                    }

                    var grade = DetectCurrencyGrade(id);
                    bareArtById[id] = art;
                    gradeById[id] = grade;
                    if (!gradesPerArt.TryGetValue(art, out var grades))
                    {
                        grades = new HashSet<int>();
                        gradesPerArt[art] = grades;
                    }

                    grades.Add(grade);

                    var level = TrailingLevel(id);
                    if (level >= 0)
                    {
                        levelKeyById[id] = art + level.ToString();
                    }
                }
            }

            // The game id equals the art name except for shared-icon tier families (base/Greater/Perfect on
            // ONE icon), where the game appends a tier digit. A shared icon = one art carrying >1 grade.
            var artById = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in bareArtById)
            {
                var art = kv.Value;
                var grade = gradeById[kv.Key];
                var shared = gradesPerArt[art].Count > 1;
                var artKey = (shared && grade > 1) ? art + grade.ToString() : art;
                artById[kv.Key] = artKey;
                if (nameById.TryGetValue(kv.Key, out var nm))
                {
                    var nk = ProviderData.Normalize(artKey);
                    if (nk.Length > 0)
                    {
                        this.artNames[nk] = nm;
                    }

                    if (levelKeyById.TryGetValue(kv.Key, out var lvl))
                    {
                        var lnk = ProviderData.Normalize(lvl);
                        if (lnk.Length > 0)
                        {
                            this.artNames[lnk] = nm;
                        }
                    }
                }
            }

            if (parsed["lines"] is JArray lines)
            {
                foreach (var ln in lines.OfType<JObject>())
                {
                    var id = Str(ln["id"]);
                    var primary = Num(ln["primaryValue"]);
                    if (string.IsNullOrEmpty(id) || primary <= 0)
                    {
                        continue;
                    }

                    var price = primary * localRate;
                    if (price <= 0)
                    {
                        continue;
                    }

                    if (nameById.TryGetValue(id, out var name))
                    {
                        var key = ProviderData.Normalize(name);
                        if (key.Length > 0)
                        {
                            this.byName[key] = price;
                        }
                    }

                    if (artById.TryGetValue(id, out var artKey))
                    {
                        var k = ProviderData.Normalize(artKey);
                        if (k.Length > 0)
                        {
                            this.byArt[k] = price;
                        }
                    }

                    if (levelKeyById.TryGetValue(id, out var levelKey))
                    {
                        var lk = ProviderData.Normalize(levelKey);
                        if (lk.Length > 0)
                        {
                            this.byArt[lk] = price;
                        }
                    }
                }
            }

            return rows;
        }

        /// <summary>Adds a stash overview response (lines carry name/icon/variant inline).</summary>
        /// <returns>Number of rows in the response.</returns>
        internal int AddStash(string type, JObject parsed)
        {
            this.StashOk++;
            var rows = (parsed["lines"] as JArray)?.Count ?? 0;
            this.StashRows += rows;
            ReadRates(parsed, out var localRate, out var localDivToEx, out var localChaosToEx);
            this.NoteRates(type, localDivToEx, localChaosToEx);
            var rate = localRate > 0 ? localRate : this.ResolvedDivToEx;

            if (parsed["lines"] is JArray lines)
            {
                foreach (var ln in lines.OfType<JObject>())
                {
                    var name = Str(ln["name"]);
                    var primary = Num(ln["primaryValue"]);
                    if (string.IsNullOrEmpty(name) || primary <= 0 || rate <= 0)
                    {
                        continue;
                    }

                    var price = primary * rate;
                    var variant = Str(ln["variant"]);

                    // Name/art keep the MAX over every variant (stable fallback for uniques).
                    var nk = ProviderData.Normalize(name);
                    if (nk.Length > 0 && (!this.byName.TryGetValue(nk, out var pn) || price > pn))
                    {
                        this.byName[nk] = price;
                    }

                    var art = ProviderData.ExtractArtId(Str(ln["icon"]));
                    if (string.IsNullOrEmpty(art))
                    {
                        continue;
                    }

                    var ak = ProviderData.Normalize(art);
                    if (ak.Length > 0 && (!this.byArt.TryGetValue(ak, out var pa) || price > pa))
                    {
                        this.byArt[ak] = price;
                        this.artNames[ak] = name;
                    }

                    // art+variant keeps tablet rarities (one shared icon) apart.
                    if (!string.IsNullOrEmpty(variant))
                    {
                        var vk = ProviderData.Normalize(art + variant);
                        if (vk.Length > 0 && (!this.byArt.TryGetValue(vk, out var pv) || price > pv))
                        {
                            this.byArt[vk] = price;
                            this.artNames[vk] = name;
                        }
                    }
                }
            }

            return rows;
        }

        /// <summary>Sets the Divine/Chaos rates (Exalted per one unit) from a source without a rates block; zeros are ignored.</summary>
        /// <param name="divToEx">Exalted per Divine Orb.</param>
        /// <param name="chaosToEx">Exalted per Chaos Orb.</param>
        internal void SetRates(double divToEx, double chaosToEx)
        {
            if (divToEx > 0)
            {
                this.currencyDivToEx = divToEx;
            }

            if (chaosToEx > 0)
            {
                this.currencyChaosToEx = chaosToEx;
            }
        }

        /// <summary>Links a normalised metadata path to a normalised name key (only when that name is priced).</summary>
        /// <param name="metaKey">Normalised metadata path.</param>
        /// <param name="nameKey">Normalised name key.</param>
        internal void AddMeta(string metaKey, string nameKey)
        {
            if (metaKey.Length > 0 && nameKey.Length > 0 && this.byName.ContainsKey(nameKey))
            {
                this.byMeta[metaKey] = nameKey;
            }
        }

        /// <summary>Builds the data; null when no name key was priced.</summary>
        internal ProviderData? Build(string league, DateTime updatedUtc, int schemaVersion)
        {
            // Decided on the real priced rows, before the synthetic reference keys are added.
            if (this.byName.Count == 0)
            {
                return null;
            }

            var div = this.ResolvedDivToEx;
            var chaos = this.currencyChaosToEx > 0 ? this.currencyChaosToEx : this.firstChaosToEx;

            // The reference currencies themselves are always queryable.
            if (div > 0)
            {
                this.byName[ProviderData.Normalize("Exalted Orb")] = 1.0;
                this.byName[ProviderData.Normalize("Divine Orb")] = div;
            }

            return new ProviderData(league, updatedUtc, div, chaos, this.byName, this.byArt, this.artNames, this.byMeta, schemaVersion);
        }

        private double ResolvedDivToEx => this.currencyDivToEx > 0 ? this.currencyDivToEx : this.firstDivToEx;

        private void NoteRates(string type, double divToEx, double chaosToEx)
        {
            if (type == "Currency")
            {
                if (divToEx > 0)
                {
                    this.currencyDivToEx = divToEx;
                }

                if (chaosToEx > 0)
                {
                    this.currencyChaosToEx = chaosToEx;
                }
            }

            if (this.firstDivToEx <= 0 && divToEx > 0)
            {
                this.firstDivToEx = divToEx;
            }

            if (this.firstChaosToEx <= 0 && chaosToEx > 0)
            {
                this.firstChaosToEx = chaosToEx;
            }
        }

        // poe.ninja id slug -> trailing "-<n>" level (thaumaturgic-flux-9 -> 9), -1 if none.
        private static int TrailingLevel(string id)
        {
            var i = id.Length;
            while (i > 0 && char.IsDigit(id[i - 1]))
            {
                i--;
            }

            if (i == id.Length || i == 0 || id[i - 1] != '-')
            {
                return -1;
            }

            return int.TryParse(id.AsSpan(i), out var n) ? n : -1;
        }

        // Tier of a poe.ninja currency id slug: base=1, "greater-"=2, "perfect-"=3.
        private static int DetectCurrencyGrade(string ninjaId)
        {
            if (ninjaId.StartsWith("perfect-", StringComparison.Ordinal))
            {
                return 3;
            }

            return ninjaId.StartsWith("greater-", StringComparison.Ordinal) ? 2 : 1;
        }
    }
}
