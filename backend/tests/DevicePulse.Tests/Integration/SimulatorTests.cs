using System.Net;
using System.Net.Http.Json;
using DevicePulse.Api.Models;
using DevicePulse.Api.Models.Common;
using FluentAssertions;
using Xunit;

namespace DevicePulse.Tests.Integration;

/// <summary>
/// The in-process simulator, driven the way the Simulator page drives it: start over HTTP, poll
/// the status, stop. Runs are kept to a few devices and one-second rounds so the suite stays fast.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class SimulatorTests
{
    private readonly DevicePulseApiFactory _factory;

    public SimulatorTests(DevicePulseApiFactory factory) => _factory = factory;

    private void SkipIfNoDatabase() => Assert.SkipWhen(!_factory.DatabaseAvailable, _factory.SkipReason ?? "No database.");

    private static readonly System.Text.Json.JsonSerializerOptions Json = DevicePulseApiFactory.Json;

    private static async Task<SimulatorStatusResponse> StatusAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<SimulatorStatusResponse>("/api/v1/simulator/status", Json))!;

    /// <summary>Polls until the run has ended, so no test leaves a run going for the next one.</summary>
    private static async Task<SimulatorStatusResponse> WaitUntilEndedAsync(HttpClient client, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (true)
        {
            var status = await StatusAsync(client);

            if (status.State is SimulatorState.Stopped or SimulatorState.Failed or SimulatorState.Idle)
                return status;

            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"The simulator was still {status.State} after {timeout}.");

            await Task.Delay(200);
        }
    }

    [Fact]
    public async Task A_run_registers_sim_devices_ingests_their_readings_and_finishes_its_rounds()
    {
        SkipIfNoDatabase();

        var admin = await _factory.CreateSuperAdminClientAsync();

        var start = await admin.PostAsJsonAsync("/api/v1/simulator/start", new
        {
            deviceCount = 3,
            intervalSeconds = 1,
            rounds = 2,
            failureProbability = 0,
            anomalyProbability = 0
        }, Json);

        start.StatusCode.Should().Be(HttpStatusCode.OK);

        var ended = await WaitUntilEndedAsync(admin, TimeSpan.FromSeconds(30));

        ended.State.Should().Be(SimulatorState.Stopped, ended.Message);
        ended.Devices.Should().Be(3);
        ended.Round.Should().Be(2);
        ended.Accepted.Should().Be(6, "three devices with no dropouts report once in each of two rounds");
        ended.Rejected.Should().Be(0);
        ended.Duplicates.Should().Be(0);
        ended.RecentRounds.Should().HaveCount(2);

        var devices = await admin.GetFromJsonAsync<PagedResult<DeviceResponse>>(
            "/api/v1/devices?search=SIM-&pageSize=200", Json);

        devices!.Items.Should().Contain(d => d.DeviceCode.StartsWith("SIM-") && d.LastSeenAt != null);
    }

    [Fact]
    public async Task Running_the_same_seed_again_is_not_mistaken_for_retries_of_the_first_run()
    {
        SkipIfNoDatabase();

        var admin = await _factory.CreateSuperAdminClientAsync();
        var settings = new { deviceCount = 2, intervalSeconds = 1, rounds = 1, failureProbability = 0, randomSeed = 42 };

        for (var run = 0; run < 2; run++)
        {
            (await admin.PostAsJsonAsync("/api/v1/simulator/start", settings, Json)).EnsureSuccessStatusCode();

            var ended = await WaitUntilEndedAsync(admin, TimeSpan.FromSeconds(30));

            ended.Duplicates.Should().Be(0, $"run {run + 1} sends fresh readings, not retries");
            ended.Accepted.Should().Be(2);
        }
    }

    [Fact]
    public async Task A_second_start_is_refused_while_a_run_is_going_and_stop_ends_it()
    {
        SkipIfNoDatabase();

        var admin = await _factory.CreateSuperAdminClientAsync();

        (await admin.PostAsJsonAsync("/api/v1/simulator/start",
            new { deviceCount = 2, intervalSeconds = 1, rounds = 0 }, Json)).EnsureSuccessStatusCode();

        try
        {
            var second = await admin.PostAsJsonAsync("/api/v1/simulator/start", new { deviceCount = 2 }, Json);
            second.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }
        finally
        {
            (await admin.PostAsync("/api/v1/simulator/stop", null)).EnsureSuccessStatusCode();
        }

        var ended = await WaitUntilEndedAsync(admin, TimeSpan.FromSeconds(30));
        ended.State.Should().Be(SimulatorState.Stopped);
        ended.Message.Should().Be("Stopped.");
    }

    [Fact]
    public async Task Settings_outside_the_allowed_bounds_are_rejected_before_anything_runs()
    {
        SkipIfNoDatabase();

        var admin = await _factory.CreateSuperAdminClientAsync();

        (await admin.PostAsJsonAsync("/api/v1/simulator/start", new { deviceCount = 5000 }, Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await admin.PostAsJsonAsync("/api/v1/simulator/start",
                new { deviceCount = 2, temperatureMin = 50, temperatureMax = 40 }, Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Starting_is_audited_against_the_user_who_pressed_start()
    {
        SkipIfNoDatabase();

        var admin = await _factory.CreateSuperAdminClientAsync();

        (await admin.PostAsJsonAsync("/api/v1/simulator/start",
            new { deviceCount = 1, intervalSeconds = 1, rounds = 1 }, Json)).EnsureSuccessStatusCode();

        await WaitUntilEndedAsync(admin, TimeSpan.FromSeconds(30));

        var audit = await admin.GetFromJsonAsync<PagedResult<AuditLogResponse>>(
            "/api/v1/audit?pageSize=50", Json);

        audit!.Items.Should().Contain(a =>
            a.Action == "Simulator.Started" && a.UserEmail == DevicePulseApiFactory.SuperAdminEmail);
    }

    [Fact]
    public async Task An_operator_can_watch_the_simulator_but_not_start_or_stop_it()
    {
        SkipIfNoDatabase();

        var client = await CreateClientInRoleAsync("Operator");

        (await client.GetAsync("/api/v1/simulator/status")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/v1/simulator/start", new { deviceCount = 1 }, Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsync("/api/v1/simulator/stop", null))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_viewer_cannot_see_the_simulator_at_all()
    {
        SkipIfNoDatabase();

        var client = await CreateClientInRoleAsync("Viewer");

        (await client.GetAsync("/api/v1/simulator/status")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task<HttpClient> CreateClientInRoleAsync(string roleName)
    {
        var admin = await _factory.CreateSuperAdminClientAsync();

        var roles = await admin.GetFromJsonAsync<List<RoleResponse>>("/api/v1/admin/roles", Json);
        var role = roles!.Single(r => r.Name == roleName);

        var email = $"sim-{roleName.ToLowerInvariant()}-{Guid.NewGuid():N}@devicepulse.test";
        const string password = "RoleUser#2026aa";

        (await admin.PostAsJsonAsync("/api/v1/admin/users", new
        {
            name = $"{roleName} User",
            email,
            password,
            roleIds = new[] { role.RoleId }
        }, Json)).EnsureSuccessStatusCode();

        return await _factory.CreateAuthenticatedClientAsync(email, password);
    }
}
