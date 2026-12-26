using System.Globalization;
using Docker.DotNet;
using Docker.DotNet.Models;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using LancacheManager.Middleware;

namespace LancacheManager.Core.Services;

public abstract partial class PrefillDaemonServiceBase
{
    private static readonly TimeSpan _imageCheckInterval = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _imagePullLock = new(1, 1);
    private readonly object _imageStateLock = new();
    private DateTime _nextImageCheckAtUtc = DateTime.MinValue;
    private string? _desiredImageName;
    private string? _desiredImageId;
    private bool _recreateOwed;
    private bool _firstImageCheckOwed;
    // A database error kept a running container this app does not list. Never _recreateOwed: a recreate removes
    // the container that holds the name.
    private bool _readoptOwed;
    private PersistentImageChange? _pendingImageChange;

    internal bool HasPersistentImageWork
    {
        get
        {
            lock (_imageStateLock)
            {
                return _firstImageCheckOwed
                    || _recreateOwed
                    || _readoptOwed
                    || _pendingImageChange is not null
                    || GetActivePersistentSession() is not null;
            }
        }
    }

    internal bool RecreateAwaitsFirstImageCheck
    {
        get
        {
            lock (_imageStateLock)
            {
                return (_recreateOwed && _firstImageCheckOwed)
                    || (_readoptOwed && GetActivePersistentSession() is null);
            }
        }
    }

    private void SetRecreateOwed(bool owed)
    {
        lock (_imageStateLock)
        {
            _recreateOwed = owed;
        }
    }

    private void SetReadoptOwed(bool owed)
    {
        lock (_imageStateLock)
        {
            _readoptOwed = owed;
        }
    }

    private string ResolveImageName()
    {
        var configured = GetImageName();
        if (configured.Contains('@', StringComparison.Ordinal))
        {
            return configured;
        }

        var lastSlash = configured.LastIndexOf('/');
        var lastColon = configured.LastIndexOf(':');
        return lastColon > lastSlash ? configured : configured + ":latest";
    }

