// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Trash2 } from 'lucide-react';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { Alert } from '@components/ui/Alert';
import ApiService from '@services/api.service';
import { isAccountHolder } from '@services/auth.service';
import { useErrorHandler } from '@hooks/useErrorHandler';
import { useHeldValue } from '@hooks/useHeldValue';
import { changeFailure } from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import { type Session, deviceTitle, sessionName } from './types';

interface SessionDialogsProps {
  revoking: Session | null;
  onRevokeClose: () => void;
  deleting: Session | null;
  onDeleteClose: () => void;
  onSessionsChange: () => void;
}

// Rendered by the page at all times, so a dialog keeps its subject and its fade when the session it
// names leaves the active list while the request is out.
const SessionDialogs: React.FC<SessionDialogsProps> = ({
  revoking,
  onRevokeClose,
  deleting,
  onDeleteClose,
  onSessionsChange
}) => {
  const { t } = useTranslation();
  const { notifyError } = useErrorHandler();
  const [revokeInFlight, setRevokeInFlight] = useState(false);
  const [deleteInFlight, setDeleteInFlight] = useState(false);
  const shownRevoking = useHeldValue(revoking);
  const shownDeleting = useHeldValue(deleting);
  const [revokeError, setRevokeError] = useState<ChangeFailure | null>(null);
  const [deleteError, setDeleteError] = useState<ChangeFailure | null>(null);

  // A new opening starts without the failure of the last one, which stays drawn through its fade.
  const [revokeOpen, setRevokeOpen] = useState(false);
  if ((revoking !== null) !== revokeOpen) {
    setRevokeOpen(revoking !== null);
    if (revoking !== null) setRevokeError(null);
  }
  const [deleteOpen, setDeleteOpen] = useState(false);
  if ((deleting !== null) !== deleteOpen) {
    setDeleteOpen(deleting !== null);
    if (deleting !== null) setDeleteError(null);
  }

  // A failed request keeps the dialog open with its confirm button, so the admin can try again. The
  // open dialog shows the reason, so a popup would repeat it.
  const confirmRevokeSession = async (): Promise<void> => {
    if (!revoking || revokeInFlight) return;
    try {
      setRevokeInFlight(true);
      await ApiService.revokeSession(revoking.id);
      onSessionsChange();
      onRevokeClose();
    } catch (err: unknown) {
      const title = t('activeSessions.errors.revokeSession');
      setRevokeError(failedWith(changeFailure(title, err)));
      notifyError(title, err, { silent: true, logLabel: 'Failed to revoke session' });
    } finally {
      setRevokeInFlight(false);
    }
  };

  const confirmDeleteSession = async (): Promise<void> => {
    if (!deleting || deleteInFlight) return;
    try {
      setDeleteInFlight(true);
      await ApiService.deleteSession(deleting.id);
      onSessionsChange();
      onDeleteClose();
    } catch (err: unknown) {
      const title = t('activeSessions.errors.deleteSession');
      setDeleteError(failedWith(changeFailure(title, err)));
      notifyError(title, err, { silent: true, logLabel: 'Failed to delete session' });
    } finally {
      setDeleteInFlight(false);
    }
  };

  return (
    <>
      <ConfirmationModal
        opened={revoking !== null}
        onClose={onRevokeClose}
        onConfirm={confirmRevokeSession}
        title={t('activeSessions.revokeModal.title')}
        confirmLabel={t('activeSessions.revokeModal.confirm')}
        confirmColor="orange"
        loading={revokeInFlight}
      >
        <p className="text-themed-secondary">
          {t('activeSessions.revokeModal.message', {
            type:
              shownRevoking && isAccountHolder(shownRevoking.sessionType ?? null)
                ? t('activeSessions.sessionTypes.accountSession')
                : t('activeSessions.sessionTypes.guestSession')
          })}
        </p>

        {shownRevoking && (
          <div className="mgmt-panel">
            <p className="text-sm text-themed-primary font-medium">
              {sessionName(shownRevoking, t)}
            </p>
            <p className="text-xs text-themed-muted">{deviceTitle(shownRevoking.userAgent, t)}</p>
            <p className="text-xs text-themed-muted font-mono">
              {t('activeSessions.labels.sessionIdWithValue', { id: shownRevoking.id })}
            </p>
          </div>
        )}

        <Alert color="warning" icon={null}>
          <p className="text-sm">{t('activeSessions.revokeModal.summary')}</p>
        </Alert>
        {revokeError !== null && (
          <Alert key={revokeError.attempt} color="error" icon={null} title={revokeError.title}>
            {revokeError.text}
          </Alert>
        )}
      </ConfirmationModal>

      {/* A red trash separates the permanent delete from the revoke above, which only ends the
          session and keeps its history. */}
      <ConfirmationModal
        opened={deleting !== null}
        onClose={onDeleteClose}
        onConfirm={confirmDeleteSession}
        title={t('activeSessions.deleteModal.title')}
        icon={<Trash2 className="w-6 h-6 text-themed-error" />}
        confirmLabel={t('activeSessions.deleteModal.confirm')}
        loading={deleteInFlight}
      >
        <p className="text-themed-secondary">
          {t('activeSessions.deleteModal.message', {
            type:
              shownDeleting && isAccountHolder(shownDeleting.sessionType ?? null)
                ? t('activeSessions.sessionTypes.accountSession')
                : t('activeSessions.sessionTypes.guestSession')
          })}
        </p>

        {shownDeleting && (
          <div className="mgmt-panel">
            <p className="text-sm text-themed-primary font-medium">
              {sessionName(shownDeleting, t)}
            </p>
            <p className="text-xs text-themed-muted">{deviceTitle(shownDeleting.userAgent, t)}</p>
            <p className="text-xs text-themed-muted font-mono">
              {t('activeSessions.labels.sessionIdWithValue', { id: shownDeleting.id })}
            </p>
          </div>
        )}

        <Alert color="error" icon={null}>
          {/* An ended session is signed out already, so its summary only says what the delete removes. */}
          <p className="text-sm">
            {shownDeleting && (shownDeleting.isRevoked || shownDeleting.isExpired)
              ? t('activeSessions.deleteModal.endedSummary')
              : t('activeSessions.deleteModal.summary')}
          </p>
        </Alert>
        {deleteError !== null && (
          <Alert key={deleteError.attempt} color="error" icon={null} title={deleteError.title}>
            {deleteError.text}
          </Alert>
        )}
      </ConfirmationModal>
    </>
  );
};

export default SessionDialogs;
