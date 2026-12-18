// <copyright file="PriceService.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Prices
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using System.Threading.Tasks;
    using Coroutine;
    using GameHelper.CoroutineEvents;
    using GameHelper.RemoteEnums;
    using GameHelper.Utils;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    /// <summary>
    ///     Price service shared by every plugin (<c>Core.Prices</c>): one global league and one global display
    ///     unit, fed by two providers (poe.ninja and poe2scout) with separate caches and schedules. Lookups check
    ///     poe.ninja first, then poe2scout. Nothing is downloaded until a member marks the service active; all
    ///     lookups read an immutable <see cref="PriceView"/> and are safe from any thread. Downloads run on
    ///     background tasks that only post results; the render-thread tick (<see cref="Tick"/>) applies them and
    ///     owns the settings.
    /// </summary>
    public sealed class PriceService
    {
        private const string LeagueFilePath = "configs/price_leagues.json";
        private const string OldCacheFilePath = "configs/price_cache.json";
        private const string MetaArtResourceSuffix = "Data.metaArt.json";

        private static readonly IReadOnlyDictionary<string, string> NoMetaArt = new Dictionary<string, string>();

        private readonly PriceProviderRunner ninja = new(new PoeNinjaProvider());
        private readonly PriceProviderRunner scout = new(new Poe2ScoutProvider());
        private readonly PriceLeagueList leagueList = new(LeagueFilePath);

        private int active;
        private PriceView view = PriceView.Empty;
        private long version;
        private string effectiveLeague;
        private IReadOnlyDictionary<string, string>? metaArt;
        private long forceRequestedTicks;
        private int recheckRequested;
        private int leagueRefreshPending;

        // Render-thread state (tick and UI only).
        private bool wasActive;
        private int seenLeagueVersion = -1;
        private DateTime lastFullCheckUtc = DateTime.MinValue;
        private DateTime leagueNextAttemptUtc = DateTime.MinValue;
        private Task? leagueTask;
        private bool leagueSettled;
        private bool provisional;
        private string leagueNote = string.Empty;
        private string? lastNinjaPart;
        private string? lastScoutPart;
        private string lastErrorText = string.Empty;

        /// <summary>Initializes a new instance of the <see cref="PriceService"/> class (no I/O).</summary>
        internal PriceService()
        {
            this.effectiveLeague = (Core.GHSettings.PriceLeague ?? string.Empty).Trim();
            this.scout.Enabled = Core.GHSettings.PriceUseScout;
        }

        /// <summary>Gets the HTTP client shared by both providers (15 s per request).</summary>
        internal static HttpClient Http { get; } = CreateHttpClient();

        // ---- league / state ----

        /// <summary>Gets the effective league name ("" until known). Does not activate the service.</summary>
        public string League => this.effectiveLeague;

        /// <summary>Gets the known leagues (built-in fallback offline). Does not activate the service.</summary>
        public IReadOnlyList<PriceLeague> Leagues => this.leagueList.State.Leagues;

        /// <summary>
        ///     Gets the state: Ready = any provider has data; Loading = no data and a provider task runs or is about to;
        ///     Error = no data and an enabled provider's last outcome was a failure; Idle otherwise.
        /// </summary>
        public PriceStatus Status
        {
            get
            {
                this.Activate();
                if (this.View.HasData)
                {
                    return PriceStatus.Ready;
                }

                var scoutOn = this.scout.Enabled;
                if (Busy(this.ninja) || (scoutOn && Busy(this.scout)))
                {
                    return PriceStatus.Loading;
                }

                return this.ninja.LastFailed || (scoutOn && this.scout.LastFailed) ? PriceStatus.Error : PriceStatus.Idle;
            }
        }

        /// <summary>Gets the stored time of the current data (poe.ninja's if it has data, else poe2scout's); MinValue if none.</summary>
        public DateTime UpdatedUtc
        {
            get
            {
                this.Activate();
                return this.View.UpdatedUtc;
            }
        }

        /// <summary>
        ///     Gets the failures (and partial-refresh details), each prefixed with its provider id, "" when none.
        ///     "League not on poe2scout" and a deferred refresh are not errors.
        /// </summary>
        public string LastError
        {
            get
            {
                this.Activate();
                var scoutOn = this.scout.Enabled;
                var ninjaErr = ErrorPart(this.ninja);
                var scoutErr = scoutOn ? ErrorPart(this.scout) : null;
                if (ReferenceEquals(ninjaErr, this.lastNinjaPart) && ReferenceEquals(scoutErr, this.lastScoutPart))
                {
                    return this.lastErrorText;
                }

                this.lastNinjaPart = ninjaErr;
                this.lastScoutPart = scoutErr;
                this.lastErrorText = ninjaErr != null && scoutErr != null
                    ? $"{ninjaErr}; {scoutErr}"
                    : ninjaErr ?? scoutErr ?? string.Empty;
                return this.lastErrorText;
            }
        }

        private static bool Busy(PriceProviderRunner r) => r.IsRunning || !r.Results.IsEmpty || r.NeedLoad;

        // "<id>: <error>" for a failed/partial runner; the string is cached per (outcome, error) pair, so the
        // reference is stable until either changes. Null when the runner has nothing to report.
        private static string? ErrorPart(PriceProviderRunner r)
        {
            if (!(r.LastFailed || r.LastOutcome == ProviderOutcome.Partial) || r.LastError.Length == 0)
            {
                return null;
            }

            var source = r.LastError;
            var cache = r.ErrorPartCache;
            if (cache == null || !ReferenceEquals(cache.Item1, source))
            {
                cache = Tuple.Create(source, $"{r.Provider.Id}: {source}");
                r.ErrorPartCache = cache;
            }

            return cache.Item2;
        }

        /// <summary>Gets the number of distinct priced name keys across both providers.</summary>
        public int Count
        {
            get
            {
                this.Activate();
                return this.View.Count;
            }
        }

        /// <summary>Gets a counter that increases on every data swap (plugins rebuild derived data on change).</summary>
        public long Version
        {
            get
            {
                this.Activate();
                return Interlocked.Read(ref this.version);
            }
        }

        /// <summary>Gets a value indicating whether lookups work (any provider has data), whatever the status says.</summary>
        public bool HasData
        {
            get
            {
                this.Activate();
                return this.View.HasData;
            }
        }

        // ---- rates ----

        /// <summary>Gets the price of one Divine Orb in Exalted Orbs (0 until loaded).</summary>
        public double DivineToExalted
        {
            get
            {
                this.Activate();
                return this.View.DivineToExalted;
            }
        }

        /// <summary>Gets the price of one Chaos Orb in Exalted Orbs (0 until loaded).</summary>
        public double ChaosToExalted
        {
            get
            {
                this.Activate();
                return this.View.ChaosToExalted;
            }
        }

        // ---- display ----

        /// <summary>Gets the global display unit. Does not activate the service.</summary>
        public PriceUnit DisplayUnit => Core.GHSettings.PriceDisplayUnit;

        /// <summary>Gets the suffix ("ex", "div", "c") of the unit <see cref="ToDisplay"/> actually used.</summary>
        public string UnitSuffix
        {
            get
            {
                this.Activate();
                return this.Convert(this.View, 1.0).Suffix;
            }
        }

        private PriceView View => Volatile.Read(ref this.view);

        // ---- lookups ----

        /// <summary>Looks a price up by English item name (poe.ninja first, then poe2scout).</summary>
        /// <param name="englishName">English display name.</param>
        /// <param name="price">The price when found.</param>
        /// <returns>True when known and loaded.</returns>
        public bool TryGetByName(string englishName, out ItemPrice price)
        {
            this.Activate();
            return this.View.TryGetByName(englishName, out price);
        }

        /// <summary>Looks a price up by art key (callers may pass art + level or art + variant).</summary>
        /// <param name="artKey">Art key.</param>
        /// <param name="price">The price when found.</param>
        /// <returns>True when known and loaded.</returns>
        public bool TryGetByArt(string artKey, out ItemPrice price)
        {
            this.Activate();
            return this.View.TryGetByArt(artKey, out price);
        }

        /// <summary>Prices a game item by its metadata path (and rarity / rendered art for uniques).</summary>
        /// <param name="metadataPath">Item metadata path.</param>
        /// <param name="rarity">Item rarity.</param>
        /// <param name="renderArt">Rendered art id (uniques) or null.</param>
        /// <param name="price">The price when found.</param>
        /// <returns>True when known and loaded.</returns>
        public bool TryGetItem(string metadataPath, Rarity rarity, string? renderArt, out ItemPrice price)
        {
            this.Activate();
            return this.LookupItem(this.View, metadataPath, rarity, renderArt, out price);
        }

        /// <summary>Gets the English label for an art key, even when the key is unpriced.</summary>
        /// <param name="artKey">Art key.</param>
        /// <param name="englishName">The label when known.</param>
        /// <returns>True when known.</returns>
        public bool TryGetName(string artKey, out string englishName)
        {
            this.Activate();
            return this.View.TryGetName(artKey, out englishName);
        }

        /// <summary>Gets how many Exalted Orbs one unit of <paramref name="unit"/> is worth (1 for Exalted, 0 when unknown).</summary>
        /// <param name="unit">The unit.</param>
        /// <returns>Exalted per one unit.</returns>
        public double GetExaltedRate(PriceUnit unit)
        {
            this.Activate();
            return Rate(this.View, unit);
        }

        /// <summary>Converts Exalted Orbs to the display unit; falls back to Exalted while its rate is unknown.</summary>
        /// <param name="exalted">Value in Exalted Orbs.</param>
        /// <returns>Value in the display unit.</returns>
        public double ToDisplay(double exalted)
        {
            this.Activate();
            return this.Convert(this.View, exalted).Value;
        }

        /// <summary>Formats an Exalted value in the display unit: number, space, suffix.</summary>
        /// <param name="exalted">Value in Exalted Orbs.</param>
        /// <returns>For example "1.5 div".</returns>
        public string Format(double exalted)
        {
            this.Activate();
            var (value, suffix) = this.Convert(this.View, exalted);
            return FormatAmount(value) + " " + suffix;
        }

        /// <summary>Forces a download now on every enabled provider (respects their back-off).</summary>
        public void RequestRefresh()
        {
            this.Activate();
            Interlocked.Exchange(ref this.forceRequestedTicks, DateTime.UtcNow.Ticks);
        }

        // ---- internal (render thread / UI) ----

        /// <summary>Gets the league list state (source, age, last error).</summary>
        internal PriceLeagueListState LeagueListState => this.leagueList.State;

        /// <summary>Gets a value indicating whether a refresh runs while the old data stays usable.</summary>
        internal bool Refreshing => this.View.HasData && this.EnabledRunners().Any(r => r.IsRunning);

        /// <summary>Gets a value indicating whether a league list fetch is running.</summary>
        internal bool LeagueListLoading => this.leagueTask is { IsCompleted: false };

        /// <summary>Gets the one-line note about the last automatic league switch ("" when none).</summary>
        internal string LeagueNote => this.leagueNote;

        /// <summary>Gets what the settings page shows for one provider.</summary>
        /// <param name="useScout">True for poe2scout, false for poe.ninja.</param>
        /// <returns>The provider's state.</returns>
        internal ProviderInfo GetProviderInfo(bool useScout)
        {
            var r = useScout ? this.scout : this.ninja;
            var data = r.Data;
            return new ProviderInfo(
                r.Provider.Id,
                r.Enabled,
                r.Enabled && (r.IsRunning || !r.Results.IsEmpty || r.NeedLoad),
                data != null,
                data?.ByName.Count ?? 0,
                data?.UpdatedUtc ?? DateTime.MinValue,
                r.LastOutcome,
                r.LastError);
        }

        /// <summary>Gets a value indicating whether a lookup input is found only through poe2scout (diagnostics).</summary>
        /// <param name="input">Name, art key or metadata path, as the test lookup tries them.</param>
        /// <returns>True when poe.ninja alone has no answer.</returns>
        internal bool IsScoutOnly(string input)
        {
            var v = this.View;
            if (v.Scout == null)
            {
                return false;
            }

            var n = v.WithoutScout();
            return !n.TryGetByName(input, out _) && !n.TryGetByArt(input, out _)
                && !this.LookupItem(n, input, Rarity.Normal, null, out _);
        }

        /// <summary>Marks the service active (the settings page does this when opened).</summary>
        /// <param name="reason">What activated it, for the log.</param>
        internal void Activate([CallerMemberName] string reason = "")
        {
            if (Volatile.Read(ref this.active) == 0 && Interlocked.CompareExchange(ref this.active, 1, 0) == 0)
            {
                Log.Info($"Activated by {reason}", "Prices");
            }
        }

        /// <summary>Asks for the league list to be fetched again at the next tick.</summary>
        internal void RequestLeagueListRefresh()
        {
            Interlocked.Exchange(ref this.leagueRefreshPending, 1);
            Interlocked.Exchange(ref this.recheckRequested, 1);
        }

        /// <summary>Asks the tick to re-evaluate its schedule (after a setting such as the interval changed).</summary>
        internal void Nudge() => Interlocked.Exchange(ref this.recheckRequested, 1);

        /// <summary>
        ///     Switches poe2scout on or off (the tick applies it). Render thread only.
        /// </summary>
        /// <param name="on">True to use poe2scout.</param>
        internal void SetUseScout(bool on)
        {
            Core.GHSettings.PriceUseScout = on;
            CoroutineHandler.RaiseEvent(GameHelperEvents.TimeToSaveAllSettings);
            this.Nudge();
        }

        /// <summary>
        ///     Picks a league (user choice). Render thread only.
        /// </summary>
        /// <param name="name">League name, trimmed here.</param>
        /// <param name="custom">True for a hand-typed league.</param>
        internal void SetLeague(string name, bool custom)
        {
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                return;
            }

            var s = Core.GHSettings;
            s.PriceLeague = name;
            s.PriceUseCustomLeague = custom;
            s.PriceLeaguePinned = true;
            this.leagueNote = string.Empty;
            this.provisional = false;
            CoroutineHandler.RaiseEvent(GameHelperEvents.TimeToSaveAllSettings);
            var changed = !string.Equals(this.effectiveLeague, name, StringComparison.OrdinalIgnoreCase);
            this.effectiveLeague = name;
            if (changed)
            {
                Log.Info($"League set to {name}{(custom ? " (custom)" : string.Empty)}", "Prices");
                this.BeginNewGeneration(false);
            }
        }

        /// <summary>
        ///     Goes back to the automatic league choice. Render thread only.
        /// </summary>
        internal void SelectAuto()
        {
            var s = Core.GHSettings;
            s.PriceLeague = string.Empty;
            s.PriceLeaguePinned = false;
            s.PriceUseCustomLeague = false;
            this.leagueNote = string.Empty;
            this.provisional = false;
            CoroutineHandler.RaiseEvent(GameHelperEvents.TimeToSaveAllSettings);
            this.effectiveLeague = string.Empty;
            this.BeginNewGeneration(false);
        }

        /// <summary>
        ///     Deletes both disk caches and the in-memory data, then downloads again. Render thread only.
        /// </summary>
        internal void ClearCache()
        {
            this.Activate();
            Log.Info("Cache cleared", "Prices");
            this.BeginNewGeneration(true);
        }

        /// <summary>Cancels running tasks without waiting. Called from Core.Dispose.</summary>
        internal void Shutdown()
        {
            Cancel(this.ninja);
            Cancel(this.scout);
        }

        /// <summary>
        ///     Render-thread tick (about every 0.5 s). Cheap checks only; the heavy part runs on activation,
        ///     a generation change, a posted result, a finished task, or once a minute.
        /// </summary>
        internal void Tick()
        {
            if (Volatile.Read(ref this.active) == 0)
            {
                return;
            }

            var now = DateTime.UtcNow;
            var heavy = !this.wasActive
                || this.seenLeagueVersion != this.leagueList.StateVersion
                || !this.ninja.Results.IsEmpty
                || !this.scout.Results.IsEmpty
                || Interlocked.Read(ref this.forceRequestedTicks) != 0
                || Volatile.Read(ref this.recheckRequested) != 0
                || (this.ninja.Running != null && this.ninja.Running.IsCompleted)
                || (this.scout.Running != null && this.scout.Running.IsCompleted)
                || (this.leagueTask != null && this.leagueTask.IsCompleted)
                || (now - this.lastFullCheckUtc) >= TimeSpan.FromSeconds(60);
            if (!heavy)
            {
                return;
            }

            if (!this.wasActive)
            {
                this.wasActive = true;
                DeleteOldCache();
            }

            this.FullCheck(now);
        }

        /// <summary>Atomically writes a file (unique temp file, then replace).</summary>
        /// <param name="path">Target path.</param>
        /// <param name="content">Text to write.</param>
        internal static void WriteAtomic(string path, string content)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmp, content);
                File.Move(tmp, path, true);
            }
            catch
            {
                try
                {
                    File.Delete(tmp);
                }
                catch (IOException)
                {
                }

                throw;
            }
        }

        private static int RefreshMinutes => Math.Clamp(Core.GHSettings.PriceRefreshMinutes, 5, 240);

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var asmVersion = typeof(PriceService).Assembly.GetName().Version?.ToString() ?? "0";
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"GameHelper/{asmVersion} (+https://github.com/yokkenUA/GameHelper2)");
            return client;
        }

        private static void Cancel(PriceProviderRunner runner)
        {
            try
            {
                runner.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // The pre-provider single cache file is not migrated.
        private static void DeleteOldCache()
        {
            try
            {
                if (File.Exists(OldCacheFilePath))
                {
                    File.Delete(OldCacheFilePath);
                    Log.Info($"Deleted the old cache file {OldCacheFilePath}", "Prices");
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"Deleting {OldCacheFilePath} failed: {ex.Message}", "Prices");
            }
        }

        private IEnumerable<PriceProviderRunner> EnabledRunners()
        {
            yield return this.ninja;
            if (this.scout.Enabled)
            {
                yield return this.scout;
            }
        }

        // Unique + render art: art only. Otherwise see PriceView.TryGetItem.
        private bool LookupItem(PriceView v, string metadataPath, Rarity rarity, string? renderArt, out ItemPrice price)
        {
            price = default;
            var hasPath = !string.IsNullOrWhiteSpace(metadataPath);
            var uniqueArt = rarity == Rarity.Unique && !string.IsNullOrEmpty(renderArt);
            if (!hasPath && !uniqueArt)
            {
                return false;
            }

            return v.TryGetItem(hasPath ? metadataPath : string.Empty, hasPath ? this.PriceKey(metadataPath) : string.Empty, rarity, renderArt, out price);
        }

        // ---- tick internals ----

        private void FullCheck(DateTime now)
        {
            this.lastFullCheckUtc = now;
            this.seenLeagueVersion = this.leagueList.StateVersion;
            Interlocked.Exchange(ref this.recheckRequested, 0);

            // poe2scout switched on or off (settings page or loaded settings).
            if (Core.GHSettings.PriceUseScout != this.scout.Enabled)
            {
                this.scout.Enabled = Core.GHSettings.PriceUseScout;
                Log.Info($"scout: {(this.scout.Enabled ? "enabled" : "disabled")}", "Prices");
                var hadData = this.scout.Data != null;
                this.ResetRunner(this.scout, false);
                if (hadData)
                {
                    this.SwapView();
                }
            }

            foreach (var r in new[] { this.ninja, this.scout })
            {
                if (r.Running != null && r.Running.IsCompleted)
                {
                    if (r.Running.IsFaulted)
                    {
                        Log.Error($"{r.Provider.Id}: price task faulted.", r.Running.Exception?.GetBaseException(), "Prices");
                    }

                    r.Running = null;
                }
            }

            if (this.leagueTask != null && this.leagueTask.IsCompleted)
            {
                this.leagueTask = null;
                var st = this.leagueList.State;
                var fresh = st.FetchedUtc != DateTime.MinValue
                    && st.LastError.Length == 0
                    && now - st.FetchedUtc < TimeSpan.FromHours(12);
                this.leagueNextAttemptUtc = Volatile.Read(ref this.leagueRefreshPending) != 0
                    ? DateTime.MinValue
                    : fresh ? st.FetchedUtc.AddHours(12) : now.AddMinutes(5);
                this.leagueSettled = true;
            }

            var changed = false;
            foreach (var r in new[] { this.ninja, this.scout })
            {
                while (r.Results.TryDequeue(out var posted))
                {
                    changed |= this.Apply(r, posted, now);
                }
            }

            if (changed)
            {
                this.SwapView();
            }

            var requestTicks = Interlocked.Exchange(ref this.forceRequestedTicks, 0);
            if (requestTicks != 0)
            {
                foreach (var r in this.EnabledRunners())
                {
                    // A running task that started at/after the request already covers it.
                    var covered = r.Running != null && r.RunningStartTicks >= requestTicks;
                    if (!covered)
                    {
                        r.Failures = 0;
                        r.ForceNow = true;
                    }
                }
            }

            if (this.leagueTask == null
                && (Volatile.Read(ref this.leagueRefreshPending) != 0 || now >= this.leagueNextAttemptUtc))
            {
                Interlocked.Exchange(ref this.leagueRefreshPending, 0);
                this.leagueTask = Task.Run(() => this.leagueList.RefreshAsync(Http, CancellationToken.None));
                this.leagueNextAttemptUtc = DateTime.MaxValue;
            }

            this.EvaluateLeague();

            if (this.effectiveLeague.Length == 0)
            {
                return;
            }

            foreach (var r in this.EnabledRunners())
            {
                if (r.Running != null)
                {
                    continue;
                }

                if (r.NeedLoad)
                {
                    r.NeedLoad = false;
                    this.StartTask(r, true, r.ForceNow);
                }
                else if (now >= this.ComputeNextAttempt(r, now))
                {
                    this.StartTask(r, false, true);
                }
            }
        }

        // Returns true when the data changed.
        private bool Apply(PriceProviderRunner r, PostedResult posted, DateTime now)
        {
            if (posted.Generation != Volatile.Read(ref r.Generation))
            {
                return false;
            }

            var res = posted.Result;
            var changed = false;
            if (res.Data != null)
            {
                r.Data = res.Data;
                changed = true;
            }

            switch (res.Outcome)
            {
                case ProviderOutcome.Success:
                case ProviderOutcome.Partial:
                    if (!res.FromCache)
                    {
                        r.Failures = 0;
                    }

                    r.LastOutcome = res.Outcome;
                    r.LastError = res.Error;
                    break;
                case ProviderOutcome.ZeroRows:
                case ProviderOutcome.BackOff:
                case ProviderOutcome.Failed:
                    r.Failures++;
                    r.LastFailureUtc = now;
                    r.LastOutcome = res.Outcome;
                    r.LastError = res.Error;
                    break;
                case ProviderOutcome.NotAvailable:
                    // Neither a failure nor an error; look again when the provider's league list is due.
                    r.LastOutcome = res.Outcome;
                    r.LastError = res.Error;
                    r.NotAvailableUntil = now.AddHours(12);
                    break;
                default:
                    // Deferred: waiting for the provider's back-off.
                    r.LastOutcome = res.Outcome;
                    r.LastError = string.Empty;
                    break;
            }

            return changed;
        }

        private DateTime ComputeNextAttempt(PriceProviderRunner r, DateTime now)
        {
            var refresh = RefreshMinutes;
            DateTime next;
            if (r.ForceNow)
            {
                next = now;
            }
            else if (r.LastOutcome == ProviderOutcome.NotAvailable)
            {
                next = r.NotAvailableUntil;
            }
            else if (r.Failures > 0)
            {
                var wait = Math.Min(refresh, 5.0 * Math.Pow(2, Math.Min(r.Failures - 1, 10)));
                next = r.LastFailureUtc.AddMinutes(wait);
            }
            else if (r.Data != null)
            {
                next = r.Data.UpdatedUtc.AddMinutes(refresh);
            }
            else
            {
                next = now;
            }

            var retry = r.Provider.RetryAt.UtcDateTime;
            return next < retry ? retry : next;
        }

        private void StartTask(PriceProviderRunner r, bool cacheFirst, bool forceDownload)
        {
            var gen = Volatile.Read(ref r.Generation);
            var league = this.effectiveLeague;
            var token = r.Cts.Token;
            var refreshMinutes = forceDownload ? 0 : RefreshMinutes;
            r.ForceNow = false;
            r.RunningStartTicks = DateTime.UtcNow.Ticks;
            Log.Info($"{r.Provider.Id}: refresh start: league \"{league}\", generation {gen}{(cacheFirst ? ", cache first" : string.Empty)}", "Prices");
            r.Running = Task.Run(() => this.RunAsync(r, gen, league, cacheFirst, refreshMinutes, token));
        }

        // Applies the league decision table. A pick made from the built-in list is provisional: it is used
        // in memory only and persisted once a real list (disk or network) confirms or changes it.
        private void EvaluateLeague()
        {
            var s = Core.GHSettings;
            var cur = (s.PriceLeague ?? string.Empty).Trim();
            var list = this.leagueList.State;
            string desired;
            var persist = true;
            if (s.PriceUseCustomLeague && cur.Length > 0)
            {
                desired = cur;
            }
            else if (cur.Length == 0)
            {
                if (!this.leagueSettled)
                {
                    return;
                }

                desired = PickDefault(list);
                persist = list.IsLoaded;
            }
            else if (s.PriceLeaguePinned || !list.IsLoaded)
            {
                desired = cur;
            }
            else
            {
                desired = list.Leagues.Any(l => string.Equals(l.Name, cur, StringComparison.OrdinalIgnoreCase))
                    ? cur
                    : PickDefault(list);
            }

            if (!persist)
            {
                this.provisional = true;
            }
            else if (!string.Equals(desired, cur, StringComparison.Ordinal))
            {
                var from = this.provisional ? this.effectiveLeague : cur;
                s.PriceLeague = desired;
                s.PriceLeaguePinned = false;
                s.PriceUseCustomLeague = false;
                CoroutineHandler.RaiseEvent(GameHelperEvents.TimeToSaveAllSettings);
                if (from.Length == 0 || string.Equals(from, desired, StringComparison.OrdinalIgnoreCase))
                {
                    this.leagueNote = Localization.OverlayLocalization.F(
                        "settings.prices.league_auto_set", "League selected automatically: {0}", desired);
                    Log.Info($"League selected automatically: {desired}", "Prices");
                }
                else
                {
                    this.leagueNote = Localization.OverlayLocalization.F(
                        "settings.prices.league_changed", "League changed from {0} to {1}", from, desired);
                    Log.Info($"League changed from {from} to {desired}", "Prices");
                }

                this.provisional = false;
            }

            if (!string.Equals(this.effectiveLeague, desired, StringComparison.OrdinalIgnoreCase))
            {
                this.effectiveLeague = desired;
                this.BeginNewGeneration(false);
            }
        }

        private static string PickDefault(PriceLeagueListState list)
        {
            var leagues = list.Leagues;
            var pick = leagues.FirstOrDefault(l => l.Indexed && !l.Hardcore)
                ?? leagues.FirstOrDefault(l => l.Indexed)
                ?? leagues.FirstOrDefault(l => !l.Hardcore)
                ?? leagues[0];
            return pick.Name;
        }

        // League change and Clear cache: both providers cancel their task, drop their data and reload from scratch
        // (one view swap). Clear also deletes both cache files, whether poe2scout is on or not.
        private void BeginNewGeneration(bool deleteCacheFiles)
        {
            foreach (var r in new[] { this.ninja, this.scout })
            {
                this.ResetRunner(r, deleteCacheFiles);
            }

            if (this.View.HasData)
            {
                this.SwapView();
            }
        }

        // Bumps one provider's generation: cancels its task, forgets its data and failure state, reloads next tick.
        private void ResetRunner(PriceProviderRunner r, bool deleteCacheFile)
        {
            lock (r.CacheLock)
            {
                Interlocked.Increment(ref r.Generation);
                if (deleteCacheFile)
                {
                    r.Provider.ClearMemory();
                    try
                    {
                        File.Delete(r.Provider.CachePath);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"{r.Provider.Id}: deleting the price cache failed: {ex.Message}", "Prices");
                    }
                }
            }

            Cancel(r);
            r.Cts = new CancellationTokenSource();
            r.Data = null;
            r.Failures = 0;
            r.NeedLoad = true;
            r.ForceNow = deleteCacheFile || r.ForceNow;
            r.LastError = string.Empty;
            r.LastOutcome = null;
            r.NotAvailableUntil = DateTime.MinValue;
            Interlocked.Exchange(ref this.recheckRequested, 1);
        }

        // Rebuilds the view from both providers (poe2scout only while enabled); Version +1.
        private void SwapView()
        {
            var next = this.ninja.Data == null && (this.scout.Data == null || !this.scout.Enabled)
                ? PriceView.Empty
                : new PriceView(this.ninja.Data, this.scout.Enabled ? this.scout.Data : null);
            Volatile.Write(ref this.view, next);
            Interlocked.Increment(ref this.version);
        }

        // ---- background task ----

        private async Task RunAsync(PriceProviderRunner r, int gen, string league, bool cacheFirst, int refreshMinutes, CancellationToken token)
        {
            var provider = r.Provider;
            try
            {
                this.EnsureMetaArt();
                if (cacheFirst)
                {
                    var cached = provider.TryReadCache(league, out var futureStamp);
                    if (cached != null)
                    {
                        r.Results.Enqueue(new PostedResult(gen, new ProviderResult(cached, ProviderOutcome.Success, string.Empty, true)));
                        var age = DateTime.UtcNow - cached.UpdatedUtc;
                        if (!futureStamp && age < TimeSpan.FromMinutes(refreshMinutes))
                        {
                            return;
                        }
                    }
                }

                token.ThrowIfCancellationRequested();
                if (DateTime.UtcNow < provider.RetryAt.UtcDateTime)
                {
                    Log.Info($"{provider.Id}: refresh deferred until {provider.RetryAt.LocalDateTime:HH:mm:ss} (back-off)", "Prices");
                    r.Results.Enqueue(new PostedResult(gen, new ProviderResult(null, ProviderOutcome.Deferred, string.Empty, false)));
                    return;
                }

                var result = await provider.FetchAsync(league, token).ConfigureAwait(false);

                // The generation check and the write share the lock Clear cache takes, so a stale task cannot
                // recreate a cache file that was just deleted.
                if (result.Data != null)
                {
                    lock (r.CacheLock)
                    {
                        if (Volatile.Read(ref r.Generation) == gen && !token.IsCancellationRequested)
                        {
                            try
                            {
                                provider.WriteCache(result.Data);
                            }
                            catch (Exception ex)
                            {
                                Log.Warning($"{provider.Id}: writing the price cache failed: {ex.Message}", "Prices");
                            }
                        }
                    }
                }

                r.Results.Enqueue(new PostedResult(gen, result));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // superseded by a newer generation or shutdown
            }
            catch (Exception ex)
            {
                Log.Warning($"{provider.Id}: refresh failed: {ex.Message}", "Prices");
                r.Results.Enqueue(new PostedResult(gen, new ProviderResult(null, ProviderOutcome.Failed, ex.Message, false)));
            }
        }

        // ---- metaArt ----

        private void EnsureMetaArt()
        {
            if (this.metaArt != null)
            {
                return;
            }

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                var name = assembly.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith(MetaArtResourceSuffix, StringComparison.Ordinal));
                using var stream = name == null ? null : assembly.GetManifestResourceStream(name);
                if (stream == null)
                {
                    Log.Warning($"Embedded resource '{MetaArtResourceSuffix}' not found; pricing uses metaId == art.", "Prices");
                }
                else
                {
                    using var reader = new StreamReader(stream);
                    var parsed = JsonConvert.DeserializeObject<Dictionary<string, string>>(reader.ReadToEnd());
                    if (parsed != null)
                    {
                        map = new Dictionary<string, string>(parsed, StringComparer.Ordinal);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"metaArt.json unreadable ({ex.Message}); pricing uses metaId == art.", "Prices");
            }

            this.metaArt = map;
        }

        // Resolves an item's metadata path to the art id poe.ninja prices by: exact last segment in metaArt;
        // else its non-numeric stem there plus the trailing digits (the level of leveled families); else the
        // bare last segment.
        private string PriceKey(string? path)
        {
            var seg = path ?? string.Empty;
            var slash = seg.LastIndexOf('/');
            if (slash >= 0)
            {
                seg = seg.Substring(slash + 1);
            }

            var map = this.metaArt ?? NoMetaArt;
            if (map.TryGetValue(seg, out var art))
            {
                return art;
            }

            var s = seg.Length;
            while (s > 0 && seg[s - 1] >= '0' && seg[s - 1] <= '9')
            {
                s--;
            }

            if (s > 0 && s < seg.Length && map.TryGetValue(seg[..s], out var stemArt))
            {
                return stemArt + seg[s..];
            }

            return seg;
        }

        // ---- display helpers ----

        private static double Rate(PriceView v, PriceUnit unit) => unit switch
        {
            PriceUnit.Divine => v.DivineToExalted,
            PriceUnit.Chaos => v.ChaosToExalted,
            _ => 1.0,
        };

        private (double Value, string Suffix) Convert(PriceView v, double exalted)
        {
            var unit = this.DisplayUnit;
            var rate = Rate(v, unit);
            if (unit == PriceUnit.Exalted || rate <= 0)
            {
                return (exalted, "ex");
            }

            return (exalted / rate, unit == PriceUnit.Divine ? "div" : "c");
        }

        // Rounds by magnitude (sign ignored), strips trailing zeros but keeps one decimal below 100.
        private static string FormatAmount(double value)
        {
            var magnitude = Math.Abs(value);
            if (magnitude >= 100)
            {
                return value.ToString("F0", CultureInfo.CurrentCulture);
            }

            var decimals = magnitude >= 1 ? 1 : magnitude >= 0.1 ? 2 : 3;
            var rounded = Math.Round(value, decimals, MidpointRounding.AwayFromZero);
            if (rounded == 0)
            {
                rounded = 0;
            }

            var num = rounded.ToString("0.###", CultureInfo.CurrentCulture);
            var sep = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
            if (!num.Contains(sep))
            {
                num += sep + "0";
            }

            return num;
        }
    }
}
