using DevicePulse.Api.Models;

namespace DevicePulse.Api.Services.Simulation;

/// <summary>
/// Generates telemetry for a fleet of virtual devices: the same model as the console simulator,
/// minus the HTTP. Pure and seeded, so a given configuration always produces the same readings
/// and the generation can be tested without a database.
///
/// The values are a random walk rather than independent samples: a real sensor's next reading is
/// close to its last one, and independent draws would produce a sawtooth that neither looks like
/// hardware nor exercises the alert cooldown realistically.
/// </summary>
public sealed class SimulatedFleet
{
    private readonly StartSimulationRequest _settings;
    private readonly string _runTag;
    private readonly Random _random;
    private readonly List<VirtualDevice> _devices;

    /// <param name="settings">The run's configuration.</param>
    /// <param name="deviceIds">The devices to report as.</param>
    /// <param name="runTag">
    /// Distinguishes this run's message ids from every other run's. Without it a second run with
    /// the same seed would generate the same ids, and the API would discard every reading as a
    /// retry of the first run's.
    /// </param>
    public SimulatedFleet(StartSimulationRequest settings, IEnumerable<int> deviceIds, string runTag)
    {
        _settings = settings;
        _runTag = runTag;
        _random = new Random(settings.RandomSeed);

        _devices = deviceIds
            .Select(id => new VirtualDevice
            {
                DeviceId = id,
                Battery = 100,

                // Started mid-range so the first reading is not an outlier.
                Temperature = (settings.TemperatureMin + settings.TemperatureMax) / 2
            })
            .ToList();
    }

    public int Count => _devices.Count;

    /// <summary>The next round's readings, and how many devices stayed silent this round.</summary>
    public (List<TelemetryIngestRequest> Readings, int Skipped) NextRound(int round)
    {
        var readings = new List<TelemetryIngestRequest>(_devices.Count);
        var skipped = 0;

        foreach (var device in _devices)
        {
            if (device.SilentRoundsRemaining > 0)
            {
                device.SilentRoundsRemaining--;
                skipped++;
                continue;
            }

            if (_random.NextDouble() < _settings.FailureProbability)
            {
                // Silent for several rounds, not just one: a single missed reading would never
                // exceed the offline timeout, so offline detection would never be exercised.
                device.SilentRoundsRemaining = _random.Next(3, 10);
                skipped++;
                continue;
            }

            readings.Add(NextReading(device, round));
        }

        return (readings, skipped);
    }

    private TelemetryIngestRequest NextReading(VirtualDevice device, int round)
    {
        var drift = (_random.NextDouble() - 0.5) * 2.0;
        device.Temperature = Math.Clamp(device.Temperature + drift, _settings.TemperatureMin, _settings.TemperatureMax);

        var temperature = device.Temperature;

        if (_random.NextDouble() < _settings.AnomalyProbability)
        {
            // A spike well above the configured ceiling, to trip the high and critical rules.
            // Deliberately not clamped: an anomaly inside the normal band would test nothing.
            temperature = _settings.TemperatureMax + _random.NextDouble() * 20;
        }

        // Monotonic drain, floored at 1 rather than 0: a device reporting exactly 0% has usually
        // stopped reporting altogether.
        device.Battery = Math.Max(1, device.Battery - _settings.BatteryDrainPerReading);

        var signal = _random.Next(-110, -49);

        return new TelemetryIngestRequest(
            device.DeviceId,
            Math.Round(temperature, 2),
            Math.Round(device.Battery, 2),
            signal,
            DateTime.UtcNow,
            $"sim-{_runTag}-{device.DeviceId}-{round}");
    }

    private sealed class VirtualDevice
    {
        public required int DeviceId { get; init; }
        public double Battery { get; set; }
        public double Temperature { get; set; }

        /// <summary>Rounds this device is deliberately staying silent for, simulating a dropout.</summary>
        public int SilentRoundsRemaining { get; set; }
    }
}
