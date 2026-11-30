using DevicePulse.Api.Models;
using DevicePulse.Api.Services.Simulation;
using FluentAssertions;
using Xunit;

namespace DevicePulse.Tests.Unit;

public sealed class SimulatedFleetTests
{
    private static SimulatedFleet Create(StartSimulationRequest settings, int devices = 5, string tag = "t1") =>
        new(settings, Enumerable.Range(1, devices), tag);

    [Fact]
    public void Every_device_reports_each_round_when_dropouts_are_off()
    {
        var fleet = Create(new StartSimulationRequest(FailureProbability: 0));

        var (readings, skipped) = fleet.NextRound(1);

        readings.Should().HaveCount(5);
        skipped.Should().Be(0);
        readings.Select(r => r.DeviceId).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Readings_stay_inside_the_configured_range_when_anomalies_are_off()
    {
        var fleet = Create(new StartSimulationRequest(
            TemperatureMin: 20, TemperatureMax: 30, AnomalyProbability: 0, FailureProbability: 0));

        var readings = Enumerable.Range(1, 50).SelectMany(round => fleet.NextRound(round).Readings).ToList();

        readings.Should().OnlyContain(r => r.Temperature >= 20 && r.Temperature <= 30);
        readings.Should().OnlyContain(r => r.Battery >= 1 && r.Battery <= 100);
        readings.Should().OnlyContain(r => r.SignalStrength >= -110 && r.SignalStrength <= -50);
    }

    [Fact]
    public void Anomalies_land_above_the_configured_maximum_so_they_can_trip_a_rule()
    {
        var fleet = Create(new StartSimulationRequest(TemperatureMax: 30, AnomalyProbability: 1, FailureProbability: 0));

        fleet.NextRound(1).Readings.Should().OnlyContain(r => r.Temperature >= 30);
    }

    [Fact]
    public void The_same_seed_produces_the_same_values_but_message_ids_are_unique_per_run()
    {
        var settings = new StartSimulationRequest(RandomSeed: 7);

        var first = Create(settings, tag: "runA").NextRound(1).Readings;
        var second = Create(settings, tag: "runB").NextRound(1).Readings;

        first.Select(r => r.Temperature).Should().Equal(second.Select(r => r.Temperature));
        first.Select(r => r.MessageId).Should().NotIntersectWith(second.Select(r => r.MessageId));
    }

    [Fact]
    public void A_dropped_device_stays_silent_for_several_rounds_not_just_one()
    {
        var fleet = Create(new StartSimulationRequest(FailureProbability: 1), devices: 1);

        fleet.NextRound(1).Skipped.Should().Be(1);

        // Silent for 3 to 9 further rounds, so a short outage still crosses the offline timeout.
        fleet.NextRound(2).Skipped.Should().Be(1);
        fleet.NextRound(3).Skipped.Should().Be(1);
        fleet.NextRound(4).Skipped.Should().Be(1);
    }
}
