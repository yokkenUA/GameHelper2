// <copyright file="PriceView.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Prices
{
    using System;
    using System.Collections.Generic;
    using GameHelper.RemoteEnums;

    /// <summary>
    ///     Immutable pair of the current provider data sets. Lookups check poe.ninja first, then poe2scout;
    ///     nothing is merged into a copy. Replaced as a whole on the render thread, read from any thread.
    /// </summary>
    internal sealed class PriceView
    {
        /// <summary>The view without any data.</summary>
        internal static readonly PriceView Empty = new(null, null);

        internal PriceView(ProviderData? ninja, ProviderData? scout)
        {
            this.Ninja = ninja;
            this.Scout = scout;

            var count = ninja?.ByName.Count ?? 0;
            if (scout != null)
            {
                foreach (var key in scout.ByName.Keys)
                {
                    if (ninja == null || !ninja.ByName.ContainsKey(key))
                    {
                        count++;
                    }
                }
            }

            this.Count = count;
            this.DivineToExalted = ninja is { DivineToExalted: > 0 } ? ninja.DivineToExalted : scout?.DivineToExalted ?? 0;
            var chaos = ChaosRate(ninja);
            this.ChaosToExalted = chaos > 0 ? chaos : ChaosRate(scout);
            this.UpdatedUtc = ninja != null ? ninja.UpdatedUtc : scout?.UpdatedUtc ?? DateTime.MinValue;
        }

        internal ProviderData? Ninja { get; }

        internal ProviderData? Scout { get; }

        /// <summary>Gets the number of distinct name keys across both providers.</summary>
        internal int Count { get; }

        internal bool HasData => this.Ninja != null || this.Scout != null;

        internal double DivineToExalted { get; }

        internal double ChaosToExalted { get; }

        /// <summary>Gets poe.ninja's updated time if it has data, else poe2scout's.</summary>
        internal DateTime UpdatedUtc { get; }

        /// <summary>Gets this view without poe2scout (diagnostics: which provider supplied a key).</summary>
        internal PriceView WithoutScout() => new(this.Ninja, null);

        internal bool TryGetByName(string? englishName, out ItemPrice price)
        {
            if (this.Ninja != null && this.Ninja.TryGetByName(englishName, out price))
            {
                return true;
            }

            price = default;
            return this.Scout != null && this.Scout.TryGetByName(englishName, out price);
        }

        internal bool TryGetByArt(string? artKey, out ItemPrice price)
        {
            if (this.Ninja != null && this.Ninja.TryGetByArt(artKey, out price))
            {
                return true;
            }

            price = default;
            return this.Scout != null && this.Scout.TryGetByArt(artKey, out price);
        }

        internal bool TryGetName(string? artKey, out string englishName)
        {
            if (this.Ninja != null && this.Ninja.TryGetName(artKey, out englishName))
            {
                return true;
            }

            englishName = string.Empty;
            return this.Scout != null && this.Scout.TryGetName(artKey, out englishName);
        }

        /// <summary>
        ///     Item pricing order: (1) unique + render art, art only (layered); (2) art + rarity variant (layered);
        ///     (3) the bare art in poe.ninja only; (4) poe2scout metadata path to a name key, looked up by name
        ///     (layered); (5) the bare art in poe2scout.
        /// </summary>
        internal bool TryGetItem(string metadataPath, string art, Rarity rarity, string? renderArt, out ItemPrice price)
        {
            price = default;
            if (rarity == Rarity.Unique && !string.IsNullOrEmpty(renderArt))
            {
                return this.TryGetByArt(renderArt, out price);
            }

            if (art.Length == 0 && metadataPath.Length == 0)
            {
                return false;
            }

            var variantKey = art + ProviderData.RarityVariant(rarity);
            if (art.Length > 0 && this.TryGetByArt(variantKey, out var found))
            {
                price = new ItemPrice(this.Label(variantKey, art), found.Exalted);
                return true;
            }

            // The bare art is tried in poe.ninja before poe2scout's metadata link, in poe2scout after it.
            if (art.Length > 0 && this.Ninja != null && this.Ninja.TryGetByArt(art, out found))
            {
                price = new ItemPrice(this.Label(variantKey, art), found.Exalted);
                return true;
            }

            var meta = ProviderData.Normalize(metadataPath);
            if (this.Scout != null && meta.Length > 0 && this.Scout.ByMeta.TryGetValue(meta, out var nameKey)
                && this.TryGetByName(nameKey, out found))
            {
                price = new ItemPrice(this.Label(art, art), found.Exalted);
                return true;
            }

            if (art.Length > 0 && this.Scout != null && this.Scout.TryGetByArt(art, out found))
            {
                price = new ItemPrice(this.Label(variantKey, art), found.Exalted);
                return true;
            }

            return false;
        }

        // Name precedence: variant key name, art name, art id.
        private string Label(string variantKey, string art)
        {
            if (this.TryGetName(variantKey, out var nm) || this.TryGetName(art, out nm))
            {
                return nm;
            }

            return art;
        }

        private static double ChaosRate(ProviderData? data)
        {
            if (data == null)
            {
                return 0;
            }

            if (data.ChaosToExalted > 0)
            {
                return data.ChaosToExalted;
            }

            return data.ByName.TryGetValue("chaosorb", out var c) && c > 0 ? c : 0;
        }
    }
}
