// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Infrastructure.Utilities;
using System.Net;
using LancacheManager.Controllers.Base;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for client group management
/// Handles CRUD operations for client groups and member management
/// </summary>
[ApiController]
[Route("api/client-groups")]
// Every action but the list read carries the AccountHolder policy itself; the list answers a guest
// while the guest nickname switch is on, which a policy on the class could not allow.
[Authorize]
public class ClientGroupsController : CrudControllerBase<ClientGroup, ClientGroupDto, CreateClientGroupRequest, UpdateClientGroupRequest, long>
{
    private readonly IClientGroupsService _clientGroupsRepository;
    private readonly IDashboardBatchService _dashboardBatchService;

    // Held from the stamp check to the write it guards, so two saves started from the same copy
    // cannot both pass the check; the second reads the stamp the first wrote and is turned down.
    // Create and delete take it too, because both write member rows. Each write starts its push under it
    // and never waits for the push to end, so group events start in the order their writes were stored;
    // a database reset starts its clear under it for the same reason.
    internal static readonly SemaphoreSlim _stampedWriteLock = new(1, 1);

    protected override string ResourceName => "Client group";

    public ClientGroupsController(
        IClientGroupsService clientGroupsRepository,
        ISignalRNotificationService notifications,
        ILogger<ClientGroupsController> logger,
        IDashboardBatchService dashboardBatchService)
        : base(clientGroupsRepository, notifications, logger)
    {
        _clientGroupsRepository = clientGroupsRepository;
        _dashboardBatchService = dashboardBatchService;
    }

    // ===== Abstract Method Implementations =====

    protected override ClientGroupDto ToDto(ClientGroup group) => group.ToDto();

    protected override ClientGroup FromCreateRequest(CreateClientGroupRequest request)
    {
        return new ClientGroup
        {
            Nickname = request.Nickname.Trim(),
            Description = request.Description?.Trim(),
            SeparateMemberRows = request.SeparateMemberRows
        };
    }

    protected override void ApplyUpdate(ClientGroup entity, UpdateClientGroupRequest request)
    {
        entity.Nickname = request.Nickname.Trim();
        entity.Description = request.Description?.Trim();
        entity.SeparateMemberRows = request.SeparateMemberRows!.Value;
    }

    /// <summary>
    /// Validates a client-group create request against the database.
    /// </summary>
    /// <remarks>
    /// Basic validation (required fields, format) is handled by FluentValidation.
    /// This method handles business logic validation that requires database access.
    /// </remarks>
    protected override async Task ValidateCreateAsync(CreateClientGroupRequest request)
    {
        // Basic validation is handled automatically by FluentValidation (see CreateClientGroupRequestValidator)
        // Check for duplicate nickname (business logic validation)
        ClientGroup? existing = await _clientGroupsRepository.GetByNicknameAsync(request.Nickname);
        if (existing != null)
        {
            throw new ValidationException("A client group with this nickname already exists")
            {
                StageKey = "errors.clientGroups.nicknameTaken"
            };
        }
    }

    /// <summary>
    /// Validates a client-group update request against the database.
    /// </summary>
    /// <remarks>
    /// Basic validation (required fields, format) is handled by FluentValidation.
    /// This method handles business logic validation that requires database access.
    /// </remarks>
    protected override async Task ValidateUpdateAsync(long id, UpdateClientGroupRequest request, ClientGroup existingEntity)
    {
        // Basic validation is handled automatically by FluentValidation (see UpdateClientGroupRequestValidator)
        // Check for duplicate nickname (excluding self) - business logic validation
        ClientGroup? duplicate = await _clientGroupsRepository.GetByNicknameAsync(request.Nickname);
        if (duplicate != null && duplicate.Id != id)
        {
            throw new ValidationException("A client group with this nickname already exists")
            {
                StageKey = "errors.clientGroups.nicknameTaken"
            };
        }
    }

    // ===== SignalR Notifications =====

    // Membership and nicknames decide how client stats rows are built in every time range, so
    // every group write expires the whole dashboard batch BEFORE it answers - otherwise a read
    // made on the answer, or the refetch the event triggers, is served the old client rows.

    // Each hook runs under _stampedWriteLock, so it starts its push rather than waiting for it.
    // Every open page hears these events, a guest's too, so they name the group by its id alone.