    private async Task<string?> EnsureImageExistsAsync(CancellationToken cancellationToken)
    {
        if (!_containerGateway.IsAvailable)
        {
            return null;
        }

        await _imagePullLock.WaitAsync(cancellationToken);
        try
        {
            var imageName = ResolveImageName();
            var nowUtc = DateTime.UtcNow;
            bool pullDue;
            lock (_imageStateLock)
            {
                pullDue = !string.Equals(_desiredImageName, imageName, StringComparison.Ordinal)
                    || nowUtc >= _nextImageCheckAtUtc;
                if (pullDue)
                {
                    _nextImageCheckAtUtc = nowUtc.Add(_imageCheckInterval);
                }
            }

            Task<ImageInspectResponse?>? localImageLookup = null;
            if (!pullDue)
            {
                ImageInspectResponse? localImage = await FindLocalImageAsync(imageName, cancellationToken);
                if (localImage is not null)
                {
                    if (string.IsNullOrWhiteSpace(localImage.ID))
                    {
                        throw new InvalidOperationException($"Docker returned no immutable image ID for {imageName}.");
                    }

                    StoreDesiredImage(imageName, localImage.ID);
                    _logger.LogInformation("Image ready: {ImageName} (ID: {ImageId})", imageName, ShortContainerId(localImage.ID));
                    return localImage.ID;
                }

                // A missing local image makes the pull due even within the check interval.
                pullDue = true;
                localImageLookup = Task.FromResult<ImageInspectResponse?>(null);
                lock (_imageStateLock)
                {
                    _nextImageCheckAtUtc = nowUtc.Add(_imageCheckInterval);
                }
            }

            if (pullDue)
            {
                _logger.LogInformation("Checking prefill daemon image: {ImageName}", imageName);
                localImageLookup ??= FindLocalImageAsync(imageName, cancellationToken);
                try
                {
                    var localImage = await localImageLookup;
                    const int maxAttempts = 3;
                    for (var attempt = 1; ; attempt++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            // The tag's current digest is asked for first and the pull runs only when no local
                            // image carries it, so an unchanged image is not pulled again on every check. The
                            // Engine API declares RepoDigests without x-nullable: false, and an image that was
                            // never pulled or pushed has none.
                            if (localImage is not null)
                            {
                                var publishedDigest = await _containerGateway.GetDistributionDigestAsync(imageName, cancellationToken);
                                if (localImage.RepoDigests?.Any(entry => entry.EndsWith("@" + publishedDigest, StringComparison.Ordinal)) == true)
                                {
                                    break;
                                }
                            }

                            await _containerGateway.CreateImageAsync(
                                new ImagesCreateParameters { FromImage = imageName },
                                null,
                                new Progress<JSONMessage>(message =>
                                {
                                    if (!string.IsNullOrEmpty(message.Status)
                                        && (message.Status.Contains("Pulling", StringComparison.Ordinal)
                                            || message.Status.Contains("Downloaded", StringComparison.Ordinal)
                                            || message.Status.Contains("up to date", StringComparison.Ordinal)))
                                    {
                                        _logger.LogInformation("Pull: {Status}", message.Status);
                                    }
                                    if (!string.IsNullOrEmpty(message.ErrorMessage))
                                    {
                                        _logger.LogError("Pull error: {Error}", message.ErrorMessage);
                                    }
                                }),
                                cancellationToken);
                            cancellationToken.ThrowIfCancellationRequested();
                            break;
                        }
                        catch (Exception ex) when (attempt < maxAttempts && IsImagePullTransient(ex))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            _logger.LogDebug(ex,
                                "Prefill image pull failed for {ImageName}; retrying in {DelaySeconds}s (attempt {Attempt}/{MaxAttempts})",
                                imageName, attempt, attempt, maxAttempts);
                            await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // A canceled pull, like one that leaves no image to start from below, is due again on
                    // the next Start rather than after the check interval.
                    if (cancellationToken.IsCancellationRequested)
                    {
                        lock (_imageStateLock) _nextImageCheckAtUtc = nowUtc;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    // Docker already ran out the limit on this image's inspect, so asking again only doubles the wait.
                    if (ex is DockerTimeoutException && !localImageLookup.IsCompletedSuccessfully)
                    {
                        throw;
                    }
                    try
                    {
                        var cached = await _containerGateway.InspectImageAsync(imageName, cancellationToken);
                        if (string.IsNullOrWhiteSpace(cached.ID))
                        {
                            throw new InvalidOperationException($"Docker returned no immutable image ID for {imageName}.");
                        }
                        _logger.LogWarning(ex,
                            "Failed to pull latest image, using cached version: {ImageId}",
                            ShortContainerId(cached.ID));
                        StoreDesiredImage(imageName, cached.ID);
                        return cached.ID;
                    }
                    catch (DockerImageNotFoundException)
                    {
                        // The caller logs the exception thrown below, so this line carries only the reason.
                        _logger.LogError(
                            "Failed to pull image {ImageName} and no cached version is available ({Reason}). The {ServiceName} Prefill feature requires this image.",
                            imageName, ex.Message, ServiceName);
                        lock (_imageStateLock) _nextImageCheckAtUtc = nowUtc;
                        throw ImageDownloadFailed(imageName, ex);
                    }
                }
            }

            ImageInspectResponse image;
            try
            {
                image = await _containerGateway.InspectImageAsync(imageName, cancellationToken);
            }
            catch (DockerImageNotFoundException ex)
            {
                lock (_imageStateLock) _nextImageCheckAtUtc = nowUtc;
                throw ImageDownloadFailed(imageName, ex);
            }
            if (string.IsNullOrWhiteSpace(image.ID))
            {
                throw new InvalidOperationException($"Docker returned no immutable image ID for {imageName}.");
            }

            StoreDesiredImage(imageName, image.ID);
            _logger.LogInformation("Image ready: {ImageName} (ID: {ImageId})", imageName, ShortContainerId(image.ID));
            return image.ID;
        }
        finally
        {
            _imagePullLock.Release();
        }
    }

    private static ServiceUnavailableException ImageDownloadFailed(string imageName, Exception innerException)
    {
        int firstSlash = imageName.IndexOf('/');
        string firstSegment = firstSlash >= 0 ? imageName[..firstSlash] : string.Empty;
        string imageHost = firstSegment.Contains('.', StringComparison.Ordinal)
            || firstSegment.Contains(':', StringComparison.Ordinal)
            || string.Equals(firstSegment, "localhost", StringComparison.OrdinalIgnoreCase)
            ? firstSegment
            : "docker.io";
        return new ServiceUnavailableException(
            $"The prefill image {imageName} could not be downloaded from {imageHost}.",
            innerException)
        {
            StageKey = "errors.prefill.imageDownloadFailed",
            Context = new()
            {
                ["image"] = imageName,
                ["registry"] = imageHost
            }
        };
    }

    private async Task<ImageInspectResponse?> FindLocalImageAsync(string imageName, CancellationToken cancellationToken)
    {
        try
        {
            return await _containerGateway.InspectImageAsync(imageName, cancellationToken);
        }
        catch (DockerImageNotFoundException)
        {
            return null;
        }
    }

    private void StoreDesiredImage(string imageName, string imageId)
    {
        lock (_imageStateLock)
        {
            _desiredImageName = imageName;
            _desiredImageId = imageId;
        }
    }

    internal async Task ReconcilePersistentImageAsync(CancellationToken cancellationToken)
    {
        // Docker was not ready at the start: this check connects it and makes up for that start's work, so nobody
        // has to press Start first.
        bool startWorkOwed;
        lock (_dockerStartWorkSync)
        {
            startWorkOwed = _dockerStartWorkOwed;
        }
        if (startWorkOwed)
        {
            await ConnectDockerAsync(cancellationToken);
            await RunOwedDockerStartWorkAsync(cancellationToken);
        }

        if (!HasPersistentImageWork || !_containerGateway.IsAvailable)
        {
            return;
        }

        try
        {
            // Before the image is asked for, so a registry that does not answer does not hold the container up.
            bool readoptOwed;
            lock (_imageStateLock)
            {
                readoptOwed = _readoptOwed;
            }
            if (readoptOwed)
            {
                await ReadoptPersistentContainersAsync(cancellationToken);
            }

            string? desiredImageId;
            try
            {
                desiredImageId = await EnsureImageExistsAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (GetActivePersistentSession() is not null)
                {
                    _logger.LogWarning(ex,
                        "Persistent {ServiceName} image check failed; the current container remains available",
                        ServiceName);
                }
                else
                {
                    _logger.LogWarning(ex,
                        "Persistent {ServiceName} image check failed; the next image check will try again",
                        ServiceName);
                }
                return;
            }

            if (string.IsNullOrWhiteSpace(desiredImageId))
            {
                return;
            }

            lock (_imageStateLock)
            {
                if (!string.Equals(_desiredImageId, desiredImageId, StringComparison.Ordinal))
                {
                    return;
                }
            }

            await ReconcilePersistentImageAsync(ResolveImageName(), desiredImageId, cancellationToken);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                lock (_imageStateLock)
                {
                    _firstImageCheckOwed = false;
                }
            }
        }
    }

