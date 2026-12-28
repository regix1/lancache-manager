// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Services;

public abstract partial class PrefillDaemonServiceBase
{
    private readonly object _startsSync = new();
    private readonly List<SessionStart> _starts = new();

    internal SessionStart BeginStart(Guid userId)
    {
        var start = new SessionStart { UserId = userId };
        lock (_startsSync)
        {
            _starts.Add(start);
        }

        return start;
    }

    internal void EndStart(SessionStart start)
    {
        lock (_startsSync)
        {
            _starts.Remove(start);
        }
    }

    internal void SetStartStep(Guid userId, SessionStartStep step)
    {
        lock (_startsSync)
        {
            SessionStart? start = _starts.FirstOrDefault(entry => entry.UserId == userId);
            if (start is not null)
            {
                start.Step = step;
            }
        }
    }

    internal (SessionStartStep? Step, long? DownloadedBytes) GetStart(Guid userId)
    {
        long? downloadedBytes = DownloadedBytes;
        lock (_startsSync)
        {
            SessionStart? start = _starts.FirstOrDefault(entry => entry.UserId == userId);
            if (start is null)
            {
                return (null, downloadedBytes);
            }

            SessionStartStep step = start.Step == SessionStartStep.Preparing && downloadedBytes is not null
                ? SessionStartStep.DownloadingImage
                : start.Step;
            return (step, downloadedBytes);
        }
    }
}