    protected override Task OnCreatedAsync(ClientGroup entity, ClientGroupDto dto)
    {
        _dashboardBatchService.InvalidateAllCache();
        PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.ClientGroupCreated, entity.Id));
        return Task.CompletedTask;
    }

    protected override Task OnUpdatedAsync(ClientGroup entity, ClientGroupDto dto)
    {
        _dashboardBatchService.InvalidateAllCache();
        PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.ClientGroupUpdated, entity.Id));
        return Task.CompletedTask;
    }

    protected override Task OnDeletedAsync(long id)
    {
        _dashboardBatchService.InvalidateAllCache();
        PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.ClientGroupDeleted, id));
        return Task.CompletedTask;
    }

    // ===== Override Create to return Created with location =====

    /// <summary>
    /// Creates a client group, optionally assigning initial addresses to it.
    /// </summary>
    /// <remarks>
    /// An address that could not be taken (already owned by another group, or not a valid
    /// address) is named in <see cref="CreateClientGroupResponse.RejectedIps"/> rather than
    /// silently dropped; if none of the requested addresses could be taken, the group is not created.
    /// </remarks>
    [HttpPost]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(CreateClientGroupResponse), StatusCodes.Status201Created)]
    public override async Task<IActionResult> CreateAsync([FromBody] CreateClientGroupRequest request)
    {
        // The initial addresses are a member save, so a member save of another group taking the same
        // address at the same moment would otherwise fail this create on the unique address index.
        // The create takes no request token: a disconnect once the save started would otherwise leave a
        // stored group without its push.
        await _stampedWriteLock.WaitAsync(CancellationToken.None);
        try
        {
            await ValidateCreateAsync(request);

            ClientGroup entity = FromCreateRequest(request);

            // The addresses no other group holds go into the group's own save, so a save that fails leaves
            // no group behind whose nickname would refuse the next try. Under the lock they stay free
            // until then.
            List<string> requestedIps = ClientIpList.Normalize(request.InitialIps, out _);
            if (requestedIps.Count > 0)
            {
                Dictionary<string, ClientGroupAssignment> assignedIps =
                    await _clientGroupsRepository.GetIpMappingAsync(CancellationToken.None);
                foreach (string ip in requestedIps.Where(ip => !assignedIps.ContainsKey(ip)))
                {
                    entity.Members.Add(new ClientGroupMember { ClientIp = ip, AddedAtUtc = DateTime.UtcNow });
                }
            }

            // An address the caller asked for that the group does not get is already named by another
            // group, or it was not an address. Naming it here is what stops a group being created with
            // fewer addresses than the user chose while the response reads as a clean success.
            List<string> rejectedIps = RejectedInitialIps(request.InitialIps, entity.Members.Select(m => m.ClientIp).ToList());

            // Not one of the addresses the caller chose could be taken, so a stored group would leave a
            // nickname holding nothing they asked for behind a response that reads as a success. Nothing
            // is saved, and the addresses that blocked it are named. A create that asked for no addresses
            // is a different thing and still succeeds.
            if (rejectedIps.Count > 0 && entity.Members.Count == 0)
            {
                _logger.LogWarning(
                    "Did not create {Resource} {Nickname}: none of the {Count} requested addresses could be taken",
                    ResourceName, entity.Nickname, rejectedIps.Count);

                return Conflict(new RejectedClientIpsResponse
                {
                    Error = RejectedClientIpsResponse.ErrorCode,
                    RejectedIps = rejectedIps
                });
            }

            ClientGroup created = await _repository.CreateAsync(entity, CancellationToken.None);
            ClientGroupDto dto = ToDto(created);

            await OnCreatedAsync(created, dto);

            _logger.LogInformation("Created {Resource}: {Id}", ResourceName, created.Id);

            var response = new CreateClientGroupResponse
            {
                Id = dto.Id,
                Nickname = dto.Nickname,
                Description = dto.Description,
                SeparateMemberRows = dto.SeparateMemberRows,
                CreatedAtUtc = dto.CreatedAtUtc,
                UpdatedAtUtc = dto.UpdatedAtUtc,
                MemberIps = dto.MemberIps,
                RejectedIps = rejectedIps
            };

            return Created($"/api/client-groups/{created.Id}", response);
        }
        finally
        {
            _stampedWriteLock.Release();
        }
    }

    // ===== Custom Endpoints (not part of standard CRUD) =====

    /// <summary>
    /// Replace every IP in a client group with the full list the caller supplies
    /// </summary>
    /// <remarks>
    /// Basic per-item format validation is handled automatically by FluentValidation (see
    /// SetMembersRequestValidator). This method normalizes the list a second time so it can name the
    /// entries it turned down instead of failing the whole save on one of them.
    /// </remarks>
    [HttpPut("{id:long}/members")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(SetMembersResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> SetMembersAsync(long id, [FromBody] SetMembersRequest request)
    {
        await _stampedWriteLock.WaitAsync();
        try
        {
            ClientGroup group = await _clientGroupsRepository.GetByIdOrThrowAsync(id, ResourceName);

            // The list is the whole membership, so saving one built from a copy someone else has since
            // changed erases their change with nothing to show for it. Handing the group back as it now
            // stands lets the caller start again from the current addresses without asking twice. A
            // caller that sends no stamp is not tracking the version and saves as before.
            // A group that has never been edited may carry no stamp, so it is compared by its creation time.
            if (request.ExpectedUpdatedAtUtc is { } expectedUpdatedAt && !(group.UpdatedAtUtc ?? group.CreatedAtUtc).IsUnchangedSince(expectedUpdatedAt))
            {
                return Conflict(new ClientGroupChangedResponse
                {
                    Error = ClientGroupChangedResponse.ErrorCode,
                    CurrentGroup = ToDto(group)
                });
            }

            var desiredIps = ClientIpList.Normalize(request.ClientIps, out var invalidIps);
            if (invalidIps.Count > 0)
            {
                return BadRequest(new InvalidClientIpsResponse
                {
                    Error = "One or more addresses are not valid. Please correct them and try again.",
                    StageKey = "errors.clientGroups.invalidAddresses",
                    InvalidIps = invalidIps
                });
            }

            List<string> rejectedIps = await _clientGroupsRepository.SetMembersAsync(id, desiredIps);

            ClientGroup? updated = await _clientGroupsRepository.GetByIdAsync(id);
            if (updated is null)
            {
                // A delete that landed between the save and this re-read leaves nothing to report,
                // and a 500 would hide an outcome the caller can act on.
                return NotFound();
            }

            var dto = ToDto(updated);

            // Membership decides how client stats rows are built in every time range, not just the live
            // one, so the whole dashboard batch expires before the answer, and this goes out as a group update.
            _dashboardBatchService.InvalidateAllCache();
            PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.ClientGroupUpdated, id));

            return Ok(new SetMembersResponse { Group = dto, RejectedIps = rejectedIps });
        }
        finally
        {
            _stampedWriteLock.Release();
        }
    }

    /// <summary>
    /// Returns the full IP-address-to-group mapping in one call.
    /// </summary>
    /// <remarks>
    /// For callers that need to resolve many addresses at once (client stats, dashboard batch)
    /// without a lookup per address. Has no UI caller of its own; it exists as a bulk-lookup API
    /// for scripted or external use.
    /// </remarks>
    [HttpGet("mapping")]
    [Authorize(Policy = "AccountHolder", Roles = "admin")]
    [ProducesResponseType(typeof(Dictionary<string, ClientGroupAssignment>), StatusCodes.Status200OK)]
    public async Task<ActionResult<Dictionary<string, ClientGroupAssignment>>> GetMappingAsync(CancellationToken cancellationToken = default)
    {
        Dictionary<string, ClientGroupAssignment> mapping = await _clientGroupsRepository.GetIpMappingAsync(cancellationToken);
        return Ok(mapping);
    }

    /// <summary>
    /// Lists every client group. An account holder always gets it; a guest gets it only while the
    /// guest nickname switch is on, because the list is what labels clients with nicknames.
    /// </summary>
    /// <remarks>
    /// Everybody but an administrator gets it without the notes, without the addresses of Hidden
    /// clients, and without a nickname that has only such addresses.
    /// </remarks>
    [HttpGet]
    public override async Task<IActionResult> GetAllAsync(CancellationToken cancellationToken = default)
    {
        // Read through the services rather than the constructor, which tests build with four arguments.
        var services = HttpContext.RequestServices;
        // The AccountHolder policy itself decides, so this read answers every caller it answered
        // before in every sign-in mode.
        var accountHolder = (await services.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(User, "AccountHolder")).Succeeded;
        IStateService state = services.GetRequiredService<IStateService>();
        if (!accountHolder && !state.GetState().DefaultGuestShowClientNicknames)
        {
            return Forbid();
        }

        if (HttpContext.GetUserSession()?.SessionType == SessionType.Admin)
        {
            return await base.GetAllAsync(cancellationToken);
        }

        List<string> hiddenClientIps = state.GetHiddenClientIps();
        List<ClientGroup> groups = await _clientGroupsRepository.GetAllAsync(cancellationToken);
        var shown = new List<ClientGroupDto>();
        foreach (ClientGroup group in groups)
        {
            ClientGroupDto answer = ToDto(group);
            answer.Description = null;
            // A nickname nobody gave an address yet names no Hidden client, so it stays.
            if (answer.MemberIps.RemoveAll(hiddenClientIps.Contains) == 0 || answer.MemberIps.Count > 0)
            {
                shown.Add(answer);
            }
        }

        return Ok(shown);
    }

    [HttpGet("{id}")]
    [Authorize(Policy = "AccountHolder", Roles = "admin")]
    public override Task<IActionResult> GetByIdAsync(long id, CancellationToken cancellationToken = default)
        => base.GetByIdAsync(id, cancellationToken);

    /// <summary>
    /// Updates a client group's fields (nickname, description, row-display setting).
    /// </summary>
    /// <remarks>
    /// Membership is not touched here; addresses are managed separately through
    /// <see cref="SetMembersAsync"/>. A request carrying <c>ExpectedUpdatedAtUtc</c> that no
    /// longer matches the stored group is rejected with the group as it now stands, so a caller
    /// editing a stale copy does not silently overwrite someone else's change.
    /// </remarks>
    [HttpPut("{id}")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(typeof(ClientGroupDto), StatusCodes.Status200OK)]
    public override async Task<IActionResult> UpdateAsync(long id, [FromBody] UpdateClientGroupRequest request)
    {
        await _stampedWriteLock.WaitAsync();
        try
        {
            ClientGroup group = await _clientGroupsRepository.GetByIdOrThrowAsync(id, ResourceName);

            // An edit session writes the fields before it writes the addresses, and this write moves the
            // stamp, so a stamp checked only on the address save can never see anything but what this
            // write just produced. Checking it here, at the first write, is what lets it be compared
            // against the copy the editor started from. Handing the group back as it now stands lets the
            // caller start again from it without asking twice, and a caller that sends no stamp is not
            // tracking the version and writes as before.
            if (request.ExpectedUpdatedAtUtc is { } expectedUpdatedAt && !(group.UpdatedAtUtc ?? group.CreatedAtUtc).IsUnchangedSince(expectedUpdatedAt))
            {
                return Conflict(new ClientGroupChangedResponse
                {
                    Error = ClientGroupChangedResponse.ErrorCode,
                    CurrentGroup = ToDto(group)
                });
            }

            return await base.UpdateAsync(id, request);
        }
        finally
        {
            _stampedWriteLock.Release();
        }
    }

    /// <summary>
    /// Deletes a client group.
    /// </summary>
    /// <remarks>
    /// Member addresses are not deleted; they simply stop being assigned to a group and revert to
    /// reporting individually.
    /// </remarks>
    [HttpDelete("{id}")]
    [Authorize(Policy = "AccountHolder")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public override async Task<IActionResult> DeleteAsync(long id)
    {
        // The delete takes the group's member rows with it, so a member save between its read and its
        // write would otherwise save onto a group that is gone and fail with a 500.
        await _stampedWriteLock.WaitAsync();
        try
        {
            return await base.DeleteAsync(id);
        }
        finally
        {
            _stampedWriteLock.Release();
        }
    }

    // ===== Address list handling =====

    /// <summary>
    /// The addresses a create request asked for that the new group does not hold, whatever the reason.
    /// </summary>
    private static List<string> RejectedInitialIps(IEnumerable<string>? initialIps, List<string> memberIps)
    {
        if (initialIps == null)
        {
            return new List<string>();
        }

        var applied = memberIps.ToHashSet(StringComparer.Ordinal);

        return initialIps
            .Select(ip => ip?.Trim())
            .Where(ip => !string.IsNullOrWhiteSpace(ip))
            .Select(ip => IPAddress.TryParse(ip, out var parsed) ? parsed.ToString() : ip!)
            .Distinct(StringComparer.Ordinal)
            .Where(ip => !applied.Contains(ip))
            .ToList();
    }
}