    private async Task ReconcilePersistentImageAsync(
        string configuredImage,
        string desiredImageId,
        CancellationToken cancellationToken)
    {
        await _persistentStartLock.WaitAsync(cancellationToken);
        try
        {
            if (GetPendingImageChange() is not null)
            {
                await ReconcilePersistentImageUnderStartLockAsync(configuredImage, desiredImageId, cancellationToken);
                return;
            }

            if (GetActivePersistentSession() is not null)
            {
                SetRecreateOwed(false);
                await ReconcilePersistentImageUnderStartLockAsync(configuredImage, desiredImageId, cancellationToken);
                return;
            }

            bool recreateOwed;
            lock (_imageStateLock)
            {
                recreateOwed = _recreateOwed;
            }
            if (!recreateOwed)
            {
                return;
            }

            PrefillSession? latestRow = await _sessionService.GetLatestPersistentSessionAsync(Platform);
            if (!ShouldRecreatePersistentContainer(latestRow))
            {
                SetRecreateOwed(false);
                return;
            }

            await RecreatePersistentContainerUnderStartLockAsync(latestRow, targetToRemove: null, desiredImageId, cancellationToken);
            SetRecreateOwed(false);
        }
        finally
        {
            _persistentStartLock.Release();
        }
    }

    private async Task ReconcilePersistentImageUnderStartLockAsync(
        string configuredImage,
        string desiredImageId,
        CancellationToken cancellationToken)
    {
        var pending = GetPendingImageChange();
        if (pending is not null)
        {
            await ResumeImageChangeAsync(pending, cancellationToken);
            return;
        }

        var session = GetActivePersistentSession();
        if (session is null)
        {
            return;
        }

        // A container created before the manager passed the request ceiling keeps the daemon default until it is
        // recreated. The flag comes from the container env, never from the daemon, which may advertise 0 or nothing.
        if (string.Equals(session.ImageId, desiredImageId, StringComparison.Ordinal) && session.EnvHasRequestCeiling)
        {
            lock (session.PrefillLock)
            {
                if (IsSessionLive(session)
                    && string.Equals(session.ImageId, desiredImageId, StringComparison.Ordinal)
                    && string.Equals(ResolveImageName(), configuredImage, StringComparison.Ordinal))
                {
                    session.ConfiguredImage = configuredImage;
                }
            }
            return;
        }

        await TryReplacePersistentImageAsync(session, configuredImage, desiredImageId, cancellationToken);
    }

