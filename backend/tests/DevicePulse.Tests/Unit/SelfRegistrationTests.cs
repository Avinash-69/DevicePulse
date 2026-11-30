using DevicePulse.Api.Exceptions;
using DevicePulse.Api.Models;
using DevicePulse.Api.Options;
using DevicePulse.Api.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DevicePulse.Tests.Unit;

/// <summary>
/// The switch is checked before anything else, so the service's other dependencies are passed as
/// null: if registration ever touched the database or the hasher while disabled, these tests would
/// throw a NullReferenceException instead of the expected Forbidden.
/// </summary>
public sealed class SelfRegistrationTests
{
    [Fact]
    public async Task Registration_is_refused_when_self_registration_is_disabled()
    {
        var service = new AuthService(
            db: null!,
            passwordHasher: null!,
            tokenService: null!,
            currentUser: null!,
            audit: null!,
            Options.Create(new SecurityOptions { AllowSelfRegistration = false }),
            NullLogger<AuthService>.Instance);

        var act = () => service.RegisterAsync(
            new RegisterRequest("Someone", "someone@example.com", "Correct#Horse9"));

        await act.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public void Self_registration_is_off_unless_configured()
    {
        new SecurityOptions().AllowSelfRegistration.Should().BeFalse(
            "a public deployment that forgets the setting must not hand out read access to the fleet");
    }
}
