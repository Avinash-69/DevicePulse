-- Creates the API's own SQL login, run by the sql-init service in docker-compose.yml before the
-- API starts. The API connects as this login rather than as sa: it owns the DevicePulse database
-- (it applies migrations, so it needs DDL there) and has no rights anywhere else on the server.
--
-- Idempotent, so it runs on every `docker compose up`. Re-running it also applies a changed
-- DB_APP_PASSWORD, which is how the password is rotated.
--
-- $(AppPassword) is substituted textually by sqlcmd before parsing, which is why the compose
-- command rejects a password containing a quote before calling this.

IF DB_ID(N'$(DbName)') IS NULL
    CREATE DATABASE [$(DbName)];
GO

IF SUSER_ID(N'devicepulse_app') IS NULL
    CREATE LOGIN [devicepulse_app] WITH PASSWORD = N'$(AppPassword)', CHECK_POLICY = ON, DEFAULT_DATABASE = [$(DbName)];
ELSE
    ALTER LOGIN [devicepulse_app] WITH PASSWORD = N'$(AppPassword)';
GO

USE [$(DbName)];
GO

IF USER_ID(N'devicepulse_app') IS NULL
    CREATE USER [devicepulse_app] FOR LOGIN [devicepulse_app];

ALTER ROLE db_owner ADD MEMBER [devicepulse_app];
GO