    private PersistentImageChange? GetPendingImageChange()
    {
        lock (_imageStateLock)
        {
            return _pendingImageChange;
        }
    }

    private void SetPendingImageChange(PersistentImageChange change)
    {
        lock (_imageStateLock)
        {
            _pendingImageChange = change;
        }
    }

    private void ClearPendingImageChange(PersistentImageChange change)
    {
        lock (_imageStateLock)
        {
            if (ReferenceEquals(_pendingImageChange, change))
            {
                _pendingImageChange = null;
            }
        }
    }

    private bool CanReplacePersistentImage(DaemonSession session, IDaemonClient client)
    {
        return IsSessionLive(session)
            && ReferenceEquals(session.Client, client)
            && session.IsPersistent
            && session.Status == DaemonSessionStatus.Active
            && !_stopping
            && !session.CancellationTokenSource.IsCancellationRequested
            && !session.AdmissionClosed
            && !session.Recovering
            && session.Runs.Values.All(run => !run.IsActive && !run.AdmissionPending)
            && session.PendingLoginChallenge is null
            && session.LoginOperationId is null
            && session.AuthState != DaemonAuthState.LoggingIn
            && session.LoginSettled
            && !session.SuppressLoginChallengePublication
            // A sign-in cancel still waiting for the daemon decides whether the sign-in ended; the container stays until it does.
            && !session.LoginCanceling;
    }

