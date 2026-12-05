namespace SafeNet;

internal enum ProtectionPhase { Inactive, Monitoring, Allowed, Frozen, FreezeFailed, Closing, Closed, Paused }

internal sealed record ProtectedAppStatus(string Path, string Name, ProtectionPhase Phase, string Detail,
    DateTimeOffset? Deadline);

internal sealed record ProtectionEvent(DateTimeOffset Time, string Kind, string App, string Detail);

/// <summary>Evaluates the configured rules and serializes process actions on the application dispatcher.</summary>
internal sealed class ProtectionEngine : IDisposable
{
    private readonly IProtectionProcesses processes;
    private readonly TimeProvider time;
    private readonly Dictionary<string, AppState> states = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> pendingReleases = new(StringComparer.OrdinalIgnoreCase);
    private SafeNetSettings settings = new();
    private ProtectionReading? network;
    private long? pauseStarted;
    private TimeSpan? pauseDuration;

    internal ProtectionEngine() : this(new ProtectionProcesses(), TimeProvider.System) { }

    internal ProtectionEngine(IProtectionProcesses processes, TimeProvider time)
    {
        this.processes = processes;
        this.time = time;
    }

    internal event Action<ProtectionEvent>? Activity;

    internal bool IsPaused => pauseStarted.HasValue;

    internal DateTimeOffset? PausedUntil =>
        pauseStarted is { } start && pauseDuration is { } duration
            ? time.GetLocalNow() + Remaining(start, duration)
            : null;

    internal IReadOnlyList<ProtectedAppStatus> Statuses => settings.Apps.Select(rule =>
    {
        if (!rule.Enabled || !states.TryGetValue(rule.Path, out var state))
            return new ProtectedAppStatus(rule.Path, rule.Name, ProtectionPhase.Inactive, "Защита выключена", null);
        return new ProtectedAppStatus(rule.Path, rule.Name, state.Phase, state.Detail,
            state.Started is { } start && state.Duration is { } duration
                ? time.GetLocalNow() + Remaining(start, duration) : null);
    }).ToArray();

    internal void ApplySettings(SafeNetSettings next)
    {
        foreach (var item in states.ToArray())
        {
            var rule = next.Apps.FirstOrDefault(rule => rule.Enabled &&
                string.Equals(rule.Path, item.Key, StringComparison.OrdinalIgnoreCase));
            if (rule is not null)
                continue;
            if (item.Value.NeedsRelease && !Release(item.Key, item.Value))
                pendingReleases.Add(item.Key);
            states.Remove(item.Key);
        }
        settings = next;
        Reconcile();
    }

    internal void UpdateNetwork(ProtectionReading reading)
    {
        if (reading.DnsLeak && network?.DnsLeak != true && settings.Dns != DnsMode.Off)
            Record("leak", "", "DNS может идти вне туннеля");
        network = reading;
        Reconcile();
    }

    internal void NetworkChanging()
    {
        if (network is not null && settings.Apps.Any(rule => rule.Enabled))
            Record("networkChanged", "", "Сеть изменилась. Нужна новая проверка");
        network = null;
        foreach (var state in states.Values)
        {
            state.ClearDeadline();
            state.HoldAfterTimeout = false;
            state.ReleasedAfterTimeout = false;
        }
        Reconcile();
    }

    internal void Tick()
    {
        if (pauseStarted is { } start && pauseDuration is { } duration && Remaining(start, duration) == TimeSpan.Zero)
            Resume();
        else
            Reconcile();
    }

    internal void Pause(TimeSpan? duration)
    {
        if (duration <= TimeSpan.Zero)
            return;
        pauseStarted = time.GetTimestamp();
        pauseDuration = duration;
        Record("paused", "", duration is null ? "До перезапуска SafeNet" : "Защита на паузе");
        Reconcile();
    }

    internal void Resume()
    {
        if (!IsPaused)
            return;
        pauseStarted = null;
        pauseDuration = null;
        network = null;
        Record("paused", "", "Защита возобновлена");
        Reconcile();
    }

    internal void Extend(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
            return;
        foreach (var state in states.Values)
            if (state.Duration is { } current)
                state.Duration = current + duration;
    }

    internal bool CanCloseNow => ClosableRules().Any();

    internal void CloseNow()
    {
        foreach (var rule in ClosableRules())
            BeginClose(rule, states[rule.Path], manually: true);
    }

