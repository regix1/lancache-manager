import React, { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { AccessSetup } from '@components/initialization/AccessSetup';
import { ActionMenuItem } from '@components/ui/ActionMenu';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { HelpPopover } from '@components/ui/HelpPopover';
import { PasswordField } from '@components/ui/PasswordField';
import { RowActionsMenu } from '@components/ui/RowActionsMenu';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { useAuth } from '@contexts/useAuth';
import { useMockMode } from '@contexts/useMockMode';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { useErrorHandler } from '@hooks/useErrorHandler';
import { useHeldValue } from '@hooks/useHeldValue';
import ApiService from '@services/api.service';
import authService from '@services/auth.service';
import { usesOidc } from '@utils/accountMode';
import { API_BASE } from '@utils/constants';
import { changeFailure, getChangeErrorMessage, isTimeoutError } from '@utils/error';
import { SAVE_TIMEOUT_MS } from '@utils/saveQueue';
import {
  failedAttempt,
  failedWith,
  type ChangeFailure,
  type FailureAttempt
} from '@utils/failureAttempt';
import type { LoginService } from '@utils/loginService';
import MetricsAccessRow from './MetricsAccessRow';
import PaneHeader from '@components/common/PaneHeader';
import PaneSection from '@components/common/PaneSection';
import PaneSettingRow from '@components/common/PaneSettingRow';

/**
 * The installation-wide sign-in method and its tested connections, beside the accounts it governs.
 * The primary administrator changes the method here, removes connections and can wipe every
 * account; an installation running without sign-in shows the pane so the method can be switched on.
 */
const SignInPane: React.FC = () => {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();
  const mockModeReason = mockMode ? t('management.sections.settings.mockModeActive') : '';
  const {
    isMainAdmin,
    authenticationEnabled,
    accountMode,
    signInModeFromEnvironment,
    loginServices,
    refreshAuth
  } = useAuth();
  const { notifyError } = useErrorHandler();
  const [editingAccess, setEditingAccess] = useState(false);
  // Counts the times the wizard was opened. The wizard stays drawn after it closes so its fade
  // plays, and each opening gets a new key so it starts from the current sign-in state.
  const [accessOpenings, setAccessOpenings] = useState(0);
  const [removing, setRemoving] = useState<LoginService | null>(null);
  const heldRemoving = useHeldValue(removing);
  const [removeKey, setRemoveKey] = useState('');
  const [removeBusy, setRemoveBusy] = useState(false);
  const [removeError, setRemoveError] = useState<FailureAttempt | null>(null);
  const [menuOpen, setMenuOpen] = useState(false);
  const [wipeOpened, setWipeOpened] = useState(false);
  const [wiping, setWiping] = useState(false);
  const [wipeKeptKey, setWipeKeptKey] = useState<string | null>(null);
  const [wipeError, setWipeError] = useState<ChangeFailure | null>(null);

  if (!isMainAdmin && authenticationEnabled) {
    return null;
  }

  const closeRemove = () => {
    if (removeBusy) return;
    setRemoving(null);
    setRemoveKey('');
    setRemoveError(null);
  };

  const removeService = async () => {
    if (!removing || !removeKey.trim()) return;
    setRemoveBusy(true);
    try {
      await authService.removeLoginService(removing.id, removeKey.trim());
      setRemoving(null);
      setRemoveKey('');
      setRemoveError(null);
      await refreshAuth();
    } catch (error: unknown) {
      // The server keeps going after the browser stops waiting, so it may have removed it.
      const status = isTimeoutError(error) ? await refreshAuth() : null;
      if (status && !status.loginServices.some((service) => service.id === removing.id)) {
        setRemoving(null);
        setRemoveKey('');
        setRemoveError(null);
        return;
      }
      setRemoveError(failedAttempt(getChangeErrorMessage(error)));
    } finally {
      setRemoveBusy(false);
    }
  };

  const wipeAccounts = async () => {
    let stageKey: string | null | undefined;
    try {
      setWiping(true);
      const response = await fetch(
        `${API_BASE}/accounts/wipe`,
        ApiService.getJsonFetchOptions(
          {},
          { method: 'POST', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
        )
      );
      ({ stageKey } = await ApiService.handleResponse<{
        message: string;
        stageKey?: string | null;
      }>(response));
    } catch (err: unknown) {
      const title = t('user.accounts.errors.wipe');
      setWipeError(failedWith(changeFailure(title, err)));
      notifyError(title, err, { silent: true, logLabel: 'Failed to wipe accounts' });
      // The accounts may be gone, and this sign-in with them, so the state is read again.
      if (isTimeoutError(err)) void refreshAuth();
      setWiping(false);
      return;
    }

    // Sessions the server could not end stay signed in, so the dialog says so and the page reloads
    // once the person closes it, instead of reloading the notice away.
    if (stageKey) {
      setWipeError(null);
      setWipeKeptKey(stageKey);
      setWiping(false);
      return;
    }

    // The delete ended every session, this one included, so the page reloads signed out with no
    // sign-out request for the server to refuse.
    window.location.reload();
  };

  const modeTitle = t(`accessSetup.modes.${accountMode}.title`);
  const headerLines: React.ReactNode[] = signInModeFromEnvironment
    ? [modeTitle, t('accessSetup.environment.setByEnvironment')]
    : [modeTitle];

  // With authentication off the shared session reports isMainAdmin true for every visitor, while
  // the wipe endpoint still refuses a caller with no account row.
  const canWipe = authenticationEnabled && isMainAdmin;

  return (
    <>
      {accessOpenings > 0 && (
        <AccessSetup
          key={accessOpenings}
          opened={editingAccess}
          onClose={() => setEditingAccess(false)}
        />
      )}
      <ConfirmationModal
        opened={removing !== null}
        onClose={closeRemove}
        onConfirm={() => void removeService()}
        loading={removeBusy}
        confirmDisabled={!removeKey.trim()}
        confirmLabel={t('accessSetup.remove')}
        title={t('accessSetup.removeService', { name: heldRemoving?.displayName ?? '' })}
      >
        <div className="space-y-4">
          <p className="text-themed-secondary">
            {t(
              usesOidc(accountMode)
                ? 'accessSetup.removeServiceActive'
                : 'accessSetup.removeServiceDescription'
            )}
          </p>
          <PasswordField
            label={t('modals.auth.labels.apiKey')}
            value={removeKey}
            onChange={(event) => setRemoveKey(event.target.value)}
            autoComplete="new-password"
            inputClassName="w-full px-3 py-2.5 themed-input"
            showPasswordLabel={t('accessSetup.showSecret')}
            hidePasswordLabel={t('accessSetup.hideSecret')}
          />
          {removeError && (
            <Alert
              key={removeError.attempt}
              color="error"
              icon={null}
              title={t('accessSetup.removeFailed')}
            >
              {removeError.text}
            </Alert>
          )}
        </div>
      </ConfirmationModal>
      <ConfirmationModal
        opened={wipeOpened}
        onClose={() => {
          if (wipeKeptKey !== null) window.location.reload();
          else setWipeOpened(false);
        }}
        onConfirm={wipeAccounts}
        loading={wiping}
        confirmDisabled={wipeKeptKey !== null}
        title={t('user.accounts.confirm.wipeTitle')}
        confirmLabel={t('user.accounts.actions.wipe')}
        confirmColor="red"
      >
        <p className="text-sm text-themed-secondary">{t('user.accounts.confirm.wipeBody')}</p>
        {wipeKeptKey !== null && (
          <Alert color="error" icon={null}>
            {t(wipeKeptKey)}
          </Alert>
        )}
        {wipeError !== null && (
          <Alert key={wipeError.attempt} color="error" icon={null} title={wipeError.title}>
            {wipeError.text}
          </Alert>
        )}
      </ConfirmationModal>
      <PaneHeader
        title={t('user.panes.list.signIn')}
        lines={headerLines}
        actions={
          canWipe ? (
            <RowActionsMenu open={menuOpen} onOpenChange={setMenuOpen} width="w-60">
              {(close: () => void) => (
                <DisabledActionGate
                  disabled={mockMode}
                  reason={mockModeReason}
                  label={t('user.accounts.actions.wipe')}
                  position="left"
                  className="block w-full"
                >
                  <ActionMenuItem
                    disabled={mockMode}
                    onClick={() => {
                      close();
                      setWipeError(null);
                      setWipeOpened(true);
                    }}
                  >
                    {t('user.accounts.actions.wipe')}
                  </ActionMenuItem>
                </DisabledActionGate>
              )}
            </RowActionsMenu>
          ) : undefined
        }
      />
      <div className="pane-body">
        <PaneSection title={t('user.panes.sections.howUsersSignIn')}>
          <PaneSettingRow label={modeTitle}>
            <DisabledActionGate
              disabled={mockMode}
              reason={mockModeReason}
              label={t('accessSetup.change')}
              className="block w-full max-w-md"
            >
              <Button
                variant="default"
                fullWidth
                className="pane-btn max-w-md"
                disabled={mockMode}
                onClick={() => {
                  setAccessOpenings((count: number) => count + 1);
                  setEditingAccess(true);
                }}
              >
                {t('accessSetup.change')}
              </Button>
            </DisabledActionGate>
          </PaneSettingRow>
          {authenticationEnabled && <MetricsAccessRow />}
          {isMainAdmin &&
            loginServices.map((service: LoginService) => {
              const kindTitle = t(`accessSetup.services.${service.kind}.title`);
              const use = t(
                usesOidc(accountMode)
                  ? 'accessSetup.connectionActive'
                  : 'accessSetup.connectionDormant'
              );
              // The server refuses removing a login an environment variable sets.
              const environmentManaged = service.environmentFields.length > 0;
              return (
                <PaneSettingRow
                  key={service.id}
                  label={service.displayName}
                  help={
                    <HelpPopover
                      aria-label={t('user.panes.help.serviceAria', { name: service.displayName })}
                    >
                      {kindTitle === service.displayName ? use : `${kindTitle} · ${use}`}
                    </HelpPopover>
                  }
                >
                  {environmentManaged && (
                    <span className="text-sm text-themed-muted">
                      {t('accessSetup.environment.setByEnvironment')}
                    </span>
                  )}
                  <DisabledActionGate
                    disabled={mockMode}
                    reason={mockModeReason}
                    label={t('accessSetup.remove')}
                    className="block w-full max-w-md"
                  >
                    <Button
                      variant="default"
                      fullWidth
                      className="pane-btn max-w-md"
                      disabled={removeBusy || environmentManaged || mockMode}
                      onClick={() => setRemoving(service)}
                    >
                      {t('accessSetup.remove')}
                    </Button>
                  </DisabledActionGate>
                </PaneSettingRow>
              );
            })}
        </PaneSection>
      </div>
    </>
  );
};

export default SignInPane;
