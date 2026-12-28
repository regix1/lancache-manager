// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { Modal } from '@components/ui/Modal';
import FormField from '@components/ui/FormField';
import { PasswordField } from '@components/ui/PasswordField';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { ChangedElsewhereAlert } from '@components/common/ChangedElsewhereAlert';
import { useAuth } from '@contexts/useAuth';
import { useErrorHandler } from '@hooks/useErrorHandler';
import { useHeldValue } from '@hooks/useHeldValue';
import { useRefusedSave } from '@hooks/useRefusedSave';
import { changeFailure, getChangeErrorMessage } from '@utils/error';
import {
  failedAttempt,
  failedWith,
  type ChangeFailure,
  type FailureAttempt
} from '@utils/failureAttempt';
import type { UnansweredCreate } from '@utils/ownCreate';
import type { AccountConfirmation, AccountEditor, UserAccount } from './types';
import type { UserAccountsState } from './useUserAccounts';

interface AccountDialogsProps {
  /** The open create or edit form, or null. */
  editor: AccountEditor | null;
  onEditorChange: (next: AccountEditor) => void;
  onEditorClose: () => void;
  /** The account waiting for delete confirmation, or null. */
  confirmation: AccountConfirmation | null;
  onConfirmationClose: () => void;
  /** Live account list, used to show whether the open account is disabled. */
  accounts: UserAccount[];
  saveAccount: UserAccountsState['saveAccount'];
  changeOwnPassword: UserAccountsState['changeOwnPassword'];
  deleteAccount: UserAccountsState['deleteAccount'];
}

