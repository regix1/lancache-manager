// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Security.Cryptography;
using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Security;

/// <summary>
/// How long after a start the main administrator account may be claimed. Password recovery uses
/// the same deadline, but it is not offered until the host script explicitly requests it. An
/// installation that has been running for longer than this has to be restarted first, so a
/// forgotten instance left on a network does not stay claimable indefinitely.
///
/// The window is a second lock, not the only one: the API key is required as well, and first-admin
/// creation refuses the moment an account exists.
///
/// It guards password recovery for a sharper reason. An ordinary sign-in needs the key, a username
/// and a password together; recovery is the one route that accepts the key by itself. Without this
/// window a key that leaked on its own would be a remote takeover of the one account that cannot be
/// deleted or demoted. Recovery therefore needs both a recent restart and an explicit request from
/// the host script. A routine restart alone must never replace sign-in with the recovery screen.
/// </summary>
public class AccountClaimWindow : IHostedService
{
    public static readonly object PeerAddressKey = new();

    /// <summary>
    /// One hour, measured from the start rather than from the moment the operator reaches the
    /// account step.
    ///
    /// Starting the clock at the account step would need the client to tell the server it had got
    /// there, which is a request anyone can send and so is no clock at all. Making the window long
    /// enough to hold a whole wizard run is the version that does not depend on the caller. An hour
    /// covers it with room to spare: the slowest path through setup is submitting database
    /// credentials, and that one ends in a restart anyway
    /// (SetupController.SetCredentialsAsync tells the operator to restart the container), which opens a fresh
    /// window.
    /// </summary>
    private static readonly TimeSpan _window = TimeSpan.FromHours(1);

    private readonly object _lock = new object();
    private readonly ILogger<AccountClaimWindow> _logger;
    private readonly TimeProvider _clock;
    private readonly string _recoveryToken;
    private bool _recoveryRequested;

    /// <summary>
    /// Fixed at construction, which the host does before it starts any hosted service and therefore
    /// before Kestrel accepts a request. A value computed on first use instead would start the hour
    /// at the first call to the endpoint, which is no limit at all. Wipe resets it through
    /// <see cref="Reopen"/> so the owner who just emptied the table can create the first account
    /// without restarting a process that has already been up longer than the hour. Stored as a
    /// monotonic timestamp from <see cref="_clock"/> so wall-clock adjustments neither reopen a
    /// closed window nor shorten an open one.
    /// </summary>
    private long _closesAt;

    public AccountClaimWindow(ILogger<AccountClaimWindow> logger, IPathResolver? pathResolver = null, TimeProvider? clock = null)
    {
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _closesAt = _clock.GetTimestamp() + (long)(_window.TotalSeconds * _clock.TimestampFrequency);
        _recoveryToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        if (pathResolver is not null)
        {
            var tokenPath = Path.Combine(pathResolver.GetSecurityDirectory(), "recovery_token.txt");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(tokenPath)!);
                OwnerOnlyFile.Write(tokenPath, _recoveryToken);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(tokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not write the host recovery token");
            }
        }
    }

    internal string RecoveryToken => _recoveryToken;

    public bool ValidateRecoveryToken(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var supplied = Encoding.UTF8.GetBytes(token);
        var expected = Encoding.UTF8.GetBytes(_recoveryToken);
        if (supplied.Length != expected.Length)
        {
            CryptographicOperations.FixedTimeEquals(expected, expected);
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    public bool IsOpen
    {
        get
        {
            lock (_lock)
            {
                return _clock.GetTimestamp() < _closesAt;
            }
        }
    }

    public bool IsRecoveryOpen
    {
        get
        {
            lock (_lock)
            {
                return _clock.GetTimestamp() < _closesAt && _recoveryRequested;
            }
        }
    }

    /// <summary>
    /// Offers main-administrator recovery for the remainder of the post-start claim window. This is
    /// called only after the recovery script proves the API key. Keeping it separate from startup is
    /// what stops an ordinary container restart from opening the recovery screen.
    /// <paramref name="stillAllowed"/>, when supplied, is checked inside the window lock before
    /// recovery opens so a stale key cannot race a key change and overwrite a newer recovery.
    /// </summary>
    public bool OpenRecovery(Func<bool>? stillAllowed = null)
    {
        long now;
        long closesAt;
        lock (_lock)
        {
            now = _clock.GetTimestamp();
            if (now >= _closesAt || (stillAllowed is not null && !stillAllowed()))
            {
                return false;
            }

            _recoveryRequested = true;
            closesAt = _closesAt;
        }

        _logger.LogInformation(
            "Main administrator password recovery is available until {ClosesAtUtc:u}",
            _clock.GetUtcNow() + _clock.GetElapsedTime(now, closesAt));
        return true;
    }

    /// <summary>
    /// Ends an offered recovery and leaves the hour for the first account as it is. A new API key calls it, because
    /// the recovery was opened with the old one.
    /// </summary>
    public void CloseRecovery()
    {
        lock (_lock)
        {
            _recoveryRequested = false;
        }
    }

    /// <summary>
    /// Starts a new hour from now. First-admin creation checks this window, not whether the table is
    /// empty, so a wipe on a long-running process would otherwise leave the owner on that screen
    /// with every submit refused until they restart.
    /// </summary>
    public void Reopen()
    {
        long now;
        long closesAt;
        lock (_lock)
        {
            now = _clock.GetTimestamp();
            closesAt = now + (long)(_window.TotalSeconds * _clock.TimestampFrequency);
            _closesAt = closesAt;
            _recoveryRequested = false;
        }

        _logger.LogInformation(
            "First administrator account can be created until {ClosesAtUtc:u}; a restart reopens the window",
            _clock.GetUtcNow() + _clock.GetElapsedTime(now, closesAt));
    }

    /// <summary>
    /// Shuts the window immediately, the same state a process reaches once the hour has elapsed.
    /// </summary>
    internal void Expire()
    {
        lock (_lock)
        {
            _closesAt = long.MinValue;
            _recoveryRequested = false;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        long now;
        long closesAt;
        lock (_lock)
        {
            now = _clock.GetTimestamp();
            closesAt = _closesAt;
        }

        // The operator needs to know when it shuts, because the endpoint's refusal afterwards looks
        // the same as a wrong key from the outside.
        _logger.LogInformation(
            "First administrator account can be created until {ClosesAtUtc:u}; a restart reopens the window",
            _clock.GetUtcNow() + _clock.GetElapsedTime(now, closesAt));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
