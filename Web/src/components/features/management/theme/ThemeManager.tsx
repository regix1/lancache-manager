// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useRef, useCallback } from 'react';
import {
  Palette,
  RefreshCw,
  Sparkles,
  Brush,
  FileText,
  Settings2,
  Moon,
  Sun,
  Plus
} from 'lucide-react';
import { useTranslation, Trans } from 'react-i18next';
import themeService from '@services/theme.service';
import preferencesService, { type SaveAnswer } from '@services/preferences.service';
import authService from '@services/auth.service';
import { useSessionPreferences } from '@contexts/useSessionPreferences';
import { useMockMode } from '@contexts/useMockMode';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import ApiService from '@services/api.service';
import { ApiError, assertOk, assertOkOrGone } from '@services/apiError';
import { changeFailure, getErrorMessage, isUnansweredError } from '@utils/error';
import { SAVE_TIMEOUT_MS } from '@utils/saveQueue';
import {
  failedAttempt,
  failedWith,
  type ChangeFailure,
  type FailureAttempt
} from '@utils/failureAttempt';
import { useErrorHandler, useNotifySuccess } from '@/hooks/useErrorHandler';
import { Alert } from '@components/ui/Alert';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { Button } from '@components/ui/Button';
import { GroupHeading } from '@components/ui/GroupHeading';
import { EnhancedDropdown } from '@components/ui/EnhancedDropdown';
import { HelpPopover, HelpSection, HelpNote, HelpDefinition } from '@components/ui/HelpPopover';
import { API_BASE } from '@utils/constants';
import { downloadTextFile } from '@utils/downloadTextFile';
import { AccordionSection } from '@components/ui/AccordionSection';
import { AccordionGroupToggle } from '@components/ui/AccordionGroupToggle';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import { SectionActionsMenu } from '@components/ui/SectionActionsMenu';
import {
  SectionErrorChip,
  SectionHeaderActions,
  SectionHeaderChip
} from '@components/ui/SectionHeaderActions';
import { ActionMenuItem, ActionMenuDangerItem, ActionMenuDivider } from '@components/ui/ActionMenu';
import { ThemeCard } from './ThemeCard';
import { ThemeSlider } from './ThemeSlider';
import CreateThemeModal from '@components/modals/theme/CreateThemeModal';
import EditThemeModal from '@components/modals/theme/EditThemeModal';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { useHeldValue } from '@hooks/useHeldValue';
import { useManagerLoading } from '@hooks/useManagerLoading';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useThemePreview } from '@hooks/useThemePreview';
import { useRefusedSave } from '@hooks/useRefusedSave';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { CommunityThemeImporter } from './CommunityThemeImporter';
import { colorGroups } from './constants';
import {
  type Theme,
  type ThemeFile,
  type StoredTheme,
  type ThemeManagerProps,
  type EditableTheme
} from './types';
import { uploadBody } from './uploadBody';
import { toTheme } from '@components/modals/theme/constants';
import type { SaveResult } from '@/types';
import { useNotifications } from '@contexts/notifications';

// How light a theme's page canvas actually is, used to order the slider's stops. Relative
// luminance is the sRGB weighting every contrast check already uses, and it ranks identically to
// CIE L* without the cube root, so sorting by it puts the stops in the order an eye would.
const themeLightness = (theme: Theme): number => {
  const match = /^#?([0-9a-f]{3}|[0-9a-f]{6})$/i.exec((theme.colors.bgPrimary ?? '').trim());
  // A canvas that is not a plain hex still has to land on a side, and isDark is the only other
  // signal the theme carries
  if (!match) return theme.meta.isDark === false ? 1 : 0;
  const digits = match[1];
  const width = digits.length / 3;
  const channel = (index: number): number => {
    const pair = digits.slice(index * width, index * width + width);
    const value = parseInt(width === 1 ? pair + pair : pair, 16) / 255;
    return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
  };
  return 0.2126 * channel(0) + 0.7152 * channel(1) + 0.0722 * channel(2);
};

// The server cuts a theme's file name, which is its id, to this length.
const MAX_THEME_ID_LENGTH = 50;
const COPY_SUFFIX = '-custom';

// The theme an edit writes, into the file it was read from. A community theme is copied, so its next
// update does not undo the edit; the copy is a new file and takes no name along.
const themeFromEdit = (theme: Theme, values: EditableTheme): Theme => {
  if (!theme.meta.isCommunityTheme) {
    const edited = toTheme(theme.meta.id, values);
    return { ...edited, meta: { ...theme.meta, ...edited.meta }, fileName: theme.fileName };
  }
  // The base is cut, not the suffix, or the copy of a long id would take the original's own id. The
  // server stores a new theme under a lowercase id, so the page asks for the copy by that id.
  const copyId =
    theme.meta.id.slice(0, MAX_THEME_ID_LENGTH - COPY_SUFFIX.length).toLowerCase() + COPY_SUFFIX;
  const copy = toTheme(copyId, { ...values, name: `${values.name} (Custom)` });
  return { ...copy, meta: { ...copy.meta, basedOn: theme.meta.name, isCommunityTheme: false } };
};

// The custom CSS as it was typed. A theme file has one line break more after it, because its closing
// quotes stand on a line of their own; kept, it would add an empty line with each save.
const typedCss = (theme: Theme): string => (theme.css?.content || '').replace(/\r?\n$/, '');

// Lists a theme that was saved just now, its custom CSS as the file holds it. It replaces a matching
// theme in place so list order holds, or is added at the end.
const putTheme = (listed: Theme[], saved: Theme): Theme[] => {
  const stored = saved.css?.content
    ? { ...saved, css: { content: `${saved.css.content}\n` } }
    : saved;
  const index = listed.findIndex((theme) => theme.meta.id === stored.meta.id);
  if (index === -1) return [...listed, stored];
  const next = [...listed];
  next[index] = stored;
  return next;
};

