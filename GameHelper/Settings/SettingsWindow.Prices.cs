// <copyright file="SettingsWindow.Prices.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Settings
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using GameHelper.Prices;
    using GameHelper.Ui;
    using GameHelper.Utils;
    using ImGuiNET;
    using L = GameHelper.Localization.OverlayLocalization;

    /// <summary>
    ///     The "Prices" settings page: global league, display unit, refresh interval, price sources and status.
    /// </summary>
    internal static partial class SettingsWindow
    {
        private const string PricesPageId = "core:prices";

        private static bool priceCustomInit;
        private static bool priceCustomChecked;
        private static string priceCustomText = string.Empty;
        private static string priceTestInput = string.Empty;

        private static void DrawPricesPage()
        {
            var prices = Core.Prices;
            prices.Activate("Prices settings page");

            ImGuiTheme.SectionHeader(
                L.T("settings.prices.title", "Prices"),
                L.T(
                    "settings.prices.subtitle",
                    "Prices from poe.ninja (+ poe2scout for items it does not list), shared by all plugins. One league and one display unit for the whole GameHelper."));

            DrawPriceLeagueSection(prices);
            DrawPriceDisplaySection(prices);
            DrawPriceStatusSection(prices);
            DrawPriceTestLookup(prices);
        }

        private static string PriceLeagueDisplayName(IReadOnlyList<PriceLeague> leagues, string name)
        {
            var found = leagues.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
            return found == null || string.IsNullOrWhiteSpace(found.DisplayName) ? name : found.DisplayName;
        }

        private static void DrawPriceLeagueSection(PriceService prices)
        {
            var s = Core.GHSettings;
            if (!priceCustomInit)
            {
                priceCustomInit = true;
                priceCustomChecked = s.PriceUseCustomLeague;
                priceCustomText = s.PriceUseCustomLeague ? s.PriceLeague : string.Empty;
            }

            var leagues = prices.Leagues;
            var autoLabel = L.T("settings.prices.league_auto", "Auto (poe.ninja default)");
            var current = (s.PriceLeague ?? string.Empty).Trim();
            var preview = current.Length == 0 ? autoLabel : PriceLeagueDisplayName(leagues, current);
            if (ImGui.BeginCombo(L.Label("settings.prices.league", "League", "PriceLeague"), preview))
            {
                var autoSelected = !s.PriceLeaguePinned && !s.PriceUseCustomLeague;
                if (ImGui.Selectable($"{autoLabel}##priceLeagueAuto", autoSelected))
                {
                    prices.SelectAuto();
                    priceCustomChecked = false;
                }

                var userPicked = s.PriceLeaguePinned && !s.PriceUseCustomLeague;
                if (userPicked && current.Length > 0
                    && !leagues.Any(l => string.Equals(l.Name, current, StringComparison.OrdinalIgnoreCase)))
                {
                    // Saved league the list does not offer (anymore): keep it visible.
                    ImGui.Selectable($"{current}##priceLeagueSaved", true);
                }

                foreach (var hardcore in new[] { false, true })
                {
                    ImGui.Separator();
                    ImGui.TextDisabled(hardcore
                        ? L.T("settings.prices.group_hardcore", "Hardcore")
                        : L.T("settings.prices.group_softcore", "Softcore"));
                    foreach (var league in leagues.Where(l => l.Hardcore == hardcore))
                    {
                        var selected = userPicked && string.Equals(league.Name, current, StringComparison.OrdinalIgnoreCase);
                        var label = string.IsNullOrWhiteSpace(league.DisplayName) ? league.Name : league.DisplayName;
                        if (ImGui.Selectable($"{label}##priceLeague_{league.Name}", selected))
                        {
                            prices.SetLeague(league.Name, false);
                            priceCustomChecked = false;
                        }
                    }
                }

                ImGui.EndCombo();
            }

            ImGuiHelper.ToolTip(L.T(
                "settings.prices.league_tooltip",
                "Auto follows poe.ninja's current default league and switches when it changes. Picking a league pins it."));

            if (ImGui.Checkbox(L.Label("settings.prices.custom_league", "Custom league", "PriceCustomLeague"), ref priceCustomChecked)
                && !priceCustomChecked
                && s.PriceUseCustomLeague)
            {
                prices.SelectAuto();
            }

            ImGuiHelper.ToolTip(L.T(
                "settings.prices.custom_league_tooltip",
                "For a new league poe.ninja does not list yet. Type the exact league name and press Enter or Apply."));

            if (priceCustomChecked)
            {
                ImGui.Indent();
                var enter = ImGui.InputText(
                    L.Label("settings.prices.custom_league_name", "League name", "PriceCustomLeagueName"),
                    ref priceCustomText,
                    100,
                    ImGuiInputTextFlags.EnterReturnsTrue);
                var empty = string.IsNullOrWhiteSpace(priceCustomText);
                ImGui.SameLine();
                ImGui.BeginDisabled(empty);
                var apply = PluginButton(L.Label("settings.prices.apply", "Apply", "PriceCustomLeagueApply"));
                ImGui.EndDisabled();
                if ((enter || apply) && !empty)
                {
                    prices.SetLeague(priceCustomText, true);
                    priceCustomText = priceCustomText.Trim();
                }

                ImGui.Unindent();
            }

            var note = prices.LeagueNote;
            if (note.Length > 0)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, UpdateAvailableColor);
                ImGui.TextUnformatted(note);
                ImGui.PopStyleColor();
            }

            if (PluginButton(L.Label("settings.prices.refresh_leagues", "Refresh league list", "PriceRefreshLeagues")))
            {
                prices.RequestLeagueListRefresh();
            }

            ImGui.SameLine();
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiTheme.TextMuted);
            ImGui.TextUnformatted(PriceLeagueListStatus(prices));
            ImGui.PopStyleColor();
            ImGui.Spacing();
        }

        private static string PriceLeagueListStatus(PriceService prices)
        {
            if (prices.LeagueListLoading)
            {
                return L.T("settings.prices.leagues_loading", "League list: loading...");
            }

            var state = prices.LeagueListState;
            var count = state.Leagues.Count;
            if (!state.IsLoaded)
            {
                return L.T("settings.prices.leagues_builtin", "League list: offline, built-in list");
            }

            return state.LastError.Length > 0
                ? L.F("settings.prices.leagues_cached", "League list: offline, cached list ({0} leagues)", count)
                : L.F("settings.prices.leagues_ok", "League list: {0} leagues", count);
        }

        private static string PriceUnitName(PriceUnit unit) => unit switch
        {
            PriceUnit.Divine => L.T("settings.prices.unit_divine", "Divine Orb"),
            PriceUnit.Chaos => L.T("settings.prices.unit_chaos", "Chaos Orb"),
            _ => L.T("settings.prices.unit_exalted", "Exalted Orb"),
        };

        private static void DrawPriceDisplaySection(PriceService prices)
        {
            var s = Core.GHSettings;
            if (ImGui.BeginCombo(L.Label("settings.prices.unit", "Display unit", "PriceDisplayUnit"), PriceUnitName(s.PriceDisplayUnit)))
            {
                foreach (var unit in new[] { PriceUnit.Exalted, PriceUnit.Divine, PriceUnit.Chaos })
                {
                    if (ImGui.Selectable(PriceUnitName(unit), s.PriceDisplayUnit == unit))
                    {
                        s.PriceDisplayUnit = unit;
                    }
                }

                ImGui.EndCombo();
            }

            ImGuiHelper.ToolTip(L.T(
                "settings.prices.unit_tooltip",
                "Unit used by plugins to show prices. Falls back to Exalted while the rate is unknown."));

            if (ImGui.SliderInt(
                    L.Label("settings.prices.refresh_minutes", "Refresh interval (minutes)", "PriceRefreshMinutes"),
                    ref s.PriceRefreshMinutes,
                    5,
                    240,
                    "%d",
                    ImGuiSliderFlags.AlwaysClamp))
            {
                prices.Nudge();
            }

            var useScout = s.PriceUseScout;
            if (ImGui.Checkbox(L.Label("settings.prices.use_scout", "Use poe2scout", "PriceUseScout"), ref useScout))
            {
                prices.SetUseScout(useScout);
            }

            ImGuiHelper.ToolTip(L.T("settings.prices.use_scout_tooltip", "Fills items poe.ninja does not list."));

            ImGui.Spacing();
        }

        private static string PriceStatusText(PriceStatus status) => status switch
        {
            PriceStatus.Loading => L.T("settings.prices.status_loading", "Loading"),
            PriceStatus.Ready => L.T("settings.prices.status_ready", "Ready"),
            PriceStatus.Error => L.T("settings.prices.status_error", "Error"),
            _ => L.T("settings.prices.status_idle", "Idle"),
        };

        // One line per provider: state, rows, age and its own last error.
        private static void DrawPriceProviderLine(PriceService prices, bool scout)
        {
            var info = prices.GetProviderInfo(scout);
            if (!info.Enabled)
            {
                return;
            }

            string state;
            var color = ImGuiTheme.Accent;
            if (info.Outcome == ProviderOutcome.NotAvailable)
            {
                state = L.T("settings.prices.prov_unavailable", "league not on poe2scout");
                color = ImGuiTheme.TextMuted;
            }
            else if (info.Loading)
            {
                state = info.HasData
                    ? L.T("settings.prices.prov_refreshing", "ready (refreshing...)")
                    : L.T("settings.prices.prov_loading", "loading");
            }
            else if (info.Outcome == ProviderOutcome.Deferred)
            {
                state = L.T("settings.prices.prov_deferred", "waiting (rate limit back-off)");
                color = ImGuiTheme.TextMuted;
            }
            else if (info.Outcome is ProviderOutcome.ZeroRows or ProviderOutcome.BackOff or ProviderOutcome.Failed)
            {
                state = L.T("settings.prices.prov_error", "error");
                color = ImGuiTheme.Danger;
            }
            else if (info.HasData)
            {
                state = L.T("settings.prices.prov_ready", "ready");
                color = ImGuiTheme.Success;
            }
            else
            {
                state = L.T("settings.prices.prov_idle", "idle");
                color = ImGuiTheme.TextMuted;
            }

            var name = scout
                ? L.T("settings.prices.provider_scout", "poe2scout")
                : L.T("settings.prices.provider_ninja", "poe.ninja");
            ImGui.TextUnformatted(name + ":");
            ImGui.SameLine();
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            ImGui.TextUnformatted(state);
            ImGui.PopStyleColor();
            if (info.HasData)
            {
                ImGui.SameLine();
                ImGui.PushStyleColor(ImGuiCol.Text, ImGuiTheme.TextMuted);
                ImGui.TextUnformatted(L.F(
                    "settings.prices.prov_detail",
                    "- {0} items, updated {1} min ago",
                    info.Rows,
                    Math.Max(0, (int)(DateTime.UtcNow - info.UpdatedUtc).TotalMinutes)));
                ImGui.PopStyleColor();
            }

            if (info.Error.Length > 0 && info.Outcome != ProviderOutcome.NotAvailable)
            {
                ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X);
                ImGui.PushStyleColor(ImGuiCol.Text, ImGuiTheme.Danger * new System.Numerics.Vector4(1f, 1f, 1f, 0.85f));
                ImGui.TextUnformatted(info.Error);
                ImGui.PopStyleColor();
                ImGui.PopTextWrapPos();
            }
        }

        private static void DrawPriceStatusSection(PriceService prices)
        {
            ImGuiTheme.SectionHeader(L.T("settings.prices.status_title", "Status"));
            var status = prices.Status;
            ImGui.TextUnformatted(L.T("settings.prices.state", "State:"));
            ImGui.SameLine();
            ImGui.PushStyleColor(
                ImGuiCol.Text,
                status == PriceStatus.Error ? ImGuiTheme.Danger : status == PriceStatus.Ready ? ImGuiTheme.Success : ImGuiTheme.Accent);
            ImGui.TextUnformatted(status == PriceStatus.Ready && prices.Refreshing
                ? L.T("settings.prices.status_refreshing", "Ready (refreshing...)")
                : PriceStatusText(status));
            ImGui.PopStyleColor();

            DrawPriceProviderLine(prices, false);
            DrawPriceProviderLine(prices, true);

            ImGui.TextUnformatted(L.F("settings.prices.items", "Priced items: {0}", prices.Count));
            var updated = prices.UpdatedUtc;
            ImGui.TextUnformatted(updated == DateTime.MinValue
                ? L.T("settings.prices.never_updated", "Updated: never")
                : L.F("settings.prices.updated_ago", "Updated {0} min ago", Math.Max(0, (int)(DateTime.UtcNow - updated).TotalMinutes)));
            ImGui.TextUnformatted(L.F("settings.prices.rate_divine", "1 Divine = {0} Exalted", prices.DivineToExalted.ToString("0.##")));
            ImGui.TextUnformatted(L.F("settings.prices.rate_chaos", "1 Chaos = {0} Exalted", prices.ChaosToExalted.ToString("0.##")));

            if (PluginButton(L.Label("settings.prices.refresh_now", "Refresh now", "PriceRefreshNow")))
            {
                prices.RequestRefresh();
            }

            ImGui.SameLine();
            if (PluginButton(L.Label("settings.prices.clear_cache", "Clear cache", "PriceClearCache")))
            {
                prices.ClearCache();
            }

            ImGui.Spacing();
        }

        private static void DrawPriceTestLookup(PriceService prices)
        {
            if (!ImGui.CollapsingHeader(L.Title("settings.prices.test", "Test lookup", "PriceTestLookup")))
            {
                return;
            }

            ImGui.InputText(
                L.Label("settings.prices.test_input", "Name, art key or metadata path", "PriceTestInput"),
                ref priceTestInput,
                300);
            var input = priceTestInput.Trim();
            if (input.Length == 0)
            {
                return;
            }

            if (prices.TryGetByName(input, out var price) || prices.TryGetByArt(input, out price)
                || prices.TryGetItem(input, GameHelper.RemoteEnums.Rarity.Normal, null, out price))
            {
                ImGui.TextUnformatted($"{price.Name}: {prices.Format(price.Exalted)}  ({price.Exalted:0.####} ex)");
                if (prices.IsScoutOnly(input))
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled(L.T("settings.prices.test_scout_hint", "(poe2scout)"));
                }
            }
            else
            {
                ImGui.TextDisabled(L.T("settings.prices.test_not_found", "Not found"));
            }
        }
    }
}
