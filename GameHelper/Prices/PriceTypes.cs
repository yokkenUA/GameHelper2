// <copyright file="PriceTypes.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Prices
{
    /// <summary>
    ///     Currency the prices are shown in (global setting, see <see cref="PriceService.DisplayUnit"/>).
    ///     The order differs from other plugins' own currency enums: map by name, not by number.
    /// </summary>
    public enum PriceUnit
    {
        /// <summary>Exalted Orb.</summary>
        Exalted = 0,

        /// <summary>Divine Orb.</summary>
        Divine = 1,

        /// <summary>Chaos Orb.</summary>
        Chaos = 2,
    }

    /// <summary>
    ///     State of the price download.
    /// </summary>
    public enum PriceStatus
    {
        /// <summary>Nothing requested yet.</summary>
        Idle = 0,

        /// <summary>A cache load or download is running (or about to start).</summary>
        Loading = 1,

        /// <summary>A snapshot is available and the last attempt succeeded.</summary>
        Ready = 2,

        /// <summary>The last attempt failed; the previous snapshot of the same league (if any) is kept.</summary>
        Error = 3,
    }

    /// <summary>
    ///     One poe.ninja economy league (an element of the index-state <c>economyLeagues</c> array).
    ///     <paramref name="Name"/> is the only value that may be sent as <c>?league=</c>.
    /// </summary>
    /// <param name="Name">API league name.</param>
    /// <param name="DisplayName">Name to show in the UI.</param>
    /// <param name="Hardcore">True for hardcore leagues.</param>
    /// <param name="Indexed">True for poe.ninja's current default league (not "has prices").</param>
    public sealed record PriceLeague(string Name, string DisplayName, bool Hardcore, bool Indexed);

    /// <summary>
    ///     A resolved price. <paramref name="Exalted"/> is the price of ONE unit in Exalted Orbs (greater than 0).
    /// </summary>
    /// <param name="Name">English display name.</param>
    /// <param name="Exalted">Price of one unit in Exalted Orbs.</param>
    public readonly record struct ItemPrice(string Name, double Exalted);
}
