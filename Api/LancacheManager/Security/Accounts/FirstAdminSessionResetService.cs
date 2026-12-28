// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Security;

/// <summary>
/// Clears every session on a start that finds no account. An installation upgraded from a version
/// with no accounts still has live sessions in UserSessions, and their cookies keep working; the
/// people holding them would carry on as administrators while the installation is waiting for its
/// first account to be created. Besides the sessions only game logins go: on every start, those of an
/// account that no longer exists.
///
/// The condition is the account count alone, so it keeps holding rather than firing once: while no
/// account exists the installation is unclaimed, and no session should outlive a restart into that
/// state. The first account makes it a no-op from then on.
///
/// An installation using unauthenticated access keeps its sessions. It can remain account-less,
/// so the count might never rise and this would clear its
/// sessions on every start. The display preferences hang off the session row and cascade with it, so
/// that would reset the theme, the clock and the refresh rate every time the container restarts. When
/// <c>Security__SignInMode</c> turns sign-in off for a finished setup, which keeps no accounts, the start
/// deletes every account instead, as the in-app switch to that mode does. When the saved mode turns it
/// off and accounts exist, the start keeps them and shows the access step so a mode is chosen there.
/// </summary>
public class FirstAdminSessionResetService : IHostedService
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FirstAdminSessionResetService> _logger;

    public FirstAdminSessionResetService(
        IDbContextFactory<AppDbContext> dbContextFactory,
        IServiceScopeFactory scopeFactory,
        ILogger<FirstAdminSessionResetService> logger)
    {
        _dbContextFactory = dbContextFactory;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // SessionService is scoped, and this runs before any request has created a scope of its own.
        // Program.cs's startup session clear (its startupScope) resolves it the same way for the same reason.
        using var scope = _scopeFactory.CreateScope();
        var sessionService = scope.ServiceProvider.GetRequiredService<SessionService>();

        // The services that use the game logins start after this one. A failure must not stop the app from starting; the
        // next start tries again.
        try
        {
            await scope.ServiceProvider.GetRequiredService<AccessService>()
                .ClearMissingAccountLoginsAsync(scope.ServiceProvider, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Game logins of deleted accounts were not all cleared at the start");
        }

        try
        {
            await scope.ServiceProvider.GetRequiredService<AccessService>()
                .FinishOwedAccountForgetsAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Sign-in links of deleted accounts were not all cleared at the start");
        }

        if (!sessionService.IsAuthenticationEnabled())
        {
            // A finished setup with sign-in off keeps no accounts. Security__SignInMode turns sign-in off with
            // a restart and no save, so the accounts the in-app switch deletes are deleted here. A saved
            // unauthenticated mode holding accounts means a temporary signed-in mode from that variable was
            // removed, which confirms no deletion, so the accounts stay and the access step asks for the mode.
            // A setup still in progress keeps its accounts.
            var access = scope.ServiceProvider.GetRequiredService<AccessService>();
            if (access.AllowsKeyRecovery())
            {
                // A failure here must not stop the app from starting; the next start tries again.
                try
                {
                    var accountCount = (await access.AccountIdsAsync()).Count;
                    if (accountCount > 0 && access.GetModeState().ModeFromEnvironment)
                    {
                        var deleted = await access.DeleteEveryAccountAsync(null, null, scope.ServiceProvider);
                        _logger.LogWarning("Deleted {Count} accounts because sign-in is off", deleted.Deleted);
                    }
                    else if (accountCount > 0)
                    {
                        scope.ServiceProvider.GetRequiredService<StateService>()
                            .UpdateAccess(settings => settings.SetupVersion = 0);
                        _logger.LogWarning(
                            "Sign-in is off from the saved mode and {Count} accounts exist; the access step is shown instead of deleting them. Choose a mode there.",
                            accountCount);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not settle the accounts left while sign-in is off");
                }
            }
            return;
        }

        // A configuration change can turn sign-in on with no save in the app, so the session every browser
        // shared while it was off would otherwise stay an administrator until access setup finishes.
        await sessionService.RetireSharedAdminSessionAsync();

        // Security__SignInMode can change the mode with no save in the app, so the sessions the new mode
        // refuses end here. While the access step waits for a mode there is none to judge them by.
        var accessService = scope.ServiceProvider.GetRequiredService<AccessService>();
        if (!accessService.IsSetupRequired())
        {
            await sessionService.EndSessionsTheModeRefusesAsync(accessService, scope.ServiceProvider, keepSessionId: null);
        }

        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        if (await context.UserAccounts.AnyAsync(cancellationToken))
        {
            return;
        }

        var cleared = await sessionService.ClearAllSessionsAsync(scope.ServiceProvider);

        if (cleared > 0)
        {
            _logger.LogWarning(
                "Cleared {Count} sessions because this installation has no accounts yet. Create the first administrator account to sign in again.",
                cleared);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