    private async Task TryReplacePersistentImageAsync(
        DaemonSession session,
        string configuredImage,
        string desiredImageId,
        CancellationToken cancellationToken)
    {
        if (!PersistentChangeGate.TryEnterChange(out var gateLease) || gateLease is null)
        {
            return;
        }

        var loginLease = false;
        var recoveryLease = false;
        var admissionClaimed = false;
        var client = session.Client;
        try
        {
            loginLease = session.LoginLock.Wait(0, cancellationToken);
            if (!loginLease) return;
            recoveryLease = session.RecoveryWork.Wait(0, cancellationToken);
            if (!recoveryLease) return;

            lock (session.PrefillLock)
            {
                if (!CanReplacePersistentImage(session, client))
                {
                    return;
                }
                session.AdmissionClosed = true;
                admissionClaimed = true;
            }

            var status = await client.GetStatusAsync(cancellationToken);
            var inspect = await _containerGateway.InspectContainerAsync(session.ContainerId, cancellationToken);
            lock (session.PrefillLock)
            {
                var sameGeneration = status?.SupportsConcurrentPrefill == true
                    && session.Capabilities?.SupportsConcurrentPrefill == true
                    && string.Equals(status.DaemonInstanceId, session.Capabilities.DaemonInstanceId, StringComparison.Ordinal)
                    && status.ActiveOperations is { Count: 0 };
                var sameImageDecision = string.Equals(ResolveImageName(), configuredImage, StringComparison.Ordinal)
                    && string.Equals(session.ConfiguredImage, configuredImage, StringComparison.Ordinal)
                    && string.Equals(inspect.Image, session.ImageId, StringComparison.Ordinal)
                    && (!string.Equals(inspect.Image, desiredImageId, StringComparison.Ordinal)
                        || GetEnvValue(inspect.Config?.Env ?? new List<string>(), "PREFILL_MAX_REQUESTS")
                            != DaemonStatus.RequestCeiling.ToString(CultureInfo.InvariantCulture));
                if (!admissionClaimed
                    || !IsSessionLive(session)
                    || !ReferenceEquals(session.Client, client)
                    || session.Status != DaemonSessionStatus.Active
                    || _stopping
                    || session.CancellationTokenSource.IsCancellationRequested
                    || session.Recovering
                    || session.Runs.Values.Any(run => run.IsActive || run.AdmissionPending)
                    || session.PendingLoginChallenge is not null
                    || session.LoginOperationId is not null
                    || session.AuthState == DaemonAuthState.LoggingIn
                    || !session.LoginSettled
                    || session.LoginCanceling
                    || !sameGeneration
                    || !sameImageDecision)
                {
                    session.AdmissionClosed = false;
                    admissionClaimed = false;
                    return;
                }
            }

            var change = new PersistentImageChange
            {
                Session = session,
                ContainerId = session.ContainerId,
                ConfiguredImage = configuredImage,
                DesiredImageId = desiredImageId,
                ExpiresAt = session.ExpiresAt,
                LastLoginAt = session.LastLoginAt,
                Authenticated = session.AuthState == DaemonAuthState.Authenticated,
                SigningInAgain = session.SignInAgainAfterDrop is { IsCompleted: false },
                NeedsRelogin = session.NeedsRelogin,
                SettingsOnly = string.Equals(inspect.Image, desiredImageId, StringComparison.Ordinal)
            };

            var termination = TryStartImageTermination(change);
            if (!termination.Claimed)
            {
                lock (session.PrefillLock)
                {
                    if (IsSessionLive(session) && ReferenceEquals(session.Client, client) && session.AdmissionClosed)
                    {
                        session.AdmissionClosed = false;
                    }
                }
                admissionClaimed = false;
                return;
            }

            SetPendingImageChange(change);
            admissionClaimed = false;
            session.RecoveryWork.Release();
            recoveryLease = false;
            session.LoginLock.Release();
            loginLease = false;
            await gateLease.DisposeAsync();
            gateLease = null;

            await termination.Work;
            await ResumeImageChangeAsync(change, cancellationToken);
        }
        finally
        {
            if (admissionClaimed)
            {
                lock (session.PrefillLock)
                {
                    if (IsSessionLive(session) && ReferenceEquals(session.Client, client) && session.AdmissionClosed)
                    {
                        session.AdmissionClosed = false;
                    }
                }
            }
            if (recoveryLease) session.RecoveryWork.Release();
            if (loginLease) session.LoginLock.Release();
            if (gateLease is not null) await gateLease.DisposeAsync();
        }
    }