/** The create, edit and delete dialogs for accounts. Always mounted so each keeps its fade. */
const AccountDialogs: React.FC<AccountDialogsProps> = ({
  editor,
  onEditorChange,
  onEditorClose,
  confirmation,
  onConfirmationClose,
  accounts,
  saveAccount,
  changeOwnPassword,
  deleteAccount
}) => {
  const { t } = useTranslation();
  const { accountId } = useAuth();
  const { notifyError } = useErrorHandler();
  // Both dialogs keep drawing their account while they fade out after it is cleared.
  const shownConfirmation = useHeldValue(confirmation);
  const shownEditor = useHeldValue(editor);
  // The server sets the reader's own password only with the current one, in a request of its own.
  const ownAccount = shownEditor?.account != null && shownEditor.account.id === accountId;
  const mainAdminOwnPassword = ownAccount && shownEditor.account?.isMainAdmin === true;
  const accountDisabled =
    shownEditor?.account != null &&
    accounts.find((candidate: UserAccount) => candidate.id === shownEditor.account?.id)
      ?.isDisabled === true;
  const [saving, setSaving] = useState(false);
  const [savingOwnPassword, setSavingOwnPassword] = useState(false);
  const [formError, setFormError] = useState<FailureAttempt | null>(null);
  const [deleteError, setDeleteError] = useState<ChangeFailure | null>(null);
  const [busyAccountId, setBusyAccountId] = useState<string | null>(null);
  // True while the delete dialog's request is out, so a repeat confirm sends nothing.
  const deleteInProgressRef = useRef(false);
  const usernameRef = useRef<HTMLInputElement>(null);
  // Creates of this opening that got no answer. Each may have been stored, so the next Save looks
  // for it before it sends another.
  const unansweredCreatesRef = useRef<UnansweredCreate<AccountEditor, string>[]>([]);

  const { save, latest, refusal, putBack, startOver } = useRefusedSave<
    AccountEditor,
    UserAccount,
    UserAccount,
    UserAccount | null
  >({
    values: shownEditor ?? { account: null, username: '', currentPassword: '', password: '' },
    send: (values: AccountEditor, from: UserAccount | null) =>
      saveAccount(
        { ...values, account: from, password: ownAccount ? '' : values.password },
        unansweredCreatesRef.current
      ),
    landed: (current: UserAccount, sent: AccountEditor) => {
      const { username: storedName } = current;
      const sentName = sent.username.trim();
      return (ownAccount || sent.password === '') && storedName === sentName;
    },
    show: (current: UserAccount) =>
      onEditorChange({
        account: current,
        username: current.username,
        currentPassword: '',
        password: ''
      }),
    giveBack: (typed: AccountEditor) => {
      if (shownEditor) {
        // The text of a create goes back into a create: on the account shown now, which another
        // admin made, the next Save would replace that admin's password.
        onEditorChange({ ...typed, account: typed.account && shownEditor.account });
      }
    }
  });

  // A dialog that opens again starts without the refusal its last opening showed. Cleared on
  // open rather than on close, so a closing dialog keeps its text while it fades.
  const [editorOpen, setEditorOpen] = useState(false);
  if ((editor !== null) !== editorOpen) {
    setEditorOpen(editor !== null);
    // They hold a password, and a later opening must not take their account for its own.
    unansweredCreatesRef.current = [];
    if (editor !== null) {
      setFormError(null);
      startOver();
    }
  }
  const [confirmationOpen, setConfirmationOpen] = useState(false);
  if ((confirmation !== null) !== confirmationOpen) {
    setConfirmationOpen(confirmation !== null);
    if (confirmation !== null) setDeleteError(null);
  }

  const submitEditor = async (open: AccountEditor) => {
    const newOwnPassword = ownAccount && open.password !== '';
    try {
      setSaving(true);
      setSavingOwnPassword(newOwnPassword);
      if (mainAdminOwnPassword) {
        await changeOwnPassword(open.currentPassword, open.password);
        onEditorClose();
        return;
      }
      const answer = await save(open.account);
      if (answer.status === 'stale') {
        setFormError(null);
        return;
      }
      if (newOwnPassword) {
        // The name is stored by now, so a refused password leaves the form open on that account.
        onEditorChange({ ...open, account: answer.saved });
        await changeOwnPassword(open.currentPassword, open.password);
        onEditorClose();
        return;
      }
      // The fields stay editable while the save runs; text typed meanwhile keeps the form open, on
      // the stored account. An empty password there keeps the one that was just stored.
      const { username, currentPassword, password } = latest.current;
      const samePassword = password === open.password;
      if (samePassword && username.trim() === open.username.trim()) {
        onEditorClose();
        return;
      }
      setFormError(null);
      onEditorChange({
        account: answer.saved,
        username,
        currentPassword,
        password: samePassword ? '' : password
      });
    } catch (err: unknown) {
      // Shown in the form rather than as a notification: the refusal names the field the user is
      // looking at ("that username is already taken"), and the form stays open to be corrected.
      setFormError(failedAttempt(getChangeErrorMessage(err)));
    } finally {
      setSaving(false);
      setSavingOwnPassword(false);
    }
  };

  const runConfirmation = async (pending: AccountConfirmation) => {
    if (deleteInProgressRef.current) {
      return;
    }
    deleteInProgressRef.current = true;
    const { account } = pending;
    try {
      setBusyAccountId(account.id);
      await deleteAccount(account);
      onConfirmationClose();
    } catch (err: unknown) {
      // The open dialog shows the reason, so a popup would repeat it.
      const title = t('user.accounts.errors.delete');
      setDeleteError(failedWith(changeFailure(title, err)));
      notifyError(title, err, {
        silent: true,
        logLabel: 'Failed to delete an account'
      });
    } finally {
      setBusyAccountId(null);
      deleteInProgressRef.current = false;
    }
  };

  return (
    <>
      <Modal
        opened={editor !== null}
        onClose={() => {
          if (!saving) {
            onEditorClose();
          }
        }}
        title={
          mainAdminOwnPassword
            ? t('user.panes.menu.changePassword')
            : shownEditor?.account
              ? t('user.accounts.form.editTitle', { username: shownEditor.account.username })
              : t('user.accounts.form.createTitle')
        }
      >
        {shownEditor && (
          <div className="confirmation-modal__content">
            {!mainAdminOwnPassword && (
              <div>
                <FormField label={t('user.accounts.form.username')}>
                  {(field) => (
                    <input
                      {...field}
                      ref={usernameRef}
                      type="text"
                      autoComplete="username"
                      className="w-full px-3 text-sm themed-input control-h-md"
                      value={shownEditor.username}
                      readOnly={savingOwnPassword}
                      onChange={(event: React.ChangeEvent<HTMLInputElement>) =>
                        onEditorChange({ ...shownEditor, username: event.target.value })
                      }
                    />
                  )}
                </FormField>
              </div>
            )}

            {ownAccount && shownEditor.account?.hasPassword !== false && (
              <div>
                <PasswordField
                  label={t('user.accounts.form.currentPassword')}
                  hint={
                    mainAdminOwnPassword ? undefined : t('user.accounts.form.currentPasswordHint')
                  }
                  autoComplete="current-password"
                  inputClassName="w-full px-3 text-sm themed-input control-h-md"
                  value={shownEditor.currentPassword}
                  readOnly={savingOwnPassword}
                  onChange={(event: React.ChangeEvent<HTMLInputElement>) =>
                    onEditorChange({ ...shownEditor, currentPassword: event.target.value })
                  }
                  showPasswordLabel={t('aria.showPassword')}
                  hidePasswordLabel={t('aria.hidePassword')}
                />
              </div>
            )}

            {(!ownAccount || shownEditor.account?.hasPassword !== false) && (
              <div>
                <PasswordField
                  label={
                    shownEditor.account
                      ? t('user.accounts.form.newPassword')
                      : t('user.accounts.form.password')
                  }
                  hint={
                    shownEditor.account && !mainAdminOwnPassword
                      ? t('user.accounts.form.passwordHint')
                      : undefined
                  }
                  autoComplete="new-password"
                  inputClassName="w-full px-3 text-sm themed-input control-h-md"
                  value={shownEditor.password}
                  readOnly={savingOwnPassword}
                  onChange={(event: React.ChangeEvent<HTMLInputElement>) =>
                    onEditorChange({ ...shownEditor, password: event.target.value })
                  }
                  showPasswordLabel={t('aria.showPassword')}
                  hidePasswordLabel={t('aria.hidePassword')}
                />
              </div>
            )}

            {refusal && (
              <ChangedElsewhereAlert
                key={refusal.attempt}
                onPutBack={() => {
                  putBack();
                  usernameRef.current?.focus();
                }}
              />
            )}

            {formError && (
              <p key={formError.attempt} className="text-sm text-themed-error" role="alert">
                {formError.text}
              </p>
            )}

            {accountDisabled && (
              <Alert color="warning" className="w-full">
                {t('user.accounts.form.disabledNotice')}
              </Alert>
            )}

            <div className="confirmation-modal__actions">
              <Button variant="default" disabled={saving} onClick={onEditorClose}>
                {t('common.cancel')}
              </Button>
              <Button
                variant="filled"
                color="primary"
                loading={saving}
                disabled={
                  mainAdminOwnPassword
                    ? shownEditor.currentPassword.length === 0 || shownEditor.password.length === 0
                    : shownEditor.username.trim().length === 0 ||
                      (shownEditor.account === null && shownEditor.password.length === 0) ||
                      (ownAccount &&
                        shownEditor.password.length > 0 &&
                        shownEditor.currentPassword.length === 0)
                }
                onClick={() => submitEditor(shownEditor)}
              >
                {shownEditor.account ? t('common.save') : t('user.accounts.actions.create')}
              </Button>
            </div>
          </div>
        )}
      </Modal>

      <ConfirmationModal
        opened={confirmation !== null}
        onClose={onConfirmationClose}
        onConfirm={() => shownConfirmation && runConfirmation(shownConfirmation)}
        loading={busyAccountId === shownConfirmation?.account.id}
        title={t('user.accounts.confirm.deleteTitle')}
        confirmLabel={t('common.delete')}
        confirmColor="red"
      >
        {shownConfirmation && (
          <div className="space-y-4">
            <p className="text-sm text-themed-secondary">
              {t('user.accounts.confirm.deleteBody', {
                username: shownConfirmation.account.username
              })}
            </p>
            {deleteError && (
              <Alert key={deleteError.attempt} color="error" icon={null} title={deleteError.title}>
                {deleteError.text}
              </Alert>
            )}
          </div>
        )}
      </ConfirmationModal>
    </>
  );
};

export default AccountDialogs;
