// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Fixtures;

// self-test-allowlist: CT05 CT05Fixture.AllowlistedWriteAsync
// self-test-allowlist: CT05 CT05Fixture.AllowlistedWithTokenAsync
public class CT05Fixture : ControllerBase
{
    [HttpGet("good")]
    public async Task<IActionResult> GoodActionAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(1, cancellationToken);
        return Ok();
    }

    [HttpGet("sync")]
    public IActionResult GoodSyncAction()
    {
        return Ok();
    }

    [HttpPost("write")]
    public async Task<IActionResult> AllowlistedWriteAsync()
    {
        await Task.Yield();
        return Ok();
    }

    [HttpPost("bad-allowlisted-with-token")]
    public async Task<IActionResult> AllowlistedWithTokenAsync(CancellationToken cancellationToken) // expect: CT05
    {
        await Task.Delay(1, cancellationToken);
        return Ok();
    }

    [HttpGet("missing")]
    public async Task<IActionResult> BadMissingTokenAsync() // expect: CT05
    {
        await Task.Yield();
        return Ok();
    }

    [HttpGet("request-aborted")]
    public async Task<IActionResult> BadRequestAbortedAsync(CancellationToken cancellationToken)
    {
        CancellationToken aborted = HttpContext.RequestAborted; // expect: CT05
        await Task.Delay(1, cancellationToken);
        _ = aborted;
        return Ok();
    }

    public static void GoodRequestAbortedWrite(DefaultHttpContext httpContext, CancellationToken cancellationToken)
    {
        httpContext.RequestAborted = cancellationToken;
    }
}