    private async Task ResumeImageChangeAsync(PersistentImageChange change, CancellationToken cancellationToken)
    {
        if (change.Canceled)
        {
            // A person's Stop that Docker could not finish is finished here; the change stores no person.
            await CancelPendingImageChangeAsync(change, terminatedBy: "system", cancellationToken);
            return;
        }

        if (!change.ContainerRemoved)
        {
            var termination = TryStartImageTermination(change);
            if (!termination.Claimed)
            {
                return;
            }
            await termination.Work;
        }

        DaemonSession? successor = null;
        if (!string.IsNullOrEmpty(change.CreatedSessionId))
        {
            successor = GetSession(change.CreatedSessionId);
        }

        if (successor is null)
        {
            try
            {
                successor = await CreateSessionCoreAsync(
                    ScheduledPrefillConstants.DeriveSystemUserId(),
                    ipAddress: null,
                    userAgent: null,
                    SessionType.Admin,
                    isPersistent: true,
                    reuseExistingSession: true,
                    persistentExpiresAtOverrideUtc: change.ExpiresAt,
                    involuntaryRecreate: false,
                    cancellationToken,
                    persistentContainerCreated: async (sessionId, containerId, containerName) =>
                    {
                        var reusedAttempt = string.Equals(sessionId, change.CreatedSessionId, StringComparison.Ordinal);
                        change.CreatedSessionId = sessionId;
                        change.CreatedContainerId = containerId;
                        // The row is written with the stored expiry and sign-in time before the new daemon connects, so a restart
                        // before it registers re-adopts the container as a reconnect, and outside KillOnRestart
                        // that re-adopt signs the new daemon in from the saved login while the date is ahead. An attempt
                        // that reuses the earlier attempt's id finds that row, whose sign-in time came from the same change.
                        if (reusedAttempt)
                        {
                            await _sessionService.ReactivateSessionAsync(
                                sessionId,
                                ScheduledPrefillConstants.DeriveSystemUserId(),
                                containerId,
                                containerName,
                                change.ExpiresAt,
                                ServiceName);
                        }
                        else
                        {
                            await _sessionService.CreateSessionAsync(
                                sessionId,
                                ScheduledPrefillConstants.DeriveSystemUserId(),
                                containerId,
                                containerName,
                                change.ExpiresAt,
                                change.LastLoginAt,
                                ServiceName);
                        }
                        // A person's Cancel of the old session's sign-in, and a log-off of its container, are stored on
                        // the new row too, so a restart before the new daemon registers keeps the new container signed out.
                        bool canceled;
                        bool loggedInWhileCanceled;
                        bool signedOut;
                        lock (change.Session.PrefillLock)
                        {
                            canceled = change.Session.LoginCanceledByPerson;
                            loggedInWhileCanceled = change.Session.LoggedInWhilePersonCanceled;
                            signedOut = change.Session.SignedOut;
                        }
                        if (canceled || signedOut)
                        {
                            await _sessionService.SetLoginStateAsync(sessionId, canceled, loggedInWhileCanceled, signedOut,
                                change.LastLoginAt, change.ExpiresAt);
                        }
                    },
                    imageChange: change,
                    resolvedImageId: change.DesiredImageId,
                    persistentLastLoginAtUtc: change.LastLoginAt);
            }
            catch (Exception)
            {
                // The old container is gone, so its row no longer reads Active while the update waits for the next
                // pass. Orphaned keeps the login for that pass, and a person's Stop still ends it.
                if (!change.OldSessionRetired)
                {
                    try
                    {
                        await _sessionService.MarkOrphanedAsync(change.Session.Id);
                    }
                    catch (Exception ex)
                    {
                        // The create's own failure is the answer; the next pass ends the row when it succeeds.
                        _logger.LogWarning(ex, "Could not mark the replaced {ServiceName} session {SessionId} as orphaned",
                            ServiceName, change.Session.Id);
                    }
                }
                throw;
            }
        }

        change.CreatedSessionId = successor.Id;
        change.CreatedContainerId = successor.ContainerId;
        if (!change.OldSessionRetired)
        {
            var reason = change.SettingsOnly
                ? "Persistent container restarted to apply new settings"
                : "Persistent container image updated";
            var reasonKey = change.SettingsOnly ? SettingsUpdatedReasonKey : ImageUpdatedReasonKey;
            // An earlier pass that failed left the old row Orphaned.
            await _sessionService.TerminateSessionAsync(
                change.Session.Id,
                reason,
                terminatedBy: "system",
                replaceOrphaned: true);
            // The owner's tabs get SessionEnded just below, so only the account holders need this copy.
            await NotifySessionAdminsAsync(
                change.Session,
                EventSessionTerminated,
                new { sessionId = change.Session.Id, reason });
            string[] subscribers;
            lock (change.Session.PrefillLock) subscribers = change.Session.SubscribedConnections.ToArray();
            foreach (var connection in subscribers)
            {
                await SendToClientAsync(
                    connection,
                    EventSessionEnded,
                    new { sessionId = change.Session.Id, reason, reasonKey });
            }
            change.OldSessionRetired = true;
        }
        ClearPendingImageChange(change);
    }

