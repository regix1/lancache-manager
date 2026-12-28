// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Modal } from '@components/ui/Modal';
import { Button } from '@components/ui/Button';
import { Alert } from '@components/ui/Alert';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { ChangedElsewhereAlert } from '@components/common/ChangedElsewhereAlert';
import LoadingSpinner from '@components/common/LoadingSpinner';
import ApiService from '@services/api.service';
import { ApiError } from '@services/apiError';
import { GameSelectionModal } from '@components/features/prefill/GameSelectionModal';
import { resolveCachedAppIds } from '@components/features/prefill/cachedApps';
import {
  completeCacheApps,
  groupCacheApps,
  markCacheAppsUnknown
} from '@components/features/prefill/cacheStatus';
import type { PersistentPrefillContainerDto } from '@components/features/prefill/persistentPrefillTypes';
import { ScheduledPrefillPlatformsPanel } from './ScheduledPrefillPlatformsPanel';
import {
  getPersistentServiceId,
  isScheduledPrefillAnonymousService
} from './scheduledPrefillPlatformUi';
import {
  SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS,
  SCHEDULED_PREFILL_SUPPORTED_OPERATING_SYSTEMS,
  SCHEDULED_PREFILL_SUPPORTED_PRESETS,
  SCHEDULED_PREFILL_TOP_COUNT_MAX
} from './constants';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import {
  failedResetIncludes,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId
} from '@contexts/SignalRContext/types';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useConnectionLost } from '@hooks/useConnectionLost';
import { useRefusedSave } from '@hooks/useRefusedSave';
import { getErrorMessage, isAbortError, isUnansweredError } from '@utils/error';
import { failedAttempt, failedWith, type FailureAttempt } from '@utils/failureAttempt';
import { SAVE_TIMEOUT_MS } from '@utils/saveQueue';
import { isSameSchedule } from '../custom-schedule/customSchedulePreview';
import type {
  ScheduledPrefillConfigDto,
  ScheduledPrefillEditTarget,
  ScheduledPrefillSchedule,
  ScheduledPrefillServiceKey,
  ScheduledPrefillGameSelectionState
} from './types';

function isSamePrefillSchedule(
  left: ScheduledPrefillSchedule,
  right: ScheduledPrefillSchedule
): boolean {
  return (
    left.name === right.name &&
    left.enabled === right.enabled &&
    left.intervalHours === right.intervalHours &&
    isSameSchedule(left.customSchedule ?? null, right.customSchedule ?? null) &&
    left.preset === right.preset &&
    left.selectedAppIds.length === right.selectedAppIds.length &&
    left.selectedAppIds.every((id, index) => id === right.selectedAppIds[index]) &&
    (left.topCount ?? null) === (right.topCount ?? null) &&
    left.operatingSystems.length === right.operatingSystems.length &&
    left.operatingSystems.every((os, index) => os === right.operatingSystems[index]) &&
    left.force === right.force &&
    left.maxConcurrency.mode === right.maxConcurrency.mode &&
    (left.maxConcurrency.value ?? null) === (right.maxConcurrency.value ?? null) &&
    (left.notificationMode ?? null) === (right.notificationMode ?? null) &&
    (left.notificationDisplayMode ?? null) === (right.notificationDisplayMode ?? null)
  );
}