const ThemeManager: React.FC<ThemeManagerProps> = ({ isAdmin }) => {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();
  const mockModeReason = mockMode ? t('management.sections.settings.mockModeActive') : '';
  const { addNotification } = useNotifications();
  const { notifyError } = useErrorHandler();
  const { notifySuccess } = useNotifySuccess();

  // State Management
  const [themes, setThemes] = useState<Theme[]>([]);
  const [loadError, setLoadError] = useState<string | null>(null);
  // Until one read of the whole list worked, nobody knows how many custom themes there are.
  const [listRead, setListRead] = useState(false);
  const [currentTheme, setCurrentTheme] = useState('dark-default');
  const { isLoading, setLoading, hasInitiallyLoaded, markLoaded } = useManagerLoading(false);
  const [isUploading, setIsUploading] = useState(false);
  const [dragActive, setDragActive] = useState(false);
  const previewTheme = useThemePreview();
  const [createModalOpen, setCreateModalOpen] = useState(false);
  const [editModalOpen, setEditModalOpen] = useState(false);
  const [editSaving, setEditSaving] = useState(false);
  const [createSaving, setCreateSaving] = useState(false);
  const [editSaveError, setEditSaveError] = useState<FailureAttempt | null>(null);
  const [createSaveError, setCreateSaveError] = useState<FailureAttempt | null>(null);
  // The themes a delete dialog was opened for, as they were listed then: each press names the same
  // files and versions, so a repeat cannot delete a theme that somebody stored meanwhile.
  const [themePendingDeletion, setThemePendingDeletion] = useState<Theme | null>(null);
  // A failed press of "Delete all" can leave a theme deleted whose cleanup on the server did not
  // finish, so the next press asks for all of them again.
  const [cleanupThemesPending, setCleanupThemesPending] = useState<Theme[] | null>(null);
  const [deleting, setDeleting] = useState(false);
  // Shared by both delete dialogs, which are never open together.
  const [deleteError, setDeleteError] = useState<ChangeFailure | null>(null);
  const shownThemeDeletion = useHeldValue(themePendingDeletion);
  const [editingTheme, setEditingTheme] = useState<Theme | null>(null);
  const [themeManagementExpanded, setThemeManagementExpanded] = useState(true);
  const [customizeExpanded, setCustomizeExpanded] = useState(false);
  const [themeActionMenu, setThemeActionMenu] = useState<string | null>(null);
  useAccordionGroupItem('theme-management', themeManagementExpanded, () =>
    setThemeManagementExpanded((prev) => !prev)
  );
  useAccordionGroupItem('theme-customize', customizeExpanded, () =>
    setCustomizeExpanded((prev) => !prev)
  );

  const [editedTheme, setEditedTheme] = useState<EditableTheme>({
    name: '',
    description: '',
    author: '',
    version: '1.0.0',
    isDark: true,
    customCSS: ''
  });
  const [newTheme, setNewTheme] = useState<EditableTheme>({
    name: '',
    description: '',
    author: '',
    version: '1.0.0',
    isDark: true,
    customCSS: ''
  });

  const fileInputRef = useRef<HTMLInputElement>(null);
  const themesRequestRef = useRef(0);
  const themeChanges = useRef<Promise<boolean>>(Promise.resolve(true));
  const themeRequest = useRef(0);
  const editSavingRef = useRef(false);
  const createSavingRef = useRef(false);
  // Another window can choose a theme while a save runs, so the end of a save reads the choice here.
  const currentThemeRef = useRef(currentTheme);
  currentThemeRef.current = currentTheme;
  // The first save of a community theme makes `editingTheme` its copy, while the original stays the
  // theme in use until the dialog closes.
  const openedThemeIdRef = useRef<string | null>(null);
  const [savedForm, setSavedForm] = useState<EditableTheme | null>(null);
  const [saveUnanswered, setSaveUnanswered] = useState(false);
  // The new theme, or the copy of a community theme, that the open dialog stored: the next Save edits it.
  const createdThemeRef = useRef<StoredTheme | null>(null);

  // Get theme preference from SessionPreferencesContext
  const { currentPreferences, setOptimisticPreference, resyncPreferences } =
    useSessionPreferences();

  // Sync currentTheme with context when it changes (handles SignalR updates). It names the chosen
  // theme during a preview too
  useEffect(() => {
    if (currentPreferences?.selectedTheme) {
      setCurrentTheme(currentPreferences.selectedTheme);
    }
  }, [currentPreferences?.selectedTheme]);

  // Load themes on mount
  useEffect(() => {
    void loadThemes();

    // Load preview state first
    if (previewTheme) {
      // If in preview mode, restore the original theme as the "current" theme
      const originalTheme = themeService.getOriginalThemeBeforePreview();
      if (originalTheme) setCurrentTheme(originalTheme);
    } else {
      // Not in preview mode, use the currently applied theme
      const saved = themeService.getCurrentThemeId();
      if (saved) setCurrentTheme(saved);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Handler Functions
  const loadThemes = useCallback(async () => {
    // Mount, reconnect, the reloads after each action and Retry can overlap; only the newest
    // request writes the list, the error or the loading state.
    const request = ++themesRequestRef.current;
    // A failure on screen stays until this read answers, so its Retry keeps the box.
    setLoading(true);
    try {
      const { themes: data, loadError: themesError } = await themeService.loadThemes();
      if (request !== themesRequestRef.current) return;
      if (themesError === null) {
        setThemes(data);
        setListRead(true);
      } else {
        setThemes((existing) => [
          ...data,
          ...existing.filter((theme) => !data.some((next) => next.meta.id === theme.meta.id))
        ]);
      }
      setLoadError(themesError);
    } catch (error) {
      if (request !== themesRequestRef.current) return;
      setLoadError(getErrorMessage(error));
    } finally {
      if (request === themesRequestRef.current) {
        markLoaded();
      }
    }
  }, [setLoading, markLoaded]);

  // What a dialog shows for a save that failed. One with no answer may still be stored, so the list
  // is read again to show what the server kept.
  const saveFailureText = (error: unknown): string => {
    if (!isUnansweredError(error)) return getErrorMessage(error);
    void loadThemes();
    return t('common.errors.changeNoAnswer');
  };

  const { on, off, isConnected } = useSignalR();
  // A list that failed while the connection was down reloads once it is back
  useReconnectRefetch(isConnected, () => void loadThemes());

  // A theme that another window added, edited or deleted
  useEffect(() => {
    const handleThemesChanged = () => void loadThemes();
    on('ThemesChanged', handleThemesChanged);
    return () => off('ThemesChanged', handleThemesChanged);
  }, [on, off, loadThemes]);

  // Reports whether the choice actually stuck. The slider needs the answer: it has to stay on the
  // stop it was on when a save fails, or the next release of that same stop is read as a repeat
  // and silently dropped.
  // Choices and previews run one at a time: each downloads a custom theme over the network, so an
  // older one could otherwise paint after a newer one, and a preview started beside a choice
  // would save the theme the choice is replacing as the one to return to.
  const runInTurn = (work: () => Promise<boolean>): Promise<boolean> => {
    const change = themeChanges.current.then(work);
    themeChanges.current = change;
    return change;
  };

  // Runs in the same turn queue as previews. A choice a newer one replaced before its turn is
  // skipped and answers 'failed'.
  const saveThemeChoice = async (
    themeId: string,
    action: string,
    loadFailureKey:
      | 'management.themes.notifications.preferenceChangeFailed'
      | 'management.themes.notifications.updateFailed' = 'management.themes.notifications.preferenceChangeFailed'
  ): Promise<SaveAnswer> => {
    const request = ++themeRequest.current;
    let outcome: SaveAnswer = 'failed';
    await runInTurn(async (): Promise<boolean> => {
      if (request !== themeRequest.current) return false;
      outcome = await applyThemeChoice(themeId, action, loadFailureKey);
      return outcome !== 'failed';
    });
    return outcome;
  };

  const handleThemeChange = async (themeId: string): Promise<boolean> =>
    (await saveThemeChoice(themeId, t('management.themes.actions.applyTheme'))) !== 'failed';

  const applyThemeChoice = async (
    themeId: string,
    action: string,
    loadFailureKey:
      | 'management.themes.notifications.preferenceChangeFailed'
      | 'management.themes.notifications.updateFailed' = 'management.themes.notifications.preferenceChangeFailed'
  ): Promise<SaveAnswer> => {
    if (authService.authMode === 'guest') {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t('management.themes.notifications.guestCannotChange'),
        details: { notificationType: 'error' }
      });
      return 'failed';
    }
    // Downloaded before the save: a preference stored for a theme that then fails to load would
    // leave the page on the old theme and the next reload on the new one
    let theme: Theme | null;
    try {
      theme = await themeService.getTheme(themeId);
    } catch (error) {
      notifyError(t(loadFailureKey), error, {
        logLabel: 'Failed to load theme:'
      });
      return 'failed';
    }
    if (!theme) {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t(loadFailureKey),
        details: { notificationType: 'error' }
      });
      return 'failed';
    }
    try {
      let saved: SaveAnswer = 'saved';
      if (isAdmin) {
        saved = await preferencesService.setPreference('selectedTheme', themeId);
        // A save with no answer may still be stored: the pick is applied like a saved one, and the
        // preferences read below settles it.
        if (saved === 'failed') {
          addNotification({
            type: 'generic',
            status: 'failed',
            message: t('management.themes.notifications.failedToSave'),
            details: { notificationType: 'error' }
          });
          // Applying it anyway would leave the running app and the stored preference disagreeing,
          // and the disagreement would only surface on the next reload
          return 'failed';
        }
      }
      themeService.applyTheme(theme);
      setCurrentTheme(themeId);
      // Tell the context too: until the server's broadcast lands it still names the OLD theme, and
      // everything that reads the choice from it would show that one for a round-trip.
      setOptimisticPreference('selectedTheme', themeId);
      // Committing a theme ends any preview that was running. Clearing it raises the
      // preview-change event, which is how the header's stop-preview button knows to disappear
      themeService.clearPreviewTheme();
      themeService.clearOriginalThemeBeforePreview();
      if (saved === 'noAnswer') {
        notifyError(action, t('common.errors.changeNoAnswer'));
        // A row that names another theme is announced by the read and painted by the theme service.
        void resyncPreferences();
      }
      return saved;
    } catch (error) {
      // The slider snapping back to the previous stop is the only other sign anything went wrong.
      notifyError(t('management.themes.notifications.failedToSave'), error, {
        logLabel: 'Failed to change theme:'
      });
      return 'failed';
    }
  };

  // The slider repaints on every stop it passes. Those passes are not choices, so this repaints
  // the page and notifies every live consumer without touching localStorage or the service's
  // current theme - a drag interrupted by a reload has to come back on the saved theme
  const handleThemeScrub = useCallback((theme: Theme) => {
    themeService.applyTheme(theme, { persist: false });
  }, []);

  const handlePreview = async (themeId: string): Promise<void> => {
    if (authService.authMode === 'guest') {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t('management.themes.notifications.guestCannotPreview'),
        details: { notificationType: 'error' }
      });
      return;
    }
    // Read at the click: by its turn a choice that ran first may already have ended the preview,
    // and a stop must not turn into a new start
    const stopping = previewTheme === themeId;
    // Entering and leaving a preview both repaint in place: setTheme rebuilds the theme style
    // element, and the preview-state change raises the event the header's button listens on
    await runInTurn(async (): Promise<boolean> => {
      try {
        if (stopping) {
          await themeService.stopPreview();
        } else {
          // The theme to return to: the chosen one at this turn, which a choice queued ahead may
          // have just stored. Read before the download and stored with the preview id after the
          // paint, because the header's stop runs outside this queue and can end the running preview
          // while the download is out
          const originalThemeId = themeService.getThemeAfterPreview();
          // A theme deleted in another window answers 404 and paints nothing, so no preview starts
          if (!(await themeService.setTheme(themeId))) {
            notifyError(t('management.themes.notifications.previewFailed'));
            return false;
          }
          // A preview that still runs has its theme to return to already, or a newer one pushed since
          if (!themeService.getPreviewTheme()) {
            themeService.setOriginalThemeBeforePreview(originalThemeId);
          }
          themeService.setPreviewTheme(themeId);
        }
        return true;
      } catch (err: unknown) {
        notifyError(t('management.themes.notifications.previewFailed'), err);
        return false;
      }
    });
  };

  const fillEditForm = (theme: Theme) => {
    setEditingTheme(theme);
    setEditedTheme({
      name: theme.meta.name,
      description: theme.meta.description || '',
      author: theme.meta.author || '',
      version: theme.meta.version || '1.0.0',
      isDark: theme.meta.isDark ?? true,
      ...theme.colors,
      customCSS: typedCss(theme)
    });
  };

  // Sends a theme's file. With `expectedVersion` it replaces the stored theme of that version, in the
  // file it was listed from, and with `createOnly` it never replaces one.
  const uploadTheme = async (
    theme: Theme,
    fields: { expectedVersion?: string; createOnly?: boolean; keepId?: boolean }
  ): Promise<SaveResult<StoredTheme, ThemeFile>> => {
    const body = uploadBody(themeService.exportTheme(theme), `${theme.meta.id}.toml`);
    if (fields.expectedVersion) {
      body.append('expectedVersion', fields.expectedVersion);
      if (theme.fileName) body.append('fileName', theme.fileName);
    }
    if (fields.createOnly) body.append('createOnly', 'true');
    if (fields.keepId) body.append('keepId', 'true');
    const response = await fetch(
      `${API_BASE}/themes/upload`,
      ApiService.getFetchOptions({
        method: 'POST',
        body,
        signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
      })
    );
    if (response.status === 409) {
      const current = await ApiService.readRefusedSave<ThemeFile>(response);
      if (current) return { status: 'stale', current };
    }
    await assertOk(response);
    return { status: 'saved', saved: (await response.json()) as StoredTheme };
  };

  // The new theme whose save got no answer, so nobody knows whether it was stored.
  const unansweredThemeRef = useRef<Theme | null>(null);

  // A new theme that was stored without an answer has the name `next` asks for, so `next` would be
  // refused. Sent again as it was, the server answers with the theme it kept, and `next` edits that one.
  const findUnansweredTheme = async (next: Theme, keepId: boolean): Promise<void> => {
    const unanswered = unansweredThemeRef.current;
    if (!unanswered || themeService.exportTheme(unanswered) === themeService.exportTheme(next)) {
      return;
    }
    try {
      const answer = await uploadTheme(unanswered, { createOnly: true, keepId });
      if (answer.status === 'saved') createdThemeRef.current = answer.saved;
    } catch (error) {
      // Refused: another theme has that name, or somebody changed the stored one. `next` is then sent
      // as a new theme and gets the server's own answer.
      if (!(error instanceof ApiError && error.status >= 400 && error.status < 500)) throw error;
    }
    unansweredThemeRef.current = null;
  };

  const { save, latest, refusal, putBack, startOver } = useRefusedSave<
    EditableTheme,
    string,
    ThemeFile
  >({
    values: editedTheme,
    send: async (values, from) => {
      const target = editingTheme!;
      const answer = await uploadTheme(
        themeFromEdit(target, values),
        // One copy per community theme: a second one is refused, whatever its name
        target.meta.isCommunityTheme && !from.version
          ? { createOnly: true, keepId: true }
          : { expectedVersion: from.version }
      );
      if (answer.status === 'saved') return { status: 'saved', saved: answer.saved.version };
      const { current } = answer;
      if (!themeService.parseTomlTheme(current.content)) {
        setEditingTheme((prev) => (prev ? { ...prev, fileVersion: current.version } : prev));
        throw new Error(t('management.themes.errors.unreadable'));
      }
      return answer;
    },
    landed: (current, sent) =>
      current.content === themeService.exportTheme(themeFromEdit(editingTheme!, sent)),
    show: (current) => {
      const theme = themeService.parseStoredTheme(
        current.content,
        createdThemeRef.current?.themeId ?? editingTheme!.meta.id
      );
      if (theme) {
        fillEditForm({
          ...theme,
          fileVersion: current.version,
          // The copy of a community theme is a file of its own, not the one that was opened
          fileName: createdThemeRef.current ? undefined : editingTheme!.fileName
        });
        setEditSaveError(null);
        setSaveUnanswered(false);
      }
    },
    giveBack: setEditedTheme
  });

  const forgetNewTheme = () => {
    createdThemeRef.current = null;
    unansweredThemeRef.current = null;
  };

  const handleEditTheme = (theme: Theme) => {
    startOver();
    forgetNewTheme();
    setEditSaveError(null);
    setSavedForm(null);
    setSaveUnanswered(false);
    openedThemeIdRef.current = theme.meta.id;
    fillEditForm(theme);
    setEditModalOpen(true);
  };

  // Ends an edit that stored theme `savedThemeId`: the theme in use is painted as stored, and a copy
  // takes the place of the community theme it was made from. False when the theme is not in use, or
  // when a message has to stay on screen instead of the reload.
  const reloadOnSavedTheme = async (savedThemeId: string, action: string): Promise<boolean> => {
    const openedThemeId = openedThemeIdRef.current;
    const copied = openedThemeId !== savedThemeId;
    const chosen = currentThemeRef.current;
    const previewed = themeService.getPreviewTheme();
    if (![openedThemeId, savedThemeId].some((id) => id === chosen || id === previewed)) {
      return false;
    }
    if (copied && chosen === openedThemeId) {
      // The copy has an id of its own, so it becomes the stored choice: the reload paints that one.
      // A save without an answer keeps its notice on screen instead of reloading over it.
      const choice = await saveThemeChoice(
        savedThemeId,
        action,
        'management.themes.notifications.updateFailed'
      );
      if (choice !== 'saved') return false;
    } else {
      let painted = false;
      let repaintError: unknown;
      try {
        painted = await themeService.setTheme(savedThemeId);
      } catch (error) {
        repaintError = error;
      }
      // A theme deleted in another window while this save ran answers 404 and paints nothing
      if (!painted) {
        notifyError(t('management.themes.notifications.updateFailed'), repaintError);
        return false;
      }
      // The reload paints a running preview, so a copied theme is previewed as its copy. Read now:
      // another window may have ended the preview, or may be the one that shows it.
      if (copied && themeService.getPreviewTheme() === openedThemeId) {
        themeService.setPreviewTheme(
          savedThemeId,
          themeService.getPreviewShownHere() === openedThemeId
        );
      }
    }
    window.location.reload();
    return true;
  };

  const handleSaveEditedTheme = async () => {
    if (!editingTheme || editSavingRef.current) return;

    const savedFromTheme = editingTheme;
    const written = themeFromEdit(savedFromTheme, editedTheme);
    const copies = savedFromTheme.meta.isCommunityTheme === true;

    editSavingRef.current = true;
    setEditSaving(true);
    let answer: SaveResult<string, ThemeFile>;
    try {
      if (copies) await findUnansweredTheme(written, true);
      answer = await save({
        version: copies ? createdThemeRef.current?.version : savedFromTheme.fileVersion,
        content: themeService.exportTheme(savedFromTheme)
      });
    } catch (error) {
      if (isUnansweredError(error)) {
        setSaveUnanswered(true);
        if (copies && !createdThemeRef.current) unansweredThemeRef.current ??= written;
      }
      setEditSaveError(failedAttempt(saveFailureText(error)));
      notifyError(t('management.themes.notifications.updateFailed'), error, {
        silent: true,
        logLabel: 'Error updating theme'
      });
      return;
    } finally {
      editSavingRef.current = false;
      setEditSaving(false);
    }

    if (answer.status === 'stale') return;

    forgetNewTheme();
    const savedTheme: Theme = { ...written, fileVersion: answer.saved };
    setThemes((listed) => putTheme(listed, savedTheme));
    setEditSaveError(null);
    setSaveUnanswered(false);

    // The fields stay editable while the save runs; an edit made meanwhile stays on screen, unsaved,
    // and the next Save changes the theme stored just now.
    const typed = themeFromEdit(savedFromTheme, latest.current);
    if (themeService.exportTheme(typed) !== themeService.exportTheme(written)) {
      const { name } = savedTheme.meta;
      setEditingTheme(savedTheme);
      setSavedForm({ ...editedTheme, name });
      // A copy is stored under a name of its own, which a name typed meanwhile replaces
      setEditedTheme((form) => (form.name === editedTheme.name ? { ...form, name } : form));
      await loadThemes();
      return;
    }

    setEditModalOpen(false);
    setEditingTheme(null);
    if (
      await reloadOnSavedTheme(
        written.meta.id,
        t('common.notifications.runNameWithTarget', {
          title: t('modals.theme.edit.saveButton'),
          target: written.meta.name
        })
      )
    )
      return;
    await loadThemes();
  };

  const handleCloseEditor = async () => {
    setEditModalOpen(false);
    setEditingTheme(null);
    // Newer text kept the dialog open after a community theme was stored as a copy
    const storedCopy = editingTheme !== null && editingTheme.meta.id !== openedThemeIdRef.current;
    if (storedCopy)
      await reloadOnSavedTheme(
        editingTheme.meta.id,
        t('common.notifications.runNameWithTarget', {
          title: t('modals.theme.edit.saveButton'),
          target: editingTheme.meta.name
        })
      );
  };

  const themeFromCreate = (values: EditableTheme): Theme => {
    const name = values.name.trim();
    // Generate a safe ID from the theme name; a theme this dialog stored already keeps its own
    const themeId =
      createdThemeRef.current?.themeId ??
      name
        .toLowerCase()
        .replace(/[^a-z0-9-_]/g, '-')
        .slice(0, MAX_THEME_ID_LENGTH);
    return toTheme(themeId, { ...values, name });
  };

  const {
    save: saveNewTheme,
    latest: latestNewTheme,
    startOver: startNewTheme
  } = useRefusedSave<EditableTheme, StoredTheme, ThemeFile, StoredTheme | null>({
    values: newTheme,
    send: (values, from) =>
      uploadTheme(
        themeFromCreate(values),
        from ? { expectedVersion: from.version } : { createOnly: true }
      ),
    landed: (current, sent) => current.content === themeService.exportTheme(themeFromCreate(sent)),
    // This dialog keeps the typed text and names the refusal in its message
    show: () => undefined,
    giveBack: () => undefined
  });

  const handleCreateTheme = async () => {
    if (createSavingRef.current) return;
    if (!newTheme.name.trim()) {
      setCreateSaveError(failedAttempt(t('management.themes.notifications.nameRequired')));
      return;
    }

    createSavingRef.current = true;
    setCreateSaving(true);
    let saved: StoredTheme;
    try {
      await findUnansweredTheme(themeFromCreate(newTheme), false);
      const answer = await saveNewTheme(createdThemeRef.current);
      // Another admin edited the theme this dialog stored, and that edit is not written over
      if (answer.status === 'stale') throw new Error(t('common.changedElsewhere.title'));
      saved = answer.saved;
    } catch (error) {
      if (isUnansweredError(error) && !createdThemeRef.current) {
        unansweredThemeRef.current ??= themeFromCreate(newTheme);
      }
      setCreateSaveError(failedAttempt(saveFailureText(error)));
      notifyError(t('management.themes.notifications.createFailed'), error, {
        silent: true,
        logLabel: 'Error creating theme'
      });
      return;
    } finally {
      createSavingRef.current = false;
      setCreateSaving(false);
    }

    const theme = themeFromCreate(newTheme);
    // The server numbers an id that a theme of another name already has
    const created: Theme = {
      ...theme,
      meta: { ...theme.meta, id: saved.themeId },
      fileVersion: saved.version
    };
    setThemes((listed) => putTheme(listed, created));
    setCreateSaveError(null);

    // The fields stay editable while the save runs; an edit made meanwhile stays on screen, unsaved
    const typedTheme = themeFromCreate(latestNewTheme.current);
    if (themeService.exportTheme(typedTheme) !== themeService.exportTheme(theme)) {
      createdThemeRef.current = saved;
      unansweredThemeRef.current = null;
      await loadThemes();
      return;
    }

    setCreateModalOpen(false);
    setNewTheme({
      name: '',
      description: '',
      author: '',
      version: '1.0.0',
      isDark: true,
      customCSS: ''
    });
    await loadThemes();
  };

  const handleDelete = (themeId: string) => {
    setDeleteError(null);
    setThemePendingDeletion(themes.find((theme) => theme.meta.id === themeId) ?? null);
  };

  const deleteTheme = async (theme: Theme, signal: AbortSignal): Promise<void> => {
    // The page lists TOML themes only; a JSON theme, or another TOML file, can have the same id
    const file = new URLSearchParams({
      format: 'toml',
      fileName: theme.fileName ?? `${theme.meta.id}.toml`
    });
    // A theme that somebody changed since the dialog opened answers 409 and stays
    if (theme.fileVersion) file.set('expectedVersion', theme.fileVersion);
    const response = await fetch(
      `${API_BASE}/themes/${theme.meta.id}?${file}`,
      ApiService.getFetchOptions({
        method: 'DELETE',
        signal
      })
    );

    // Handle 404 gracefully - theme might already be deleted
    await assertOkOrGone(response);
  };

  const isChangedMeanwhile = (error: unknown): boolean =>
    error instanceof ApiError && error.status === 409;

  // Deleted themes leave the stored choice, the preview and the list. Answers how the choice save
  // ended, or 'saved' when the choice was not deleted.
  const leaveDeletedThemes = async (deletedIds: string[], action: string): Promise<SaveAnswer> => {
    let choice: SaveAnswer = 'saved';
    if (deletedIds.includes(currentTheme)) {
      choice = await saveThemeChoice('dark-default', action);
      if (choice === 'failed') {
        // The choice showed its own message; the deleted colors must not stay on screen, and a
        // running preview would still point back to the deleted theme. The default is stored before
        // the preview ends, because a window that shows the preview then goes to the stored theme
        await themeService.setTheme('dark-default');
        themeService.clearPreviewTheme();
        themeService.clearOriginalThemeBeforePreview();
        setCurrentTheme('dark-default');
      }
    }
    // Read now, because the choice above ends a running preview. Ending the preview paints the theme
    // it replaced, so the deleted colors do not stay
    const previewedId = themeService.getPreviewTheme();
    if (previewedId !== null && deletedIds.includes(previewedId)) {
      await themeService.stopPreview().catch((err: unknown) => {
        notifyError(t('management.themes.notifications.previewFailed'), err);
      });
    }

    setThemes((existing) => existing.filter((theme) => !deletedIds.includes(theme.meta.id)));
    return choice;
  };

  const confirmDelete = async () => {
    if (!themePendingDeletion) return;

    setDeleting(true);
    try {
      await deleteTheme(themePendingDeletion, AbortSignal.timeout(SAVE_TIMEOUT_MS));
      await leaveDeletedThemes(
        [themePendingDeletion.meta.id],
        t('common.notifications.runNameWithTarget', {
          title: t('modals.theme.delete.confirmButton'),
          target: themePendingDeletion.meta.name
        })
      );
      setThemePendingDeletion(null);
    } catch (error) {
      // The dialog holds the old version, so the next delete starts from the list read below
      const changedMeanwhile = isChangedMeanwhile(error);
      const title = t('management.themes.notifications.deleteFailed');
      if (changedMeanwhile) setThemePendingDeletion(null);
      else setDeleteError(failedWith(changeFailure(title, error)));
      notifyError(title, error, { silent: !changedMeanwhile, logLabel: 'Error deleting theme:' });
    } finally {
      setDeleting(false);
    }
    await loadThemes();
  };

  const cleanupThemes = async () => {
    setDeleteError(null);
    setCleanupThemesPending(customThemes);
  };

  const confirmCleanup = async () => {
    if (!cleanupThemesPending) return;

    setDeleting(true);
    try {
      const deletedIds: string[] = [];
      const failures: unknown[] = [];
      // One limit for all of them: the dialog cannot be closed while they run
      const signal = AbortSignal.timeout(SAVE_TIMEOUT_MS);

      for (const theme of cleanupThemesPending) {
        if (signal.aborted) {
          failures.push(signal.reason);
          break;
        }
        try {
          await deleteTheme(theme, signal);
          deletedIds.push(theme.meta.id);
        } catch (error) {
          failures.push(error);
          if (isUnansweredError(error)) break;
        }
      }

      const choice = await leaveDeletedThemes(deletedIds, t('management.themes.deleteAllCustom'));
      if (failures.length > 0) {
        throw failures.find(isChangedMeanwhile) ?? failures.find(isUnansweredError) ?? failures[0];
      }
      setCleanupThemesPending(null);
      // A reload would take the message of a choice that was not stored off the screen
      if (choice === 'saved') {
        window.location.reload();
        return;
      }
    } catch (error) {
      const changedMeanwhile = isChangedMeanwhile(error);
      const title = t('management.themes.notifications.cleanupFailed');
      if (changedMeanwhile) setCleanupThemesPending(null);
      else setDeleteError(failedWith(changeFailure(title, error)));
      notifyError(title, error, {
        silent: !changedMeanwhile,
        logLabel: 'Error cleaning up themes'
      });
    } finally {
      setDeleting(false);
    }
    await loadThemes();
  };

  // File Upload Handlers
  const handleDrag = (e: React.DragEvent) => {
    e.preventDefault();
    e.stopPropagation();
    if (e.type === 'dragenter' || e.type === 'dragover') {
      setDragActive(true);
    } else if (e.type === 'dragleave') {
      setDragActive(false);
    }
  };

  const handleDrop = (e: React.DragEvent) => {
    e.preventDefault();
    e.stopPropagation();
    setDragActive(false);
    if (!mockMode && e.dataTransfer.files[0]) {
      handleFile(e.dataTransfer.files[0]);
    }
  };

  const handleFile = async (file: File) => {
    if (isUploading) return;
    if (!file.name.endsWith('.toml')) {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t('management.themes.notifications.uploadToml'),
        details: { notificationType: 'error' }
      });
      return;
    }

    if (file.size > 1024 * 1024) {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t('management.themes.notifications.fileTooLarge'),
        details: { notificationType: 'error' }
      });
      return;
    }

    setIsUploading(true);
    setLoading(true);
    try {
      const formData = new FormData();
      formData.append('file', file);

      const response = await fetch(
        `${API_BASE}/themes/upload`,
        ApiService.getFetchOptions({
          method: 'POST',
          body: formData
        })
      );

      await assertOk(response);

      notifySuccess(t('management.themes.notifications.uploadSuccess'));
      await loadThemes();
    } catch (error: unknown) {
      if (isUnansweredError(error)) {
        notifyError(t('management.themes.uploadCustomTheme'), t('common.errors.changeNoAnswer'));
        await loadThemes();
      } else {
        notifyError(t('management.themes.notifications.uploadFailed'), error);
      }
    } finally {
      setIsUploading(false);
      setLoading(false);
    }
  };

  const handleExportTheme = (theme: Theme) => {
    const css = typedCss(theme);
    const toml = themeService.exportTheme({ ...theme, css: css ? { content: css } : undefined });
    downloadTextFile(toml, `${theme.meta.id}.toml`, 'text/plain');
  };

  const downloadSampleTheme = () => {
    const sampleTheme = themes.find((t) => t.meta.id === 'dark-default');
    if (sampleTheme) {
      handleExportTheme(sampleTheme);
    }
  };

  // Utility Functions
  const isSystemTheme = (themeId: string) =>
    ['dark-default', 'light-default', 'graphite'].includes(themeId);

  // Open Create Modal with current theme colors as defaults
  const openCreateModal = () => {
    const currentThemeData = themes.find((t) => t.meta.id === currentTheme);
    if (currentThemeData) {
      setNewTheme({
        name: '',
        description: '',
        author: '',
        version: '1.0.0',
        isDark: currentThemeData.meta.isDark ?? true,
        ...currentThemeData.colors,
        customCSS: ''
      });
    }
    startNewTheme();
    forgetNewTheme();
    setCreateSaveError(null);
    setCreateModalOpen(true);
  };

  // Get current theme data for display
  const currentThemeData = themes.find((t) => t.meta.id === (previewTheme || currentTheme));

  // Separate themes by type
  const systemThemes = themes.filter((t) => isSystemTheme(t.meta.id));
  const customThemes = themes.filter((t) => !isSystemTheme(t.meta.id));

  // Every built-in theme is a stop on one slider, darkest first, so the control reads as a single
  // axis of how dark you want the app. Imported and custom themes keep their own cards. Nothing
  // is listed by id here, so a fourth built-in slots in at its own lightness. Below two stops
  // there is nothing to slide across, so a lone built-in stays a card.
  const sliderStops =
    systemThemes.length > 1
      ? [...systemThemes].sort((a: Theme, b: Theme) => themeLightness(a) - themeLightness(b))
      : [];
  const sliderThemeIds = new Set<string>(sliderStops.map((theme: Theme) => theme.meta.id));
  const cardThemes = themes.filter((theme: Theme) => !sliderThemeIds.has(theme.meta.id));

  // Shared by the active-theme readout and the picker below it so a theme is named the same way in
  // both places
  const themeLabel = (theme: Theme): string => {
    const system = isSystemTheme(theme.meta.id) ? ` (${t('management.themes.systemBadge')})` : '';
    const preview =
      previewTheme === theme.meta.id ? ` (${t('management.themes.previewBadge')})` : '';
    return `${theme.meta.name}${system}${preview}`;
  };

  const helpContent = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.themes.help.aboutTitle')}>
        {t('management.themes.summary')}
      </HelpSection>

      <HelpSection title={t('management.themes.help.themeTypes.title')} variant="subtle">
        <HelpDefinition
          items={[
            {
              term: t('management.themes.help.themeTypes.system.term'),
              description: t('management.themes.help.themeTypes.system.description')
            },
            {
              term: t('management.themes.help.themeTypes.custom.term'),
              description: t('management.themes.help.themeTypes.custom.description')
            }
          ]}
        />
      </HelpSection>

      <HelpSection title={t('management.themes.help.previewMode.title')} variant="subtle">
        {t('management.themes.help.previewMode.description')}
      </HelpSection>

      <HelpNote type="info">{t('management.themes.help.note')}</HelpNote>
    </HelpPopover>
  );

  const customizeHelpContent = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.themes.help.customizeTitle')}>
        {t('management.themes.customizeSummary')}
      </HelpSection>
    </HelpPopover>
  );

  const themeManagementActions = (
    <SectionHeaderActions>
      {loadError !== null && !themeManagementExpanded && <SectionErrorChip />}
      {previewTheme && authService.authMode !== 'guest' && (
        <SectionHeaderChip variant="warning">
          {t('management.themes.previewBadge')}
        </SectionHeaderChip>
      )}
      <SectionActionsMenu label={t('management.actions.menuLabel')}>
        {(close) => (
          <>
            <DisabledActionGate
              disabled={mockMode}
              reason={mockModeReason}
              label={t('management.themes.createNewTheme')}
              position="left"
              className="block w-full"
            >
              <ActionMenuItem
                icon={<Plus className="w-3.5 h-3.5" />}
                disabled={!isAdmin || mockMode}
                onClick={() => {
                  openCreateModal();
                  close();
                }}
              >
                {t('management.themes.createNewTheme')}
              </ActionMenuItem>
            </DisabledActionGate>
            <ActionMenuItem
              icon={<RefreshCw className="w-3.5 h-3.5" />}
              disabled={isLoading}
              onClick={() => {
                // A file replaced in the themes folder is announced by nobody
                void themeService.repaintThemeInUse();
                void loadThemes();
                close();
              }}
            >
              {t('management.themes.refreshThemes')}
            </ActionMenuItem>
            {isAdmin && (
              <>
                <ActionMenuDivider />
                <DisabledActionGate
                  disabled={mockMode}
                  reason={mockModeReason}
                  label={t('management.themes.deleteAllCustom')}
                  position="left"
                  className="block w-full"
                >
                  <ActionMenuDangerItem
                    icon={<Sparkles className="w-3.5 h-3.5" />}
                    disabled={isLoading || customThemes.length === 0 || mockMode}
                    onClick={() => {
                      void cleanupThemes();
                      close();
                    }}
                  >
                    {t('management.themes.deleteAllCustom')}
                  </ActionMenuDangerItem>
                </DisabledActionGate>
              </>
            )}
          </>
        )}
      </SectionActionsMenu>
    </SectionHeaderActions>
  );

  const deleteErrorBox = deleteError !== null && (
    <Alert key={deleteError.attempt} color="error" icon={null} title={deleteError.title}>
      {deleteError.text}
    </Alert>
  );

  return (
    <>
      <div>
        <GroupHeading
          label={t('management.sections.theme.groupAppearance')}
          actions={<AccordionGroupToggle />}
        />

        <div className="space-y-4">
          <AccordionSection
            title={t('management.themes.title')}
            titleAccessory={helpContent}
            icon={Palette}
            isExpanded={themeManagementExpanded}
            onToggle={() => setThemeManagementExpanded((prev) => !prev)}
            badge={themeManagementActions}
          >
            <div className="space-y-6">
              {authService.authMode === 'guest' && (
                <Alert color="info">
                  <div>
                    <p className="text-sm font-medium mb-1">
                      {t('management.themes.guestMode.title')}
                    </p>
                    <p className="text-sm">{t('management.themes.guestMode.description')}</p>
                  </div>
                </Alert>
              )}

              {loadError && (
                <ErrorBlock
                  title={t('management.themes.notifications.loadFailed')}
                  message={loadError}
                  retryLabel={t('common.retry')}
                  onRetry={() => loadThemes()}
                  retrying={isLoading}
                />
              )}

              <div className="p-4 rounded-lg border bg-themed-tertiary border-themed-secondary">
                <div className="flex items-center gap-2 mb-4">
                  <Settings2 className="w-4 h-4 text-themed-accent" />
                  <span className="text-sm font-medium text-themed-primary">
                    {t('management.themes.activeTheme')}
                  </span>
                </div>

                <div className="flex flex-col sm:flex-row sm:items-center gap-3 sm:gap-4">
                  {/* The name is stated outright rather than read off the picker below, because the
                      picker no longer carries the built-in themes and so cannot show one as its
                      value */}
                  <p className="flex-1 min-w-0 truncate text-sm font-medium text-themed-primary">
                    {currentThemeData
                      ? themeLabel(currentThemeData)
                      : t('management.themes.selectTheme')}
                  </p>
                  {/* On a phone the swatches have a line of their own, held until the themes are read. */}
                  {!currentThemeData && !hasInitiallyLoaded && (
                    <div className="flex gap-0.5 flex-shrink-0" aria-hidden="true">
                      {Array.from({ length: 3 }, (_, i) => (
                        <div key={i} className="w-5 h-5 rounded skeleton-shimmer" />
                      ))}
                    </div>
                  )}
                  {currentThemeData && (
                    <div className="flex items-center gap-2 flex-shrink-0">
                      {currentThemeData.meta.isDark ? (
                        <Moon className="w-4 h-4 text-themed-muted" />
                      ) : (
                        <Sun className="w-4 h-4 text-themed-muted" />
                      )}
                      <div className="flex gap-0.5">
                        {[
                          currentThemeData.colors.primaryColor,
                          currentThemeData.colors.secondaryColor,
                          currentThemeData.colors.accentColor
                        ]
                          .filter(Boolean)
                          .map((color, i) => (
                            <div
                              key={i}
                              className="w-5 h-5 rounded"
                              style={{ backgroundColor: color }}
                            />
                          ))}
                      </div>
                    </div>
                  )}
                </div>

                {/* The slider holds every built-in, so listing them here as well would give the
                    same choice two controls. What is left is the community and custom themes, and
                    on an install with none of those there is nothing to choose between, so the
                    picker is not rendered at all rather than opening onto an empty list */}
                {cardThemes.length > 0 && (
                  <div className="mt-3">
                    <EnhancedDropdown
                      options={cardThemes.map((theme: Theme) => ({
                        value: theme.meta.id,
                        label: themeLabel(theme)
                      }))}
                      value={previewTheme || currentTheme}
                      onChange={handleThemeChange}
                      placeholder={t('management.themes.selectTheme')}
                      className="w-full"
                      disabled={authService.authMode === 'guest'}
                    />
                  </div>
                )}

                {previewTheme && authService.authMode !== 'guest' && (
                  <p className="text-xs mt-2 text-themed-warning">
                    {t('management.themes.previewActive')}
                  </p>
                )}
              </div>

              <div>
                <div className="flex flex-wrap items-center justify-between gap-2 mb-3">
                  <h4 className="text-sm font-medium text-themed-secondary">
                    {t('management.themes.installedThemes')}
                  </h4>
                  <span className="text-xs text-themed-muted">
                    {!hasInitiallyLoaded ? (
                      <span className="text-skeleton skeleton-shimmer w-24" aria-hidden="true" />
                    ) : (
                      <>
                        {systemThemes.length} {t('management.themes.system')}
                        {listRead && `, ${customThemes.length} ${t('management.themes.custom')}`}
                      </>
                    )}
                  </span>
                </div>
                {!hasInitiallyLoaded ? (
                  // The slider of `ThemeSlider`, which every install shows, drawn with bars.
                  <div role="status" aria-live="polite" aria-busy="true">
                    <span className="sr-only">{t('management.themes.loadingThemes')}</span>
                    <div className="theme-slider well-surface" aria-hidden="true">
                      <div className="theme-slider-head">
                        <span className="text-skeleton skeleton-shimmer w-32" />
                        <span className="theme-slider-value">
                          <span className="text-skeleton skeleton-shimmer w-20" />
                        </span>
                      </div>
                      <div className="h-6 rounded skeleton-shimmer" />
                      <div className="h-11 flex items-center">
                        <div className="h-1.5 w-full rounded skeleton-shimmer" />
                      </div>
                      <div className="theme-slider-stops">
                        {Array.from({ length: 3 }, (_, i) => (
                          <span key={i} className="theme-slider-stop">
                            <span className="text-skeleton skeleton-shimmer w-3/5" />
                          </span>
                        ))}
                      </div>
                      <p className="theme-slider-hint">
                        <span className="text-skeleton skeleton-shimmer w-1/2" />
                      </p>
                    </div>
                  </div>
                ) : (
                  <div className="space-y-3">
                    {sliderStops.length > 0 && (
                      <ThemeSlider
                        stops={sliderStops}
                        activeThemeId={previewTheme || currentTheme}
                        activeTheme={currentThemeData ?? null}
                        disabled={authService.authMode === 'guest'}
                        onScrub={handleThemeScrub}
                        onCommit={handleThemeChange}
                      />
                    )}
                    {/* With every built-in behind the slider a fresh install has no cards at all,
                        and an empty grid would still take a row gap under the slider */}
                    {cardThemes.length > 0 && (
                      <div className="grid grid-cols-1 lg:grid-cols-2 gap-3">
                        {cardThemes.map((theme) => (
                          <ThemeCard
                            key={theme.meta.id}
                            theme={theme}
                            isActive={currentTheme === theme.meta.id && !previewTheme}
                            isPreviewing={previewTheme === theme.meta.id}
                            isSystem={isSystemTheme(theme.meta.id)}
                            isAdmin={isAdmin}
                            isGuest={authService.authMode === 'guest'}
                            themeActionMenu={themeActionMenu}
                            currentMenuId={theme.meta.id}
                            onApplyTheme={handleThemeChange}
                            onPreview={handlePreview}
                            onEdit={handleEditTheme}
                            onExport={handleExportTheme}
                            onDelete={handleDelete}
                            onMenuToggle={setThemeActionMenu}
                          />
                        ))}
                      </div>
                    )}
                  </div>
                )}
              </div>

              {isAdmin && (
                <div>
                  <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-2 mb-3">
                    <h4 className="text-sm font-medium text-themed-secondary">
                      {t('management.themes.uploadCustomTheme')}
                    </h4>
                    <Button
                      variant="filled"
                      color="secondary"
                      size="sm"
                      onClick={downloadSampleTheme}
                      className="self-start sm:self-auto"
                    >
                      {t('management.themes.downloadSample')}
                    </Button>
                  </div>
                  <div
                    className={`rounded-lg p-6 text-center transition border-2 border-dashed ${
                      dragActive
                        ? 'border-themed-focus bg-themed-secondary'
                        : 'border-themed-secondary'
                    }`}
                    onDragEnter={handleDrag}
                    onDragLeave={handleDrag}
                    onDragOver={handleDrag}
                    onDrop={handleDrop}
                  >
                    <div className="w-12 h-12 rounded-lg mx-auto mb-3 flex items-center justify-center bg-themed-tertiary">
                      <FileText className="w-6 h-6 text-themed-muted" />
                    </div>
                    <p className="text-sm text-themed-secondary mb-1">
                      {t('management.themes.dropzone.title')}
                    </p>
                    <p className="text-xs text-themed-muted mb-3">
                      {t('management.themes.dropzone.format')}
                    </p>
                    <input
                      ref={fileInputRef}
                      type="file"
                      accept=".toml"
                      onChange={(e) => {
                        const file = e.target.files?.[0];
                        // The browser reports no change when the file it still holds is picked again
                        e.target.value = '';
                        if (file) handleFile(file);
                      }}
                      className="hidden"
                    />
                    <DisabledActionGate
                      disabled={mockMode}
                      reason={mockModeReason}
                      label={t('management.themes.browseFiles')}
                      className="flex"
                    >
                      <Button
                        variant="filled"
                        color="primary"
                        size="sm"
                        onClick={() => fileInputRef.current?.click()}
                        disabled={mockMode}
                        loading={isUploading}
                      >
                        {t('management.themes.browseFiles')}
                      </Button>
                    </DisabledActionGate>
                  </div>
                </div>
              )}

              {!isAdmin && <Alert color="warning">{t('management.themes.authRequired')}</Alert>}
            </div>
          </AccordionSection>

          <CommunityThemeImporter
            isAdmin={isAdmin}
            onThemeImported={() => loadThemes()}
            installedThemes={themes}
            autoCheckUpdates={true}
          />

          <AccordionSection
            title={t('management.themes.tabs.customize')}
            titleAccessory={customizeHelpContent}
            icon={Brush}
            isExpanded={customizeExpanded}
            onToggle={() => setCustomizeExpanded((prev) => !prev)}
          >
            <div className="space-y-4">
              <Alert color="info">{t('management.themes.customize.selectThemeHint')}</Alert>

              <div className="p-4 rounded-lg border bg-themed-tertiary border-themed-secondary">
                <h4 className="text-sm font-semibold text-themed-primary mb-3">
                  {t('management.themes.customize.quickActions')}
                </h4>
                <div className="flex flex-col sm:flex-row gap-2 sm:flex-wrap">
                  <DisabledActionGate
                    disabled={mockMode}
                    reason={mockModeReason}
                    label={t('management.themes.customize.createNewTheme')}
                    className="block w-full sm:w-auto"
                  >
                    <Button
                      variant="default"
                      size="sm"
                      onClick={openCreateModal}
                      disabled={!isAdmin || mockMode}
                      className="w-full sm:w-auto"
                    >
                      {t('management.themes.customize.createNewTheme')}
                    </Button>
                  </DisabledActionGate>
                  <Button
                    variant="default"
                    size="sm"
                    onClick={downloadSampleTheme}
                    className="w-full sm:w-auto"
                  >
                    {t('management.themes.customize.downloadSample')}
                  </Button>
                  {themes.find((t) => t.meta.id === currentTheme) &&
                    !isSystemTheme(currentTheme) && (
                      <DisabledActionGate
                        disabled={mockMode}
                        reason={mockModeReason}
                        label={t('management.themes.customize.editCurrentTheme')}
                        className="block w-full sm:w-auto"
                      >
                        <Button
                          variant="default"
                          size="sm"
                          onClick={() =>
                            handleEditTheme(themes.find((t) => t.meta.id === currentTheme)!)
                          }
                          disabled={!isAdmin || mockMode}
                          className="w-full sm:w-auto"
                        >
                          {t('management.themes.customize.editCurrentTheme')}
                        </Button>
                      </DisabledActionGate>
                    )}
                </div>
              </div>

              <div className="p-4 rounded-lg border bg-themed-tertiary border-themed-secondary">
                <h4 className="text-sm font-semibold text-themed-primary mb-2">
                  {t('management.themes.customize.colorGroups')}
                </h4>
                <p className="text-xs text-themed-muted mb-4">
                  {t('management.themes.customize.colorGroupsInfo', {
                    totalColors: colorGroups.reduce((acc, g) => acc + g.colors.length, 0),
                    groupCount: colorGroups.length
                  })}
                </p>
                <div className="grid grid-cols-1 md:grid-cols-2 gap-2">
                  {colorGroups.map((group) => {
                    const Icon = group.icon;
                    return (
                      <div key={group.name} className="flex items-start gap-3 p-3 rounded-lg">
                        <div className="w-8 h-8 rounded-lg flex items-center justify-center flex-shrink-0 bg-themed-secondary">
                          <Icon className="w-4 h-4 text-themed-accent" />
                        </div>
                        <div className="min-w-0">
                          <span className="text-sm text-themed-primary font-medium capitalize block">
                            {group.name.replace(/([A-Z])/g, ' $1').trim()}
                          </span>
                          <span className="text-xs text-themed-muted">
                            {group.colors.length} {t('management.themes.customize.colors')}
                          </span>
                        </div>
                      </div>
                    );
                  })}
                </div>
              </div>
            </div>
          </AccordionSection>
        </div>
      </div>

      <CreateThemeModal
        opened={createModalOpen}
        onClose={() => {
          setCreateModalOpen(false);
          setCreateSaveError(null);
        }}
        onSave={handleCreateTheme}
        isAdmin={isAdmin}
        newTheme={newTheme}
        setNewTheme={setNewTheme}
        loading={createSaving}
        saveError={createSaveError}
      />

      <EditThemeModal
        opened={editModalOpen}
        onClose={handleCloseEditor}
        onSave={handleSaveEditedTheme}
        isAdmin={isAdmin}
        editingTheme={editingTheme}
        editedTheme={editedTheme}
        setEditedTheme={setEditedTheme}
        refusal={refusal}
        savedForm={savedForm}
        saveUnanswered={saveUnanswered}
        onPutBack={putBack}
        loading={editSaving}
        saveError={editSaveError}
      />

      <ConfirmationModal
        opened={!!themePendingDeletion}
        onClose={() => setThemePendingDeletion(null)}
        onConfirm={confirmDelete}
        title={t('modals.theme.delete.title')}
        confirmLabel={t('modals.theme.delete.confirmButton')}
        loading={deleting}
      >
        <p className="text-themed-secondary">
          <Trans
            i18nKey="modals.theme.delete.message"
            values={{ name: shownThemeDeletion?.meta.name ?? '' }}
            components={{ strong: <strong /> }}
          />
        </p>
        <Alert color="warning" icon={null}>
          <p className="text-sm">{t('modals.theme.delete.warning')}</p>
        </Alert>
        {deleteErrorBox}
      </ConfirmationModal>

      <ConfirmationModal
        opened={cleanupThemesPending !== null}
        onClose={() => setCleanupThemesPending(null)}
        onConfirm={confirmCleanup}
        title={t('modals.theme.delete.title')}
        confirmLabel={t('modals.theme.delete.confirmButton')}
        loading={deleting}
      >
        <p className="text-themed-secondary">
          <Trans
            i18nKey="modals.theme.delete.message"
            values={{ name: t('modals.theme.delete.allCustomThemes') }}
            components={{ strong: <strong /> }}
          />
        </p>
        <Alert color="warning" icon={null}>
          <p className="text-sm">{t('modals.theme.delete.warning')}</p>
        </Alert>
        {deleteErrorBox}
      </ConfirmationModal>
    </>
  );
};

export default ThemeManager;