    private async Task CancelPendingImageChangeAsync(
        PersistentImageChange change,
        string? terminatedBy,
        CancellationToken cancellationToken)
    {
        change.Canceled = true;
        // The person's Stop is recorded before Docker is asked, so a failed removal followed by a restart
        // does not bring the container back.
        if (!change.OldSessionRetired)
        {
            // A canceled or failed pass left the old row Orphaned.
            await _sessionService.TerminateSessionAsync(
                change.Session.Id,
                "Persistent session stopped",
                terminatedBy,
                replaceOrphaned: true);
        }
        var successor = string.IsNullOrEmpty(change.CreatedSessionId) ? null : GetSession(change.CreatedSessionId);
        if (successor is null)
        {
            // The new container's row ends with this Stop too, so neither a restart nor a FullPersistence
            // recreate brings it back with the login. It reads Orphaned when the attempt it names was
            // replaced and the next create failed before writing its own row.
            if (!string.IsNullOrEmpty(change.CreatedSessionId))
            {
                await _sessionService.TerminateSessionAsync(
                    change.CreatedSessionId,
                    "Persistent session stopped",
                    terminatedBy,
                    replaceOrphaned: true);
            }

            if (!change.ContainerRemoved)
            {
                await TryBestEffortLogoutAsync(change.Session, "pending image update canceled by explicit stop");
            }

            // The image teardown removes the old container and, on success, releases the old client and its
            // teardown entry.
            if (!change.ContainerRemoved)
            {
                await TryStartImageTermination(change).Work;
            }

            if (!string.IsNullOrEmpty(change.CreatedContainerId))
            {
                var removal = await RemoveContainerForceAsync(change.CreatedContainerId, cancellationToken);
                if (removal == ContainerRemovalOutcome.RemovalInProgress)
                {
                    throw ContainerRemovalFailure();
                }
            }

            if (!change.ContainerRemoved)
            {
                throw ContainerRemovalFailure();
            }

            // The volume of a service without a login holds only its record of finished games, which a Stop keeps.
            if (Platform.RequiresLogin())
            {
                PersistentVolumeClearResult volumeResult = await ClearPersistentAuthVolumeAsync(cancellationToken);
                if (volumeResult == PersistentVolumeClearResult.DockerUnavailable)
                {
                    throw new ServiceUnavailableException("Docker did not answer while clearing the persistent login volume.")
                    {
                        StageKey = "errors.prefill.dockerUnavailable"
                    };
                }
                if (volumeResult == PersistentVolumeClearResult.InUse)
                {
                    throw new InvalidOperationException("The persistent login volume could not be cleared while canceling the pending image update.");
                }
            }
        }

        if (!change.OldSessionRetired)
        {
            await NotifySessionAdminsAsync(
                change.Session,
                EventSessionTerminated,
                new { sessionId = change.Session.Id, reason = "Persistent session stopped" });
            change.OldSessionRetired = true;
        }
        ClearPendingImageChange(change);
    }
}
