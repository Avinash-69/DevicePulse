using System.Diagnostics;
using DevicePulse.Api.Entities.Enums;
using DevicePulse.Api.Exceptions;
using DevicePulse.Api.Models;
using DevicePulse.Api.Services.Security;

namespace DevicePulse.Api.Services.Simulation;

/// <summary>
/// Runs the IoT simulator inside the API, so it can be started and stopped from the Simulator
/// page instead of a terminal.
///
/// Readings go through <see cref="ITelemetryService"/> exactly as an HTTP bulk request's would —
/// validation, idempotency, alert rules, connectivity and the live push all run — only the HTTP
/// hop is skipped. One run at a time: two concurrent runs would interleave readings for the same
/// devices and make every figure on the page meaningless.
///
/// It only ever reports as devices whose code starts with <see cref="DeviceCodePrefix"/>, and
/// registers those itself. Simulated readings must never land on a real device's history.
///
/// Registered as a hosted service so that shutting the API down cancels a run cleanly instead of
/// abandoning it mid-round.
/// </summary>
public sealed class SimulatorRunner : IHostedService
{
    public const string DeviceCodePrefix = "SIM-";

    /// <summary>Readings per ingest call; the HTTP bulk endpoint's own cap is 1000.</summary>
    private const int BatchSize = 500;

    /// <summary>A run that cannot ingest this many rounds in a row is failing, not unlucky.</summary>
    private const int MaxConsecutiveFailedRounds = 5;

    private const int RecentRoundsKept = 60;

    /// <summary>Round durations the latency percentiles are taken over, so a day-long run stays cheap to report on.</summary>
    private const int LatencyWindow = 1000;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SimulatorRunner> _logger;
    private readonly object _gate = new();

    private Run? _run;

