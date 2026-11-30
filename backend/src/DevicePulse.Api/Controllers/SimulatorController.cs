using DevicePulse.Api.Authorization;
using DevicePulse.Api.Data;
using DevicePulse.Api.Models;
using DevicePulse.Api.Services;
using DevicePulse.Api.Services.Security;
using DevicePulse.Api.Services.Simulation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DevicePulse.Api.Controllers;

/// <summary>
/// Starts, stops and reports on the in-process IoT simulator (§19, §20). Starting and stopping
/// are audited: a run writes telemetry and can register devices, so who ran it matters.
/// </summary>
[ApiController]
[Route("api/v1/simulator")]
[Authorize]
public sealed class SimulatorController : ControllerBase
{
    private readonly SimulatorRunner _runner;
    private readonly ICurrentUser _currentUser;
    private readonly IAuditService _audit;
    private readonly DevicePulseDbContext _db;

    public SimulatorController(
        SimulatorRunner runner, ICurrentUser currentUser, IAuditService audit, DevicePulseDbContext db)
    {
        _runner = runner;
        _currentUser = currentUser;
        _audit = audit;
        _db = db;
    }

    /// <summary>The current or most recent run, with its running totals.</summary>
    [HttpGet("status")]
    [HasPermission(Permissions.SimulatorView)]
    [ProducesResponseType(typeof(SimulatorStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<SimulatorStatusResponse> Status() => Ok(_runner.GetStatus());

    /// <summary>
    /// Starts a run and returns immediately; poll <c>status</c> to follow it. Registers SIM- devices
    /// when there are fewer than requested.
    /// </summary>
    [HttpPost("start")]
    [HasPermission(Permissions.SimulatorManage)]
    [ProducesResponseType(typeof(SimulatorStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SimulatorStatusResponse>> Start(StartSimulationRequest request, CancellationToken ct)
    {
        var status = _runner.Start(request, _currentUser.UserId!.Value, _currentUser.Email);

        _audit.Record(AuditActions.SimulatorStarted, "Simulator", null, newValue: request);
        await _db.SaveChangesAsync(ct);

        return Ok(status);
    }

    /// <summary>Stops the active run after its current step. Stopping an idle simulator is not an error.</summary>
    [HttpPost("stop")]
    [HasPermission(Permissions.SimulatorManage)]
    [ProducesResponseType(typeof(SimulatorStatusResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<SimulatorStatusResponse>> Stop(CancellationToken ct)
    {
        if (_runner.Stop())
        {
            _audit.Record(AuditActions.SimulatorStopped, "Simulator", null);
            await _db.SaveChangesAsync(ct);
        }

        return Ok(_runner.GetStatus());
    }
}