    private IEnumerable<AppRule> ClosableRules()
    {
        if (IsPaused || network?.Online != true)
            yield break;
        foreach (var rule in settings.Apps.Where(rule => rule.Enabled))
        {
            var state = states[rule.Path];
            if (state.Phase is ProtectionPhase.Frozen or ProtectionPhase.FreezeFailed &&
                state.MatchCount > 0 && MayCloseManually(state.Verdict))
                yield return rule;
        }
    }

    private void Reconcile()
    {
        foreach (var path in pendingReleases.ToArray())
            if (processes.Release(path).Error is null)
                pendingReleases.Remove(path);

        foreach (var rule in settings.Apps.Where(rule => rule.Enabled))
        {
            if (!states.TryGetValue(rule.Path, out var state))
            {
                state = new AppState();
                states.Add(rule.Path, state);
            }
            ReconcileApp(rule, state);
        }
    }

    private void ReconcileApp(AppRule rule, AppState state)
    {
        var verdict = ProtectionPolicy.Evaluate(settings, rule, network);
        state.Verdict = verdict;
        if (state.Phase == ProtectionPhase.Closing)
        {
            bool stillAllowed = !IsPaused && network?.Online == true &&
                (state.CloseRequestedManually ? MayCloseManually(verdict) : MayCloseAutomatically(verdict));
            if (stillAllowed)
            {
                FinishClose(rule, state, processes.CloseStatus(rule.Path));
                if (state.Phase == ProtectionPhase.Closing)
                    return;
            }
            else if (!Release(rule.Path, state))
            {
                return;
            }
        }

        if (IsPaused || verdict == ProtectionVerdict.Allowed || state.ReleasedAfterTimeout)
        {
            state.ClearDeadline();
            state.HoldAfterTimeout = false;
            if (!Release(rule.Path, state))
                return;
            if (IsPaused)
                Set(state, ProtectionPhase.Paused, "Защита на паузе");
            else if (verdict == ProtectionVerdict.Allowed)
            {
                state.ReleasedAfterTimeout = false;
                Set(state, ProtectionPhase.Allowed, network?.Trusted == true ? "Доверенная сеть" : "Разрешено");
            }
            else
                Set(state, ProtectionPhase.Monitoring, "Возобновлено по таймеру. Ожидание допустимого маршрута");
            return;
        }

        var frozen = processes.Freeze(rule.Path);
        state.MatchCount = frozen.Matched;
        state.NeedsRelease |= frozen.Matched > 0 || frozen.Error is not null;
        var reason = Describe(verdict);
        if (frozen.Error is not null)
        {
            if (state.Phase != ProtectionPhase.FreezeFailed)
                Record("leak", rule.Name, frozen.Error);
            Set(state, ProtectionPhase.FreezeFailed, frozen.Error);
        }
        else if (frozen.Frozen > 0)
        {
            if (!state.RecordedFreeze)
                Record("frozen", rule.Name, reason);
            state.RecordedFreeze = true;
            Set(state, ProtectionPhase.Frozen, reason);
        }
        else
        {
            state.ClearDeadline();
            state.HoldAfterTimeout = false;
            state.RecordedFreeze = false;
            state.NeedsRelease = false;
            if (state.Phase != ProtectionPhase.Closed)
                Set(state, ProtectionPhase.Monitoring, "Не запущено · " + reason);
        }

        if (!MayCloseAutomatically(verdict) || state.MatchCount == 0)
        {
            state.ClearDeadline();
            return;
        }

        if (state.HoldAfterTimeout)
            return;

        if (state.Started is null)
        {
            state.Started = time.GetTimestamp();
            state.Duration = TimeSpan.FromSeconds(rule.GraceSeconds ?? settings.GraceSeconds);
        }
        if (Remaining(state.Started!.Value, state.Duration!.Value) > TimeSpan.Zero)
            return;

        state.ClearDeadline();
        switch (settings.OnTimeout)
        {
            case TimeoutAction.Close:
                BeginClose(rule, state);
                break;
            case TimeoutAction.KeepFrozen:
                state.HoldAfterTimeout = true;
                break;
            case TimeoutAction.Resume:
                state.ReleasedAfterTimeout = true;
                if (Release(rule.Path, state))
                    Set(state, ProtectionPhase.Monitoring, "Возобновлено по таймеру. Ожидание допустимого маршрута");
                break;
        }
    }

