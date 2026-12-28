// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import ApiService from '@services/api.service';
import { assertOkOrGone } from '@services/apiError';
import { useMockMode } from '@contexts/useMockMode';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useErrorHandler } from '@hooks/useErrorHandler';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useTimeoutCallback } from '@hooks/useTimeoutCallback';
import { useManagerLoading } from '@hooks/useManagerLoading';
import { getErrorMessage, isUnansweredError } from '@utils/error';
import { ownCreateIn, type UnansweredCreate } from '@utils/ownCreate';
import { SAVE_TIMEOUT_MS } from '@utils/saveQueue';
import { API_BASE } from '@utils/constants';
import type { SaveResult } from '@/types';
import type { AccountEditor, UserAccount } from './types';

// Someone working through several accounts sends one event per row, close together, and
// the list is reloaded whole either way, so the burst collapses into one reload.
const RELOAD_DEBOUNCE_MS = 1000;

export interface UserAccountsState {
  accounts: UserAccount[];
  loading: boolean;
  loadError: string | null;
  /** True once one load finished without error; a later failure never clears it. */
  loaded: boolean;
  reload: () => Promise<void>;
  /**
   * Creates (editor.account null) or edits an account. Throws the server's refusal. A create that
   * gets no answer is added to `unansweredCreates`, which the open form keeps for its next save.
   */
  saveAccount: (
    editor: AccountEditor,
    unansweredCreates: UnansweredCreate<AccountEditor, string>[]
  ) => Promise<SaveResult<UserAccount, UserAccount>>;
  /** Changes the password of the account the reader is signed in as. Throws the server's refusal. */
  changeOwnPassword: (currentPassword: string, newPassword: string) => Promise<void>;
  /** Reports its own failure; a repeat call for an account whose request is out is ignored. */
  setAccountDisabled: (account: UserAccount, disabled: boolean) => void;
  /** Throws the server's refusal. */
  deleteAccount: (account: UserAccount) => Promise<void>;
  /** Account whose disable or enable request is out, or null. */
  disablingAccountId: string | null;
}

/**
 * Reads and writes the accounts users sign in with.
 *
 * Nothing here decides who may do what. The account rows a caller is answered with, and every
 * refusal, come from the server, so every account runs the same screen and sees whatever its own
 * session is entitled to.
 */