/** The reset tables the picker's cached marks come from; a failed reset of either reloads it. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = ['PrefillCachedDepots', 'PrefillCachedApps'];

interface ScheduledPrefillConfigModalProps {
  target: ScheduledPrefillEditTarget | null;
  container?: PersistentPrefillContainerDto;
  identity: string;
  onClose: () => void;
  onSaved: (serviceKey: ScheduledPrefillServiceKey, schedule: ScheduledPrefillSchedule) => void;
  onLoaded: (serviceKey: ScheduledPrefillServiceKey, schedule: ScheduledPrefillSchedule) => void;
}
const validateServiceConfig = (
  schedule: ScheduledPrefillSchedule,
  serviceKey: ScheduledPrefillServiceKey,
  serviceName: string,
  t: (key: string, values?: Record<string, string | number>) => string
): string | null => {
  const baseKey = 'management.schedules.services.scheduledPrefill.config';

  if (!schedule.enabled) {
    return null;
  }

  if (!SCHEDULED_PREFILL_SUPPORTED_PRESETS[serviceKey].includes(schedule.preset)) {
    return t(`${baseKey}.validation.unsupportedPreset`, {
      service: serviceName,
      preset: t(`${baseKey}.presets.${schedule.preset.toLowerCase()}`)
    });
  }

  if (schedule.preset === 'Top' && (!schedule.topCount || schedule.topCount < 1)) {
    return t(`${baseKey}.validation.topCount`, { service: serviceName });
  }

  if (
    schedule.preset === 'Top' &&
    schedule.topCount != null &&
    schedule.topCount > SCHEDULED_PREFILL_TOP_COUNT_MAX[serviceKey]
  ) {
    return t(`${baseKey}.validation.topCountMax`, {
      service: serviceName,
      max: SCHEDULED_PREFILL_TOP_COUNT_MAX[serviceKey]
    });
  }

  if (
    SCHEDULED_PREFILL_SUPPORTED_OPERATING_SYSTEMS[serviceKey].length > 0 &&
    schedule.operatingSystems.length === 0
  ) {
    return t(`${baseKey}.validation.operatingSystems`, { service: serviceName });
  }

  if (
    schedule.maxConcurrency.mode === 'Fixed' &&
    (schedule.maxConcurrency.value < SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS.min ||
      schedule.maxConcurrency.value > SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS.max)
  ) {
    return t(`${baseKey}.validation.maxConcurrency`, {
      service: serviceName,
      min: SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS.min,
      max: SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS.max
    });
  }

  return null;
};

export function ScheduledPrefillConfigModal({
  target,
  container,
  identity,
  onClose,
  onSaved,
  onLoaded
}: ScheduledPrefillConfigModalProps) {
  const { t } = useTranslation();
  // While the connection banner is up every read fails for that reason, so the banner speaks for
  // the load alert.
  const connectionLost = useConnectionLost();
  const baseKey = 'management.schedules.services.scheduledPrefill.config';
  const [config, setConfig] = useState<ScheduledPrefillSchedule | null>(null);
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<FailureAttempt | null>(null);
  const [loadError, setLoadError] = useState<{
    key: string;
    message: string;
    attempt: number;
  } | null>(null);
  const [missing, setMissing] = useState(false);
  const [discardConfirmOpen, setDiscardConfirmOpen] = useState(false);
  const baseline = useRef<ScheduledPrefillSchedule | null>(null);
  const dirty = useRef(false);
  // A save without an answer may have been stored, so the baseline no longer says what the server holds.
  const saveUnanswered = useRef(false);
  const saveButtonRef = useRef<HTMLButtonElement | null>(null);
  const errorRef = useRef<HTMLDivElement | null>(null);
  const current = useRef(target);
  current.current = target;
  const identityRef = useRef(identity);
  identityRef.current = identity;
  const containerRef = useRef(container);
  containerRef.current = container;
  const confirmed = useRef({ onSaved, onLoaded });
  confirmed.current = { onSaved, onLoaded };
  const writes = useRef(new Map<string, object>());
  // The opening whose new schedule the server already stored while the dialog stayed open over a
  // later edit; its next Save updates that schedule instead of creating a second one.
  const createdOpening = useRef<number | null>(null);
  // The opening whose create got no answer. The schedule may have been stored, so its next
  // Save looks for it before it creates.
  const unansweredCreate = useRef<number | null>(null);
  const [gameSelection, setGameSelection] = useState<ScheduledPrefillGameSelectionState | null>(
    null
  );
  const [loadingGameSelectionService, setLoadingGameSelectionService] =
    useState<ScheduledPrefillServiceKey | null>(null);
  const [gameLoaded, setGameLoaded] = useState(false);
  const [gameLoadError, setGameLoadError] = useState<string | null>(null);
  const gameSelectionRef = useRef(gameSelection);
  gameSelectionRef.current = target ? gameSelection : null;
  const gameAuthRef = useRef<{ key: string; authenticated: boolean } | null>(null);
  const gameRequestRef = useRef<{
    key: string;
    controller: AbortController;
    again: boolean;
    promise: Promise<void>;
  } | null>(null);
  // A stopped container is the first thing to fix for every service, because its row offers Start
  // before Log in. An expired Login duration still lets a logged-in account read its games.
  const gameSelectionBlocked: 'login' | 'container' | null =
    target === null
      ? null
      : !container?.isRunning
        ? 'container'
        : !isScheduledPrefillAnonymousService(target.serviceKey) &&
            !container.isAuthenticated &&
            !container.authUnknown
          ? 'login'
          : null;
  const { on: onSignalR, off: offSignalR, isConnected } = useSignalR();
  const loadKey = target
    ? `${identity}:${target.serviceKey}:${target.scheduleId ?? 'create'}`
    : null;
  const change = (record: ScheduledPrefillSchedule) => {
    dirty.current =
      saveUnanswered.current ||
      baseline.current === null ||
      !isSamePrefillSchedule(record, baseline.current);
    setConfig(record);
    setError(null);
  };
  const {
    save: saveRefused,
    latest: configRef,
    refusal,
    putBack,
    startOver
  } = useRefusedSave<
    ScheduledPrefillSchedule | null,
    ScheduledPrefillConfigDto,
    ScheduledPrefillSchedule
  >({
    values: config,
    send: async (values, from) => {
      const active = current.current;
      if (!active || !values) {
        throw new Error(t(`${baseKey}.records.missing`));
      }
      return ApiService.updateScheduledPrefillSchedule(
        getPersistentServiceId(active.serviceKey),
        values,
        from
      );
    },
    landed: (currentRecord, sentRecord) =>
      sentRecord !== null && isSamePrefillSchedule(currentRecord, sentRecord),
    show: (newer) => {
      const active = current.current;
      if (active) confirmed.current.onLoaded(active.serviceKey, newer);
      baseline.current = newer;
      dirty.current = false;
      saveUnanswered.current = false;
      setError(null);
      setConfig(newer);
    },
    giveBack: (typed) => {
      if (typed) change(typed);
    }
  });
  const startOverRef = useRef(startOver);
  startOverRef.current = startOver;
  const handlePutBack = () => {
    putBack();
    saveButtonRef.current?.focus();
  };
  useEffect(() => {
    if (error || refusal) {
      errorRef.current?.scrollIntoView({ block: 'nearest' });
    }
  }, [error, refusal]);
  useEffect(() => {
    const controller = new AbortController();
    const opening = target?.opening;
    setConfig(target?.schedule ?? null);
    baseline.current = target?.schedule ?? null;
    dirty.current = false;
    saveUnanswered.current = false;
    setSaving(false);
    setError(null);
    startOverRef.current();
    setMissing(false);
    setDiscardConfirmOpen(false);
    setGameSelection(null);
    gameSelectionRef.current = null;
    gameRequestRef.current?.controller.abort();
    gameRequestRef.current = null;
    setLoadingGameSelectionService(null);
    setGameLoaded(false);
    setGameLoadError(null);
    if (!target || target.create) {
      setLoading(false);
      return;
    }
    const requestKey = `${identityRef.current}:${target.serviceKey}:${target.scheduleId}`;
    setLoading(true);
    void ApiService.getScheduledPrefillConfig(controller.signal)
      .then((result) => {
        if (controller.signal.aborted || current.current?.opening !== opening) return;
        setLoadError((current) => (current?.key === requestKey ? null : current));
        const record = result[target.serviceKey].schedules.find(
          (item) => item.id === target.scheduleId
        );
        if (!record) {
          setMissing(true);
          return;
        }
        if (!dirty.current) {
          confirmed.current.onLoaded(target.serviceKey, record);
          setConfig(record);
          baseline.current = record;
        }
      })
      .catch((failure: unknown) => {
        if (
          !controller.signal.aborted &&
          current.current?.opening === opening &&
          !isAbortError(failure)
        )
          setLoadError(
            failedWith({
              key: requestKey,
              message: t(`${baseKey}.summaryError`, { error: getErrorMessage(failure) })
            })
          );
      })
      .finally(() => {
        if (!controller.signal.aborted && current.current?.opening === opening) setLoading(false);
      });
    return () => controller.abort();
  }, [target, t]);
  const handleClose = () => {
    if (!saving) onClose();
  };
  const handleCancel = () => {
    if (saving) return;
    if (dirty.current) setDiscardConfirmOpen(true);
    else handleClose();
  };
  const commitSave = async () => {
    if (!target || !config || saving || missing) return;
    const opening = target.opening;
    const key = `${target.serviceKey}:${config.id}`;
    const write = {};
    writes.current.set(key, write);
    setSaving(true);
    try {
      let result: ScheduledPrefillConfigDto;
      if (
        target.create &&
        createdOpening.current !== opening &&
        unansweredCreate.current === opening
      ) {
        const listed = await ApiService.getScheduledPrefillConfig(
          AbortSignal.timeout(SAVE_TIMEOUT_MS)
        );
        if (current.current?.opening !== opening) return;
        const landed = listed[target.serviceKey].schedules.find(
          (record) => record.id === config.id
        );
        if (landed) {
          createdOpening.current = opening;
          baseline.current = landed;
        }
      }
      if (target.create && createdOpening.current !== opening) {
        result = await ApiService.createScheduledPrefillSchedule(
          getPersistentServiceId(target.serviceKey),
          config
        );
      } else {
        const answer = await saveRefused(baseline.current ?? config);
        if (answer.status === 'stale') return;
        result = answer.saved;
      }
      const saved = result[target.serviceKey].schedules.find((record) => record.id === config.id);
      if (!saved) throw new Error(t(`${baseKey}.records.missing`));
      if (writes.current.get(key) !== write) return;
      confirmed.current.onSaved(target.serviceKey, saved);
      if (current.current?.opening !== opening) return;
      setError(null);
      baseline.current = saved;
      saveUnanswered.current = false;
      // The fields stay editable while the save runs; an edit made meanwhile stays on screen,
      // unsaved, and keeps the dialog open.
      if (configRef.current && !isSamePrefillSchedule(configRef.current, config)) {
        if (target.create) createdOpening.current = opening;
        dirty.current = !isSamePrefillSchedule(configRef.current, saved);
        return;
      }
      dirty.current = false;
      setConfig(saved);
      onClose();
    } catch (failure: unknown) {
      if (current.current?.opening === opening) {
        const noAnswer = isUnansweredError(failure);
        if (noAnswer) {
          if (target.create) unansweredCreate.current = opening;
          saveUnanswered.current = true;
          // The fields stay editable while a save runs, so the old values may be back already.
          dirty.current = true;
        }
        setError(
          failedAttempt(
            noAnswer
              ? t('common.errors.changeNoAnswer')
              : t(`${baseKey}.saveError`, { error: getErrorMessage(failure) })
          )
        );
      }
    } finally {
      if (current.current?.opening === opening) setSaving(false);
    }
  };
  const handleSave = () => {
    if (!config || !target) return;
    const validation = !config.name.trim()
      ? t(`${baseKey}.records.nameRequired`)
      : validateServiceConfig(
          config,
          target.serviceKey,
          t(`${baseKey}.services.${target.serviceKey}`),
          t
        );
    if (validation) {
      setError(failedAttempt(validation));
      return;
    }
    void commitSave();
  };
  const loadGameSelection = useCallback(
    async (serviceKey: ScheduledPrefillServiceKey, sessionId: string) => {
      const key = `${serviceKey}:${sessionId}`;
      if (`${gameSelectionRef.current?.serviceKey}:${gameSelectionRef.current?.sessionId}` !== key)
        return;
      const activeContainer = containerRef.current;
      if (
        !activeContainer ||
        activeContainer.sessionId !== sessionId ||
        !activeContainer.isRunning ||
        (!isScheduledPrefillAnonymousService(serviceKey) &&
          !activeContainer.isAuthenticated &&
          !activeContainer.authUnknown)
      )
        return;
      if (gameAuthRef.current?.key === key && !gameAuthRef.current.authenticated) return;
      if (gameRequestRef.current?.key === key) {
        gameRequestRef.current.again = true;
        return gameRequestRef.current.promise;
      }
      gameRequestRef.current?.controller.abort();
      const controller = new AbortController();
      const request = { key, controller, again: false, promise: Promise.resolve() };
      const opening = current.current?.opening;
      const requestIdentity = identityRef.current;
      gameRequestRef.current = request;
      setLoadingGameSelectionService(serviceKey);
      const isCurrent = () =>
        gameRequestRef.current === request &&
        !controller.signal.aborted &&
        opening === current.current?.opening &&
        requestIdentity === identityRef.current &&
        `${gameSelectionRef.current?.serviceKey}:${gameSelectionRef.current?.sessionId}` === key;
      request.promise = (async () => {
        try {
          do {
            request.again = false;
            try {
              const response = await ApiService.getPersistentPrefillGames(
                getPersistentServiceId(serviceKey),
                controller.signal,
                sessionId,
                configRef.current?.operatingSystems
              );
              if (!isCurrent()) return;

              const normalizedGames: ScheduledPrefillGameSelectionState['games'] =
                response.games.map((game) => ({
                  name: game.name,
                  appId: String(game.appId)
                }));
              const apps = response.apps
                ? completeCacheApps(response.cachedAppIds, response.apps, normalizedGames)
                : [];
              const groups = response.apps ? groupCacheApps(apps) : null;
              const outdatedAppIds = groups ? groups.outdated : response.outdatedAppIds;
              const unknownAppIds = groups ? groups.unknown : response.unknownAppIds;

              setGameLoaded(true);
              setGameSelection((current) =>
                current?.serviceKey === serviceKey && current.sessionId === sessionId
                  ? {
                      ...current,
                      games: normalizedGames,
                      outdatedAppIds,
                      unknownAppIds,
                      cachedAppIds: resolveCachedAppIds(
                        current.cachedAppIds,
                        response.cachedAppIds,
                        unknownAppIds
                      ),
                      apps,
                      message: response.message === undefined ? null : response.message
                    }
                  : current
              );
              setGameLoadError(null);
            } catch (error: unknown) {
              if (!isCurrent()) return;
              const body = error instanceof ApiError ? error.body : null;
              const stageKey = body?.stageKey;
              setGameLoadError(
                stageKey === 'errors.prefill.signInLost'
                  ? t('errors.prefill.signInLost')
                  : stageKey === 'errors.steam.signInLost'
                    ? t('errors.steam.signInLost')
                    : stageKey === 'errors.steam.gameDetailsUnavailable'
                      ? t('errors.steam.gameDetailsUnavailable')
                      : stageKey?.startsWith('errors.')
                        ? t(stageKey, body?.context)
                        : t('errors.prefill.requestFailed')
              );
              setGameSelection((current) =>
                current?.serviceKey === serviceKey && current.sessionId === sessionId
                  ? {
                      ...current,
                      outdatedAppIds: [],
                      unknownAppIds: current.cachedAppIds,
                      apps: markCacheAppsUnknown(
                        current.cachedAppIds,
                        current.apps,
                        current.games,
                        'StatusUnavailable'
                      )
                    }
                  : current
              );
            }
          } while (request.again && isCurrent());
        } finally {
          if (isCurrent()) {
            gameRequestRef.current = null;
            setLoadingGameSelectionService(null);
          }
        }
      })();
      return request.promise;
    },
    [t, configRef]
  );

  useEffect(() => {
    if (!gameSelection) {
      gameAuthRef.current = null;
      return;
    }
    if (
      !target ||
      target.serviceKey !== gameSelection.serviceKey ||
      !container ||
      container.sessionId !== gameSelection.sessionId
    ) {
      gameRequestRef.current?.controller.abort();
      gameRequestRef.current = null;
      gameSelectionRef.current = null;
      setGameSelection(null);
      setLoadingGameSelectionService(null);
      setGameLoaded(false);
      gameAuthRef.current = null;
      return;
    }
    const key = `${gameSelection.serviceKey}:${gameSelection.sessionId}`;
    const authenticated =
      container.isRunning &&
      (isScheduledPrefillAnonymousService(gameSelection.serviceKey) ||
        container.isAuthenticated ||
        container.authUnknown === true);
    const previous = gameAuthRef.current;
    gameAuthRef.current = { key, authenticated };
    if (!authenticated && (previous?.key !== key || previous.authenticated)) {
      gameRequestRef.current?.controller.abort();
      gameRequestRef.current = null;
      setLoadingGameSelectionService(null);
      if (gameSelection.games.length === 0) {
        gameSelectionRef.current = null;
        setGameSelection(null);
        setGameLoaded(false);
        gameAuthRef.current = null;
        return;
      }
      setGameSelection((current) =>
        current?.serviceKey === gameSelection.serviceKey &&
        current.sessionId === gameSelection.sessionId
          ? {
              ...current,
              outdatedAppIds: [],
              unknownAppIds: current.cachedAppIds,
              apps: markCacheAppsUnknown(
                current.cachedAppIds,
                current.apps,
                current.games,
                'AuthenticationRequired'
              )
            }
          : current
      );
    } else if (authenticated && previous?.key === key && !previous.authenticated) {
      void loadGameSelection(gameSelection.serviceKey, gameSelection.sessionId);
    }
  }, [target, container, gameSelection, loadGameSelection]);
  useEffect(() => {
    gameRequestRef.current?.controller.abort();
    gameRequestRef.current = null;
    gameSelectionRef.current = null;
    gameAuthRef.current = null;
    setGameSelection(null);
    setLoadingGameSelectionService(null);
    setGameLoaded(false);
  }, [identity]);
  useEffect(() => {
    const refresh = () => {
      const selection = gameSelectionRef.current;
      if (selection) void loadGameSelection(selection.serviceKey, selection.sessionId);
    };
    // A reset can fail after its delete was committed, and then PrefillCacheChanged never goes out.
    const refreshAfterFailedReset = (event: DatabaseResetProgressEvent) => {
      if (!failedResetIncludes(event, SHOWN_TABLES)) return;
      refresh();
    };
    onSignalR('PrefillCacheChanged', refresh);
    onSignalR('DatabaseResetProgress', refreshAfterFailedReset);
    return () => {
      offSignalR('PrefillCacheChanged', refresh);
      offSignalR('DatabaseResetProgress', refreshAfterFailedReset);
    };
  }, [onSignalR, offSignalR, loadGameSelection]);
  useReconnectRefetch(isConnected, () => {
    const selection = gameSelectionRef.current;
    if (selection) void loadGameSelection(selection.serviceKey, selection.sessionId);
  });
  const handleOpenGameSelection = () => {
    if (!target || !config || saving || !config.enabled) return;
    if (gameSelectionBlocked || !container) return;
    const selection: ScheduledPrefillGameSelectionState = {
      serviceKey: target.serviceKey,
      scheduleId: target.scheduleId,
      sessionId: container.sessionId,
      games: [],
      cachedAppIds: [],
      outdatedAppIds: [],
      unknownAppIds: [],
      apps: [],
      message: null
    };
    setError(null);
    setGameLoadError(null);
    setGameLoaded(false);
    gameRequestRef.current?.controller.abort();
    gameRequestRef.current = null;
    gameSelectionRef.current = selection;
    setGameSelection(selection);
    void loadGameSelection(selection.serviceKey, selection.sessionId);
  };
  return (
    <>
      <Modal
        opened={target !== null}
        onClose={handleCancel}
        size="xl"
        bodyFlexLayout
        className="scheduled-prefill-content-dialog scheduled-prefill-focused-dialog"
        title={
          target
            ? t(target.create ? `${baseKey}.newTitle` : `${baseKey}.editTitle`, {
                service: t(`prefill.persistent.services.${target.serviceKey}`)
              })
            : ''
        }
      >
        <div className="scheduled-prefill-config-modal">
          <div className="scheduled-prefill-config-modal__scroll-area">
            <CustomScrollbar
              maxHeight="none"
              className="scheduled-prefill-config-modal__viewport"
              railPlacement="outer"
              radius="none"
            >
              <div className="scheduled-prefill-config-modal__scroll-content">
                {!connectionLost && loadError?.key === loadKey && (
                  <Alert color="error" key={loadError.attempt}>
                    {loadError.message}
                  </Alert>
                )}
                {(error || refusal) && (
                  <div ref={errorRef} className="space-y-2">
                    {refusal && (
                      <ChangedElsewhereAlert key={refusal.attempt} onPutBack={handlePutBack} />
                    )}
                    {error && (
                      <Alert color="error" key={error.attempt}>
                        {error.text}
                      </Alert>
                    )}
                  </div>
                )}
                {missing ? (
                  <Alert color="error">{t(`${baseKey}.records.missing`)}</Alert>
                ) : config && target ? (
                  <ScheduledPrefillPlatformsPanel
                    serviceKey={target.serviceKey}
                    config={config}
                    gameSelectionLoading={loadingGameSelectionService !== null && !gameLoaded}
                    gameSelectionBlocked={gameSelectionBlocked}
                    onChange={change}
                    onSelectGames={handleOpenGameSelection}
                    onClearGames={() => change({ ...config, selectedAppIds: [] })}
                  />
                ) : (
                  loading && <LoadingSpinner inline size="md" />
                )}
              </div>
            </CustomScrollbar>
          </div>
          <div className="scheduled-prefill-config-modal__actions">
            {saving && (
              <span className="confirmation-modal__status" role="status">
                <LoadingSpinner inline size="xs" />
                {t(`${baseKey}.actions.saving`)}
              </span>
            )}
            <Button onClick={handleCancel} disabled={saving}>
              {t('common.cancel')}
            </Button>
            <Button
              ref={saveButtonRef}
              variant="filled"
              color="primary"
              onClick={handleSave}
              disabled={!config || missing}
              aria-disabled={saving}
            >
              {t(`${baseKey}.actions.save`)}
            </Button>
          </div>
        </div>
      </Modal>
      <GameSelectionModal
        opened={gameSelection !== null}
        onClose={() => {
          gameSelectionRef.current = null;
          gameRequestRef.current?.controller.abort();
          gameRequestRef.current = null;
          setGameSelection(null);
          setLoadingGameSelectionService(null);
          setGameLoaded(false);
        }}
        serviceId={gameSelection?.serviceKey ?? ''}
        games={gameSelection?.games ?? []}
        selectedAppIds={config?.selectedAppIds ?? []}
        confirmDiscard
        onSave={async (selectedIds) => {
          if (
            !config ||
            !gameSelection ||
            !target ||
            gameSelection.scheduleId !== target.scheduleId
          )
            return;
          const known = new Set(gameSelection.games.map((game) => game.appId));
          change({
            ...config,
            selectedAppIds: [
              ...new Set([...config.selectedAppIds.filter((id) => !known.has(id)), ...selectedIds])
            ]
          });
        }}
        isLoading={loadingGameSelectionService !== null && !gameLoaded}
        cachedAppIds={gameSelection?.cachedAppIds ?? []}
        outdatedAppIds={gameSelection?.outdatedAppIds ?? []}
        unknownAppIds={gameSelection?.unknownAppIds ?? []}
        cacheApps={gameSelection?.apps ?? []}
        cacheMessage={gameSelection?.message ?? null}
        error={gameLoadError}
        onRescan={
          gameSelection !== null && gameSelectionBlocked === null
            ? () => loadGameSelection(gameSelection.serviceKey, gameSelection.sessionId)
            : undefined
        }
      />
      <ConfirmationModal
        opened={discardConfirmOpen}
        onClose={() => setDiscardConfirmOpen(false)}
        onConfirm={() => {
          setDiscardConfirmOpen(false);
          handleClose();
        }}
        title={t(`${baseKey}.discardChanges.confirmTitle`)}
        confirmLabel={t(`${baseKey}.discardChanges.confirmButton`)}
        cancelLabel={t('common.keepEditing')}
        confirmColor="red"
      >
        <p>{t(`${baseKey}.discardChanges.confirmBody`)}</p>
      </ConfirmationModal>
    </>
  );
}