    private void BeginClose(AppRule rule, AppState state, bool manually = false)
    {
        state.ClearDeadline();
        state.NeedsRelease = true;
        state.CloseRequestedManually = manually;
        FinishClose(rule, state, processes.Close(rule.Path, settings.CloseTimeoutSeconds));
    }

    private void FinishClose(AppRule rule, AppState state, ProcessProtectionResult result)
    {
        if (result.Closing)
        {
            Set(state, ProtectionPhase.Closing, "Закрывается");
            return;
        }

        if (result.Closed > 0)
            Record("closed", rule.Name, $"Закрыто процессов: {result.Closed}");
        if (result.Error is not null)
        {
            Record("error", rule.Name, result.Error);
            state.HoldAfterTimeout = true;
            Set(state, ProtectionPhase.FreezeFailed, result.Error);
            return;
        }

        state.RecordedFreeze = false;
        state.NeedsRelease = false;
        Set(state, result.Closed > 0 ? ProtectionPhase.Closed : ProtectionPhase.Monitoring,
            result.Closed > 0 ? "Закрыто" : "Не запущено");
    }

    private bool Release(string path, AppState state)
    {
        if (!state.NeedsRelease)
            return true;
        var result = processes.Release(path);
        if (result.Error is not null)
        {
            if (state.Phase != ProtectionPhase.FreezeFailed)
                Record("error", FindAppName(path), result.Error);
            Set(state, ProtectionPhase.FreezeFailed, result.Error);
            return false;
        }

        if (state.RecordedFreeze && result.Matched > 0)
            Record("resumed", FindAppName(path), "Приложение возобновлено");
        if (result.Closed > 0)
            Record("closed", FindAppName(path), $"Закрыто процессов: {result.Closed}");
        state.NeedsRelease = false;
        state.RecordedFreeze = false;
        return true;
    }

    private string FindAppName(string path) => settings.Apps.FirstOrDefault(rule =>
        string.Equals(rule.Path, path, StringComparison.OrdinalIgnoreCase))?.Name ?? path;

    private TimeSpan Remaining(long start, TimeSpan duration)
    {
        var delay = duration - time.GetElapsedTime(start);
        return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
    }

    private void Record(string kind, string app, string detail) =>
        Activity?.Invoke(new ProtectionEvent(time.GetLocalNow(), kind, app, detail));

    private static bool MayCloseManually(ProtectionVerdict verdict) => verdict is not
        (ProtectionVerdict.Allowed or ProtectionVerdict.Offline or ProtectionVerdict.NetworkChanging);

    private static bool MayCloseAutomatically(ProtectionVerdict verdict) =>
        verdict != ProtectionVerdict.NoAllowList && MayCloseManually(verdict);

    private static void Set(AppState state, ProtectionPhase phase, string detail)
    {
        state.Phase = phase;
        state.Detail = detail;
    }

    private static string Describe(ProtectionVerdict verdict) => verdict switch
    {
        ProtectionVerdict.Offline => "Нет сети",
        ProtectionVerdict.NoAllowList => "Заполните список «Разрешено»",
        ProtectionVerdict.NetworkChanging => "Ожидание проверки сети",
        ProtectionVerdict.Unconfirmed => "Внешний IP или страна не подтверждены",
        ProtectionVerdict.AddressDisallowed => "Внешний IP или страна не разрешены",
        ProtectionVerdict.Ipv6Disallowed => "Не разрешён выход через IPv6",
        ProtectionVerdict.DnsDisallowed => "DNS может идти вне туннеля",
        ProtectionVerdict.RouteDisallowed => "Маршрут до сервиса не разрешён",
        ProtectionVerdict.RouteUnconfirmed => "Маршрут до сервиса не подтверждён",
        _ => "Разрешено"
    };

    public void Dispose() => processes.Dispose();

    private sealed class AppState
    {
        internal ProtectionPhase Phase { get; set; } = ProtectionPhase.Monitoring;
        internal ProtectionVerdict Verdict { get; set; }
        internal string Detail { get; set; } = "Ожидание проверки";
        internal int MatchCount { get; set; }
        internal bool NeedsRelease { get; set; }
        internal bool RecordedFreeze { get; set; }
        internal bool CloseRequestedManually { get; set; }
        internal bool HoldAfterTimeout { get; set; }
        internal bool ReleasedAfterTimeout { get; set; }
        internal long? Started { get; set; }
        internal TimeSpan? Duration { get; set; }

        internal void ClearDeadline()
        {
            Started = null;
            Duration = null;
        }
    }
}
