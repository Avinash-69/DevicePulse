using System.ComponentModel.DataAnnotations;

namespace DevicePulse.Api.Models;

/// <summary>
/// One simulator run's configuration. The bounds are tighter than the console simulator's,
/// because this runs inside the API process: 1000 devices reporting every second is already the
/// most a single instance should be asked to generate and ingest at the same time.
/// <c>Rounds</c> of zero runs until stopped.
/// </summary>
public sealed record StartSimulationRequest(
    [Range(1, 1000)] int DeviceCount = 10,
    [Range(1, 3600)] double IntervalSeconds = 5,
    [Range(0, 1_000_000)] int Rounds = 0,
    [Range(-50, 150)] double TemperatureMin = 18,
    [Range(-50, 150)] double TemperatureMax = 45,
    [Range(0, 1)] double AnomalyProbability = 0.05,
    [Range(0, 1)] double FailureProbability = 0.02,
    [Range(0, 10)] double BatteryDrainPerReading = 0.05,
    int RandomSeed = 1337);

public enum SimulatorState
{
    /// <summary>Never run since the API started.</summary>
    Idle,

    /// <summary>Registering the devices the run needs.</summary>
    Starting,

    Running,
    Stopping,

    /// <summary>Stopped by a user, or finished its configured rounds.</summary>
    Stopped,

    /// <summary>Ended by an error; <see cref="SimulatorStatusResponse.Message"/> says which.</summary>
    Failed
}

public sealed record SimulatorRoundSample(
    int Round,
    DateTime At,
    int Sent,
    int Accepted,
    int Rejected,
    int AlertsRaised,
    double DurationMs);

public sealed record SimulatorStatusResponse(
    SimulatorState State,
    StartSimulationRequest? Settings,
    DateTime? StartedAt,
    DateTime? EndedAt,
    string? StartedBy,
    int Devices,
    int Round,
    long ReadingsSent,
    long Accepted,
    long Duplicates,
    long Rejected,
    long AlertsRaised,
    long DropoutsSkipped,
    double ReadingsPerSecond,
    double? LastRoundMs,
    double? P50RoundMs,
    double? P95RoundMs,
    string? Message,
    IReadOnlyList<SimulatorRoundSample> RecentRounds);