export const useUserAccounts = (): UserAccountsState => {
  const { t } = useTranslation();
  const { notifyError } = useErrorHandler();
  const { mockMode } = useMockMode();
  const { on, off, isConnected } = useSignalR();

  const [accounts, setAccounts] = useState<UserAccount[]>([]);
  const [loadError, setLoadError] = useState<string | null>(null);
  // Starts loading so the first paint shows the skeleton, never the empty state.
  const {
    isLoading: loading,
    hasInitiallyLoaded: loaded,
    setLoading,
    markLoaded,
    markFailed
  } = useManagerLoading(true);
  const [disablingAccountId, setDisablingAccountId] = useState<string | null>(null);

  const scheduleReload = useTimeoutCallback(RELOAD_DEBOUNCE_MS);
  const accountsRequestRef = useRef(0);
  // Counts committed writes so an older list read still on the wire cannot paint over a save while
  // still clearing its own loading state through markLoaded().
  const accountsWriteRef = useRef(0);
  // Account ids whose disable or enable request is out: a repeat click on that account is ignored,
  // another account's click still sends.
  const setDisabledInProgressRef = useRef(new Set<string>());

  /**
   * @param firstLoad True for the load that fills an empty screen: it shows the loading state while
   * the request is out. A reload behind somebody else's change passes false, because rows that are
   * still correct are worse blanked than left a moment stale; a failure there shows the error box
   * above the rows and leaves them standing.
   */
  const loadAccounts = useCallback(
    async (firstLoad: boolean) => {
      // Mount, reconnect, account events and Retry can overlap; only the newest request writes
      // the rows, the error or the loading state.
      const request = ++accountsRequestRef.current;
      const writesBefore = accountsWriteRef.current;
      // These are real accounts. Mock mode shows none rather than listing them on a screen the
      // reader turned on to see generated data.
      if (mockMode) {
        setAccounts([]);
        setLoadError(null);
        markLoaded();
        return;
      }
      try {
        if (firstLoad) {
          setLoading(true);
        }
        const response = await fetch(`${API_BASE}/accounts`, ApiService.getFetchOptions({}));
        const loadedAccounts = await ApiService.handleResponse<UserAccount[]>(response);
        if (request !== accountsRequestRef.current) return;
        if (accountsWriteRef.current === writesBefore) {
          setAccounts(loadedAccounts);
        } else {
          // A save landed while this read was out, and the dropped answer may hold another
          // session's change: read again now that the save is in the list. The dropped answer
          // is not a load, so the list stays loading until the re-read answers.
          void loadAccounts(false);
          return;
        }
        setLoadError(null);
        markLoaded();
      } catch (err: unknown) {
        if (request !== accountsRequestRef.current) return;
        // With no rows yet the box replaces the empty state, so a request that never arrived is
        // not reported as "no accounts"; with rows it sits above them.
        setLoadError(getErrorMessage(err));
        markFailed();
      }
    },
    [mockMode, setLoading, markLoaded, markFailed]
  );

  useEffect(() => {
    void loadAccounts(true);
  }, [loadAccounts]);

  // Changes made while the socket was down are never delivered, so a genuine reconnect reloads.
  useReconnectRefetch(isConnected, () => {
    void loadAccounts(false);
  });

  useEffect(() => {
    const handleAccountsChanged = () => {
      scheduleReload(() => {
        void loadAccounts(false);
      });
    };

    on('AccountsChanged', handleAccountsChanged);
    // A sign-in stamps the account's last sign-in time and announces only the new session.
    on('UserSessionCreated', handleAccountsChanged);

    return () => {
      off('AccountsChanged', handleAccountsChanged);
      off('UserSessionCreated', handleAccountsChanged);
    };
  }, [on, off, loadAccounts, scheduleReload]);

  const reload = useCallback(() => loadAccounts(true), [loadAccounts]);

  const sendAccount = async (
    open: AccountEditor
  ): Promise<SaveResult<UserAccount, UserAccount>> => {
    const url = open.account ? `${API_BASE}/accounts/${open.account.id}` : `${API_BASE}/accounts`;
    const body = open.account
      ? // An edit that leaves the password blank is a rename: null tells the server to keep the
        // stored password rather than replace it with an empty one.
        {
          username: open.username,
          password: open.password ? open.password : null,
          expectedUpdatedAtUtc: open.account.updatedAtUtc ?? open.account.createdAtUtc,
          expectedFingerprint: open.account.fingerprint
        }
      : { username: open.username, password: open.password };

    const response = await fetch(
      url,
      ApiService.getJsonFetchOptions(body, {
        method: open.account ? 'PUT' : 'POST',
        signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
      })
    );
    if (open.account && response.status === 409) {
      const current = await ApiService.readRefusedSave<UserAccount>(response);
      if (current) return { status: 'stale', current };
    }
    const saved = await ApiService.handleResponse<UserAccount>(response);

    accountsWriteRef.current += 1;
    setAccounts((prev: UserAccount[]) =>
      [...prev.filter((account: UserAccount) => account.id !== saved.id), saved].sort(
        (a: UserAccount, b: UserAccount) => a.username.localeCompare(b.username)
      )
    );
    return { status: 'saved', saved };
  };

  /**
   * Saves `open` on the account that one of `unansweredCreates` stored; null when the list holds
   * none. No id came back and the create request carries none, so the name it sent is all there is
   * to look by. Another admin can have made an account under that name, so the first edit repeats
   * what the create sent, with a fingerprint no account has: the server then takes it only when
   * the name and the password are the stored ones. The newer text goes out after that.
   */
  const saveOwnCreate = async (
    open: AccountEditor,
    unansweredCreates: UnansweredCreate<AccountEditor, string>[]
  ): Promise<SaveResult<UserAccount, UserAccount> | null> => {
    if (unansweredCreates.length === 0) return null;
    const response = await fetch(
      `${API_BASE}/accounts`,
      ApiService.getFetchOptions({ signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
    );
    const listed = await ApiService.handleResponse<UserAccount[]>(response);

    let refused: SaveResult<UserAccount, UserAccount> | null = null;
    // The newest first: it holds the text sent last.
    for (const create of [...unansweredCreates].reverse()) {
      const { sent, knownIds } = create;
      const own = ownCreateIn(
        listed,
        [create],
        (one: UserAccount, values: AccountEditor) => one.username === values.username.trim()
      );
      if (!own) continue;
      const answer = await sendAccount({ ...sent, account: { ...own, fingerprint: '' } });
      if (answer.status === 'stale') {
        // Somebody else holds that name, so this create stored nothing and is not looked for again.
        unansweredCreates.splice(unansweredCreates.indexOf(create), 1);
        refused = answer;
        continue;
      }
      if (open.username.trim() === sent.username.trim() && open.password === sent.password) {
        return answer;
      }
      try {
        return await sendAccount({ ...open, account: answer.saved });
      } catch (err: unknown) {
        if (isUnansweredError(err)) unansweredCreates.push({ sent: open, knownIds });
        throw err;
      }
    }
    return refused;
  };

  const saveAccount = async (
    open: AccountEditor,
    unansweredCreates: UnansweredCreate<AccountEditor, string>[]
  ): Promise<SaveResult<UserAccount, UserAccount>> => {
    if (open.account) return sendAccount(open);
    const stored = await saveOwnCreate(open, unansweredCreates);
    if (stored) return stored;
    const knownIds = new Set(accounts.map((account: UserAccount) => account.id));
    try {
      return await sendAccount(open);
    } catch (err: unknown) {
      if (isUnansweredError(err)) {
        unansweredCreates.push({ sent: open, knownIds });
        throw err;
      }
      // An earlier create can land after the read above, and then this one is refused for the name
      // the form itself took.
      const landed = await saveOwnCreate(open, unansweredCreates);
      if (!landed) throw err;
      return landed;
    }
  };

  const changeOwnPassword = async (currentPassword: string, newPassword: string): Promise<void> => {
    const response = await fetch(
      `${API_BASE}/auth/password`,
      ApiService.getJsonFetchOptions(
        { currentPassword, newPassword },
        { method: 'POST', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
      )
    );
    await ApiService.handleResponse(response);
    // The answer holds no account, and the new password changed the fingerprint of the listed one.
    accountsWriteRef.current += 1;
    void loadAccounts(false);
  };

  const setAccountDisabled = async (account: UserAccount, disabled: boolean): Promise<void> => {
    if (setDisabledInProgressRef.current.has(account.id)) {
      return;
    }
    setDisabledInProgressRef.current.add(account.id);
    setDisablingAccountId(account.id);
    try {
      const response = await fetch(
        `${API_BASE}/accounts/${account.id}/disabled`,
        ApiService.getJsonFetchOptions(
          { disabled },
          { method: 'PUT', signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) }
        )
      );
      const saved = await ApiService.handleResponse<UserAccount>(response);
      accountsWriteRef.current += 1;
      setAccounts((prev: UserAccount[]) =>
        prev.map((existing: UserAccount) => (existing.id === saved.id ? saved : existing))
      );
    } catch (err: unknown) {
      if (isUnansweredError(err)) {
        notifyError(
          t(disabled ? 'user.panes.menu.disableAccount' : 'user.panes.menu.enableAccount'),
          t('common.errors.changeNoAnswer')
        );
      } else {
        notifyError(t('user.accounts.errors.disabled'), err, {
          logLabel: 'Failed to change whether an account is disabled'
        });
      }
    } finally {
      setDisabledInProgressRef.current.delete(account.id);
      // A click on another account while this one was out owns the busy mark now.
      setDisablingAccountId((current: string | null) => (current === account.id ? null : current));
    }
  };

  const deleteAccount = async (account: UserAccount): Promise<void> => {
    const response = await fetch(
      `${API_BASE}/accounts/${account.id}`,
      ApiService.getFetchOptions({
        method: 'DELETE',
        signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
      })
    );
    await assertOkOrGone(response);
    accountsWriteRef.current += 1;
    setAccounts((prev: UserAccount[]) =>
      prev.filter((existing: UserAccount) => existing.id !== account.id)
    );
  };

  return {
    accounts,
    loading,
    loadError,
    loaded,
    reload,
    saveAccount,
    changeOwnPassword,
    setAccountDisabled: (account: UserAccount, disabled: boolean) =>
      void setAccountDisabled(account, disabled),
    deleteAccount,
    disablingAccountId
  };
};