    public SimulatorRunner(IServiceScopeFactory scopeFactory, ILogger<SimulatorRunner> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public SimulatorStatusResponse GetStatus()
    {
        lock (_gate)
        {
            return _run?.Snapshot() ?? Run.IdleSnapshot;
        }
    }

    /// <summary>Starts a run on behalf of the given user. Throws if one is already in progress.</summary>
    public SimulatorStatusResponse Start(StartSimulationRequest settings, int userId, string? userEmail)
    {
        if (settings.TemperatureMin >= settings.TemperatureMax)
            throw new ValidationException("Temperature min must be below temperature max.");

        lock (_gate)
        {
            if (_run is { IsActive: true })
                throw new ConflictException("The simulator is already running. Stop it before starting another run.");

            var run = new Run(settings, userId, userEmail);
            _run = run;

            // Task.Run so the request that pressed Start returns at once; the run outlives it.
            // Flow is suppressed because the run must not inherit the request's async-local state
            // (its HttpContext among it), which is torn down as soon as the request completes.
            using (ExecutionContext.SuppressFlow())
            {
                run.Task = Task.Run(() => ExecuteAsync(run));
            }

            return run.Snapshot();
        }
    }

    /// <summary>Asks the active run to stop after its current step. False if nothing was running.</summary>
    public bool Stop()
    {
        lock (_gate)
        {
            if (_run is not { IsActive: true })
                return false;

            _run.RequestStop();
            return true;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task? running;

        lock (_gate)
        {
            _run?.RequestStop();
            running = _run?.Task;
        }

        if (running is not null)
            await running.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task ExecuteAsync(Run run)
    {
        var ct = run.Cancellation.Token;

        // Everything the run audits (the devices it registers) is attributed to whoever started it.
        using var actingAs = CurrentUser.ActAs(run.UserId, run.UserEmail);

        try
        {
            var deviceIds = await ProvisionDevicesAsync(run, ct);
            var fleet = new SimulatedFleet(run.Settings, deviceIds, run.Tag);

            lock (_gate) run.MarkRunning(fleet.Count);

            _logger.LogInformation(
                "Simulator started by {User}: {Devices} device(s) every {Interval}s, {Rounds} round(s).",
                run.UserEmail, fleet.Count, run.Settings.IntervalSeconds,
                run.Settings.Rounds == 0 ? "unlimited" : run.Settings.Rounds);

            var failedInARow = 0;

            for (var round = 1; !ct.IsCancellationRequested; round++)
            {
                var timer = Stopwatch.StartNew();
                var (readings, skipped) = fleet.NextRound(round);

                var outcome = await IngestRoundAsync(readings, ct);
                timer.Stop();

                lock (_gate) run.RecordRound(round, readings.Count, skipped, outcome, timer.Elapsed.TotalMilliseconds);

                failedInARow = outcome.Failed ? failedInARow + 1 : 0;

                if (failedInARow >= MaxConsecutiveFailedRounds)
                    throw new InvalidOperationException($"{failedInARow} rounds in a row could not be ingested: {outcome.Error}");

                if (run.Settings.Rounds > 0 && round >= run.Settings.Rounds)
                    break;

                // The round's own duration comes off the wait, so the interval does not drift.
                var remaining = TimeSpan.FromSeconds(run.Settings.IntervalSeconds) - timer.Elapsed;

                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, ct);
            }

            lock (_gate) run.MarkEnded(SimulatorState.Stopped, run.StopRequested ? "Stopped." : "Finished its configured rounds.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_gate) run.MarkEnded(SimulatorState.Stopped, "Stopped.");
        }
        catch (Exception ex)
        {
            // Caught rather than left to fault the task: nothing awaits it, so an escaped
            // exception would vanish and the page would show "Running" forever.
            _logger.LogError(ex, "The simulator run failed.");
            lock (_gate) run.MarkEnded(SimulatorState.Failed, ex.Message);
        }

        _logger.LogInformation("Simulator run ended: {Status}", GetStatus().Message);
    }

    private async Task<RoundOutcome> IngestRoundAsync(List<TelemetryIngestRequest> readings, CancellationToken ct)
    {
        var outcome = new RoundOutcome();

        if (readings.Count == 0)
            return outcome;

        // A fresh scope per round, so one round's tracked entities never accumulate into the next.
        using var scope = _scopeFactory.CreateScope();
        var telemetry = scope.ServiceProvider.GetRequiredService<ITelemetryService>();

        foreach (var batch in readings.Chunk(BatchSize))
        {
            try
            {
                var result = await telemetry.IngestBulkAsync(new BulkTelemetryRequest(batch), ct);

                outcome.Accepted += result.Accepted;
                outcome.Duplicates += result.Duplicates;
                outcome.Rejected += result.Rejected;
                outcome.AlertsRaised += result.AlertsRaised;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad batch (a transient database error) costs that batch, not the run.
                _logger.LogWarning(ex, "A simulator batch of {Count} reading(s) failed.", batch.Length);

                outcome.Rejected += batch.Length;
                outcome.Failed = true;
                outcome.Error = ex.Message;
            }
        }

        return outcome;
    }

    /// <summary>
    /// Reuses this simulator's own devices and registers more only when there are too few, so
    /// pressing Start twice does not create a second fleet.
    /// </summary>
    private async Task<List<int>> ProvisionDevicesAsync(Run run, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var devices = scope.ServiceProvider.GetRequiredService<IDeviceService>();
        var referenceData = scope.ServiceProvider.GetRequiredService<IReferenceDataService>();

        var existing = new List<DeviceResponse>();

        for (var page = 1; ; page++)
        {
            var result = await devices.QueryAsync(new DeviceQuery
            {
                Search = DeviceCodePrefix,
                SortBy = "deviceCode",
                Page = page,
                PageSize = 200
            }, ct);

            existing.AddRange(result.Items);

            if (page >= result.TotalPages)
                break;
        }

        // Search also matches names and locations, so the prefix is re-checked on the code itself.
        // Inactive devices were switched off by someone and are left alone.
        var ids = existing
            .Where(d => d.DeviceCode.StartsWith(DeviceCodePrefix, StringComparison.OrdinalIgnoreCase)
                        && d.LifecycleStatus != LifecycleStatus.Inactive)
            .Take(run.Settings.DeviceCount)
            .Select(d => d.DeviceId)
            .ToList();

        var needed = run.Settings.DeviceCount - ids.Count;

        if (needed <= 0)
            return ids;

        var types = await referenceData.GetDeviceTypesAsync(includeInactive: false, ct);
        var locations = await referenceData.GetLocationsAsync(includeInactive: false, ct);

        // A fresh production database has no reference data at all, and the simulator should
        // still work there, so it creates one of each rather than refusing to start.
        var typeIds = types.Count > 0
            ? types.Select(t => t.DeviceTypeId).ToList()
            : [(await referenceData.CreateDeviceTypeAsync(
                new CreateDeviceTypeRequest("Simulated sensor", "Created by the simulator."), ct)).DeviceTypeId];

        var locationIds = locations.Count > 0
            ? locations.Select(l => l.LocationId).ToList()
            : [(await referenceData.CreateLocationAsync(
                new CreateLocationRequest("Simulation lab", "Created by the simulator."), ct)).LocationId];

        // Numbered on from the highest code in use, so codes stay readable (SIM-0001, SIM-0002...).
        var next = existing
            .Select(d => int.TryParse(d.DeviceCode[DeviceCodePrefix.Length..], out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max() + 1;

        var random = new Random(run.Settings.RandomSeed);
        var attempts = 0;

        while (ids.Count < run.Settings.DeviceCount)
        {
            ct.ThrowIfCancellationRequested();

            if (++attempts > run.Settings.DeviceCount * 2 + 50)
                throw new InvalidOperationException("Could not find free SIM- device codes to register.");

            var code = $"{DeviceCodePrefix}{next++:D4}";

            try
            {
                var created = await devices.CreateAsync(new CreateDeviceRequest(
                    code,
                    $"Simulated device {code[DeviceCodePrefix.Length..]}",
                    typeIds[random.Next(typeIds.Count)],
                    locationIds[random.Next(locationIds.Count)]), ct);

                ids.Add(created.DeviceId);
            }
            catch (ConflictException)
            {
                // A retired SIM- device still owns its code; move on to the next number.
                continue;
            }

            lock (_gate) run.Message = $"Registering devices: {ids.Count} of {run.Settings.DeviceCount}.";
        }

        return ids;
    }

    private sealed class RoundOutcome
    {
        public int Accepted { get; set; }
        public int Duplicates { get; set; }
        public int Rejected { get; set; }
        public int AlertsRaised { get; set; }
        public bool Failed { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>One run's state. Mutated by the run's task and read by status requests, always under the runner's lock.</summary>
    private sealed class Run
    {
        public static readonly SimulatorStatusResponse IdleSnapshot = new(
            SimulatorState.Idle, null, null, null, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, null, null, null, []);

        private readonly Queue<SimulatorRoundSample> _recent = new();
        private readonly List<double> _roundDurations = [];
        private readonly Stopwatch _elapsed = new();

        private SimulatorState _state = SimulatorState.Starting;
        private DateTime? _endedAt;
        private int _devices;
        private int _round;
        private long _sent, _accepted, _duplicates, _rejected, _alerts, _skipped;

        public Run(StartSimulationRequest settings, int userId, string? userEmail)
        {
            Settings = settings;
            UserId = userId;
            UserEmail = userEmail;
            Tag = Guid.NewGuid().ToString("N")[..8];
            Message = "Preparing devices.";
        }

        public StartSimulationRequest Settings { get; }
        public int UserId { get; }
        public string? UserEmail { get; }
        public string Tag { get; }
        public DateTime StartedAt { get; } = DateTime.UtcNow;
        public CancellationTokenSource Cancellation { get; } = new();
        public Task? Task { get; set; }
        public string? Message { get; set; }
        public bool StopRequested { get; private set; }

        public bool IsActive => _state is SimulatorState.Starting or SimulatorState.Running or SimulatorState.Stopping;

        public void RequestStop()
        {
            if (!IsActive)
                return;

            StopRequested = true;
            _state = SimulatorState.Stopping;
            Message = "Stopping after the current step.";
            Cancellation.Cancel();
        }

        public void MarkRunning(int devices)
        {
            _devices = devices;

            // A stop pressed during provisioning must not be overwritten back to Running.
            if (_state == SimulatorState.Starting)
            {
                _state = SimulatorState.Running;
                Message = null;
            }

            _elapsed.Start();
        }

        public void RecordRound(int round, int sent, int skipped, RoundOutcome outcome, double durationMs)
        {
            _round = round;
            _sent += sent;
            _skipped += skipped;
            _accepted += outcome.Accepted;
            _duplicates += outcome.Duplicates;
            _rejected += outcome.Rejected;
            _alerts += outcome.AlertsRaised;

            _roundDurations.Add(durationMs);
            if (_roundDurations.Count > LatencyWindow)
                _roundDurations.RemoveAt(0);

            if (outcome.Failed)
                Message = $"Round {round} partly failed: {outcome.Error}";
            else if (_state == SimulatorState.Running)
                Message = null;

            _recent.Enqueue(new SimulatorRoundSample(
                round, DateTime.UtcNow, sent, outcome.Accepted, outcome.Rejected, outcome.AlertsRaised, Math.Round(durationMs, 1)));

            while (_recent.Count > RecentRoundsKept)
                _recent.Dequeue();
        }

        public void MarkEnded(SimulatorState state, string? message)
        {
            _state = state;
            _endedAt = DateTime.UtcNow;
            _elapsed.Stop();
            Message = message;
            Cancellation.Dispose();
        }

        public SimulatorStatusResponse Snapshot()
        {
            var seconds = _elapsed.Elapsed.TotalSeconds;

            return new SimulatorStatusResponse(
                _state,
                Settings,
                StartedAt,
                _endedAt,
                UserEmail,
                _devices,
                _round,
                _sent,
                _accepted,
                _duplicates,
                _rejected,
                _alerts,
                _skipped,
                seconds > 0 ? Math.Round(_accepted / seconds, 1) : 0,
                _roundDurations.Count > 0 ? Math.Round(_roundDurations[^1], 1) : null,
                Percentile(50),
                Percentile(95),
                Message,
                _recent.ToArray());
        }

        private double? Percentile(int percentile)
        {
            if (_roundDurations.Count == 0)
                return null;

            var sorted = _roundDurations.Order().ToList();
            var index = (int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1;
            return Math.Round(sorted[Math.Clamp(index, 0, sorted.Count - 1)], 1);
        }
    }
}
