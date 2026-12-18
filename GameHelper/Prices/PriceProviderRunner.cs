// <copyright file="PriceProviderRunner.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Prices
{
    using System;
    using System.Collections.Concurrent;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>A task result tagged with the generation it was started for.</summary>
    /// <param name="Generation">Provider generation at task start.</param>
    /// <param name="Result">The result.</param>
    internal sealed record PostedResult(int Generation, ProviderResult Result);

    /// <summary>
    ///     Schedule and state of ONE provider: its generation, cancellation, running task, failure counter and
    ///     last outcome. Everything except <see cref="Results"/> and <see cref="CacheLock"/> is render-thread state.
    /// </summary>
    internal sealed class PriceProviderRunner
    {
        internal PriceProviderRunner(IPriceProvider provider)
        {
            this.Provider = provider;
        }

        internal IPriceProvider Provider { get; }

        /// <summary>Gets results posted by the background task.</summary>
        internal ConcurrentQueue<PostedResult> Results { get; } = new();

        /// <summary>Gets the lock shared by cache writes and cache deletion (a stale task cannot recreate a deleted file).</summary>
        internal object CacheLock { get; } = new();

        internal int Generation;

        internal CancellationTokenSource Cts = new();

        /// <summary>Gets or sets the current data (null = none).</summary>
        internal ProviderData? Data;

        internal bool Enabled = true;

        internal bool NeedLoad = true;

        internal bool ForceNow;

        internal int Failures;

        internal DateTime LastFailureUtc = DateTime.MinValue;

        internal Task? Running;

        internal long RunningStartTicks;

        internal ProviderOutcome? LastOutcome;

        internal string LastError = string.Empty;

        internal DateTime NotAvailableUntil = DateTime.MinValue;

        /// <summary>Cached ("LastError instance", "id: error" text) pair; replaced as one reference.</summary>
        internal Tuple<string, string>? ErrorPartCache;

        /// <summary>Gets a value indicating whether a task is running.</summary>
        internal bool IsRunning => this.Running is { IsCompleted: false };

        /// <summary>Gets a value indicating whether the last outcome counts as a failure.</summary>
        internal bool LastFailed => this.LastOutcome is ProviderOutcome.ZeroRows or ProviderOutcome.BackOff or ProviderOutcome.Failed;
    }

    /// <summary>
    ///     What the settings page shows for one provider.
    /// </summary>
    /// <param name="Id">Provider id ("ninja" or "scout").</param>
    /// <param name="Enabled">False when the provider is switched off.</param>
    /// <param name="Loading">A task runs or one is about to start.</param>
    /// <param name="HasData">The provider has data.</param>
    /// <param name="Rows">Name keys of the provider's data.</param>
    /// <param name="UpdatedUtc">Stored time of the data; MinValue when none.</param>
    /// <param name="Outcome">Last outcome, null before the first one.</param>
    /// <param name="Error">Last failure or partial text.</param>
    internal sealed record ProviderInfo(
        string Id,
        bool Enabled,
        bool Loading,
        bool HasData,
        int Rows,
        DateTime UpdatedUtc,
        ProviderOutcome? Outcome,
        string Error);
}
