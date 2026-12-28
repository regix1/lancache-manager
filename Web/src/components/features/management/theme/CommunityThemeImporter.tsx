// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useRef } from 'react';
import { Globe, Check, Moon, Sun, ExternalLink, Eye, RefreshCw } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { Button } from '@components/ui/Button';
import { Tooltip } from '@components/ui/Tooltip';
import Badge from '@components/ui/Badge';
import { EmptyState } from '@components/ui/ManagerCard';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { AccordionSection } from '@components/ui/AccordionSection';
import { HelpPopover, HelpSection } from '@components/ui/HelpPopover';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import { SectionActionsMenu } from '@components/ui/SectionActionsMenu';
import { SectionErrorChip, SectionHeaderActions } from '@components/ui/SectionHeaderActions';
import { ActionMenuItem } from '@components/ui/ActionMenu';
import LoadingSpinner from '@components/common/LoadingSpinner';
import themeService from '@services/theme.service';
import ApiService from '@services/api.service';
import { assertOk } from '@services/apiError';
import { APP_EVENTS, API_BASE, MANAGER_REPO_URL } from '@utils/constants';
import { storage } from '@utils/storage';
import { getErrorMessage, isUnansweredError } from '@utils/error';
import { useErrorHandler } from '@/hooks/useErrorHandler';
import { useMockMode } from '@contexts/useMockMode';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { type StoredTheme } from './types';
import { uploadBody } from './uploadBody';

const COMMUNITY_THEMES_GITHUB_URL = `${MANAGER_REPO_URL}/tree/main/community-themes`;

interface ColorPreview {
  primaryColor?: string;
  secondaryColor?: string;
  accentColor?: string;
  bgPrimary?: string;
  textPrimary?: string;
  [key: string]: string | undefined;
}

interface GitHubFile {
  name: string;
  type: 'file' | 'dir';
  path: string;
  sha: string;
  size: number;
  download_url: string;
}

interface CommunityTheme {
  name: string;
  fileName: string;
  content: string;
  meta?: {
    id: string;
    name: string;
    description?: string;
    author?: string;
    version?: string;
    isDark?: boolean;
  };
  colors?: ColorPreview;
}

interface CommunityThemeImporterProps {
  isAdmin: boolean;
  onThemeImported?: (themeId?: string) => Promise<void>;
  installedThemes?: {
    meta: { id: string; version?: string; isCommunityTheme?: boolean };
    fileVersion?: string;
  }[];
  autoCheckUpdates?: boolean;
}

const GITHUB_API_BASE =
  'https://api.github.com/repos/regix1/lancache-manager/contents/community-themes';
const GITHUB_RAW_BASE =
  'https://raw.githubusercontent.com/regix1/lancache-manager/refs/heads/main/community-themes';

function addCommunityFlag(content: string): string {
  if (!content.includes('[meta]')) return content;
  if (content.match(/isDark\s*=\s*(true|false)/)) {
    return content.replace(/(isDark\s*=\s*(?:true|false))/, '$1\nisCommunityTheme = true');
  }
  return content.replace(/(\n)(\[(?!meta))/, '\nisCommunityTheme = true\n$2');
}

const GITHUB_ETAG_KEY = 'lancache_github_themes_etag';
const GITHUB_CACHE_KEY = 'lancache_github_themes_cache';

export const CommunityThemeImporter: React.FC<CommunityThemeImporterProps> = ({
  isAdmin,
  onThemeImported,
  installedThemes = [],
  autoCheckUpdates = true
}) => {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();
  const { notifyError } = useErrorHandler();
  const [communityThemes, setCommunityThemes] = useState<CommunityTheme[]>([]);
  const [loading, setLoading] = useState(false);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [importing, setImporting] = useState<string | null>(null);
  const [showImported, setShowImported] = useState(false);
  const [updatingThemes, setUpdatingThemes] = useState<Set<string>>(new Set());
  const [sectionExpanded, setSectionExpanded] = useState(false);
  useAccordionGroupItem('theme-community-importer', sectionExpanded, () =>
    setSectionExpanded((prev) => !prev)
  );
  const loadingInProgressRef = useRef<Promise<void> | null>(null);
  const importingThemeRef = useRef<string | null>(null);
  const rateLimitRemaining = useRef<number | null>(null);
  // The list entries an update was sent for. Every load makes new entries, so Refresh tries again
  const triedUpdatesRef = useRef(new WeakSet<CommunityTheme>());

  // Helper to show toast notifications
  const showToast = (type: 'success' | 'error' | 'info', message: string) => {
    window.dispatchEvent(
      new CustomEvent(APP_EVENTS.SHOW_TOAST, {
        detail: { type, message }
      })
    );
  };

  useEffect(() => {
    loadCommunityThemes();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Either list can arrive last, and an installed list whose read failed is filled in by a later one
  useEffect(() => {
    void checkAndUpdateThemes(communityThemes);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [communityThemes, installedThemes, isAdmin]);

  // Check which community themes are already installed
  const isThemeInstalled = (themeId: string): boolean => {
    return installedThemes.some((t) => t.meta.id === themeId);
  };

  const loadCommunityThemes = async () => {
    // A second call joins the load already running, so a Retry stays busy until it settles.
    if (loadingInProgressRef.current) {
      return loadingInProgressRef.current;
    }
    let settle!: () => void;
    loadingInProgressRef.current = new Promise<void>((resolve) => {
      settle = resolve;
    });

    setLoading(true);

    try {
      // Check rate limit from previous requests in this session
      if (rateLimitRemaining.current !== null && rateLimitRemaining.current < 10) {
        console.warn(
          `GitHub API rate limit low (${rateLimitRemaining.current} remaining), using cached data if available`
        );
        const cachedData = storage.getItem(GITHUB_CACHE_KEY);
        if (cachedData) {
          const files = JSON.parse(cachedData) as GitHubFile[];
          const themes = await fetchThemeContents(files);
          setCommunityThemes(themes);
          return;
        }
      }

      // Build fetch headers with ETag for conditional request
      const headers: HeadersInit = {
        Accept: 'application/vnd.github.v3+json'
      };
      const cachedEtag = storage.getItem(GITHUB_ETAG_KEY);
      if (cachedEtag) {
        headers['If-None-Match'] = cachedEtag;
      }

      const response = await fetch(GITHUB_API_BASE, { headers });

      // Update rate limit tracking from response headers
      const remaining = response.headers.get('X-RateLimit-Remaining');
      if (remaining !== null) {
        rateLimitRemaining.current = parseInt(remaining, 10);
        if (rateLimitRemaining.current < 10) {
          console.warn(
            `GitHub API rate limit low: ${rateLimitRemaining.current} requests remaining`
          );
        }
      }

      let files: GitHubFile[];

      if (response.status === 304) {
        // Not modified - use cached data
        const cachedData = storage.getItem(GITHUB_CACHE_KEY);
        if (cachedData) {
          files = JSON.parse(cachedData) as GitHubFile[];
        } else {
          // Cache is missing despite having an ETag - refetch without ETag
          const freshResponse = await fetch(GITHUB_API_BASE);
          if (!freshResponse.ok) {
            throw new Error(t('management.themes.errors.githubUnreachable'));
          }
          files = await freshResponse.json();
        }
      } else if (response.ok) {
        files = await response.json();

        // Cache the ETag and response data
        const etag = response.headers.get('ETag');
        if (etag) {
          storage.setItem(GITHUB_ETAG_KEY, etag);
        }
        storage.setItem(GITHUB_CACHE_KEY, JSON.stringify(files));
      } else {
        // Non-200/304 response - try cached data as fallback
        const cachedData = storage.getItem(GITHUB_CACHE_KEY);
        if (cachedData) {
          console.warn(`GitHub API returned ${response.status}, falling back to cached data`);
          files = JSON.parse(cachedData) as GitHubFile[];
        } else {
          throw new Error(t('management.themes.errors.githubUnreachable'));
        }
      }

      const themes = await fetchThemeContents(files);
      setCommunityThemes(themes);
    } catch (err: unknown) {
      // GitHub is not our server, so a network failure here names GitHub rather than the app
      setLoadError(
        err instanceof TypeError
          ? t('management.themes.errors.githubUnreachable')
          : getErrorMessage(err)
      );
    } finally {
      setLoading(false);
      loadingInProgressRef.current = null;
      settle();
    }
  };

  const fetchThemeContents = async (files: GitHubFile[]): Promise<CommunityTheme[]> => {
    // Filter for .toml files
    const tomlFiles = files.filter(
      (file: GitHubFile) => file.name.endsWith('.toml') && file.type === 'file'
    );

    // Fetch content for all theme files in parallel
    let fileRequestFailed = false;
    const results = await Promise.all(
      tomlFiles.map(async (file): Promise<CommunityTheme | null> => {
        try {
          const contentResponse = await fetch(`${GITHUB_RAW_BASE}/${file.name}`);
          if (!contentResponse.ok) {
            fileRequestFailed = true;
            return null;
          }
          const content = await contentResponse.text();
          const parsedTheme = themeService.parseTomlTheme(content);

          if (parsedTheme) {
            return {
              name: file.name.replace('.toml', ''),
              fileName: file.name,
              content,
              meta: parsedTheme.meta,
              colors: parsedTheme.colors
            };
          }
          return null;
        } catch (err) {
          // Per-file parse tolerance inside a Promise.all - a single bad theme file must not
          // block the rest of the community list from loading, so this stays explicit noise.
          fileRequestFailed = true;
          notifyError(t('management.themes.errors.failedToLoadCommunity'), err, {
            silent: true,
            logLabel: `Failed to load theme ${file.name}`
          });
          return null;
        }
      })
    );
    // A file that did not arrive leaves the list short, so the section says so above the entries
    // that did load; a file that arrived but does not parse stays silent
    setLoadError(fileRequestFailed ? t('management.themes.errors.githubUnreachable') : null);

    return results.filter((t): t is CommunityTheme => t !== null);
  };

  const handleImportTheme = async (theme: CommunityTheme) => {
    // Prevent double-clicks on the same theme
    if (importingThemeRef.current === theme.fileName) {
      return;
    }

    if (!isAdmin) {
      notifyError(t('management.themes.community.authRequired'));
      return;
    }

    importingThemeRef.current = theme.fileName;
    setImporting(theme.fileName);

    try {
      // Add isCommunityTheme flag to the TOML content
      const modifiedContent = addCommunityFlag(theme.content);

      // Upload using the existing theme upload endpoint. The list may not show a theme with this id
      // yet, so the server refuses to replace one.
      const body = uploadBody(modifiedContent, theme.fileName);
      body.append('createOnly', 'true');
      body.append('keepId', 'true');
      const response = await fetch(
        `${API_BASE}/themes/upload`,
        ApiService.getFetchOptions({
          method: 'POST',
          body
        })
      );

      await assertOk(response);
      const { themeId } = (await response.json()) as StoredTheme;

      showToast(
        'success',
        t('management.themes.community.importSuccess', { name: theme.meta?.name || theme.name })
      );

      // The button stays busy until the installed list shows the theme
      if (onThemeImported) {
        await onThemeImported(themeId);
      }
    } catch (err: unknown) {
      if (isUnansweredError(err)) {
        notifyError(
          t('common.notifications.runNameWithTarget', {
            title: t('management.themes.community.import'),
            target: theme.meta?.name || theme.name
          }),
          t('common.errors.changeNoAnswer')
        );
        onThemeImported?.();
      } else {
        notifyError(t('management.themes.community.importError'), err, {
          logLabel: 'Error importing community theme'
        });
      }
    } finally {
      setImporting(null);
      importingThemeRef.current = null;
    }
  };

  const compareVersions = (v1: string, v2: string): number => {
    const parts1 = v1.split('.').map(Number);
    const parts2 = v2.split('.').map(Number);

    for (let i = 0; i < Math.max(parts1.length, parts2.length); i++) {
      const part1 = parts1[i] || 0;
      const part2 = parts2[i] || 0;

      if (part1 > part2) return 1;
      if (part1 < part2) return -1;
    }

    return 0;
  };

  const checkAndUpdateThemes = async (themes: CommunityTheme[]) => {
    if (!isAdmin || !autoCheckUpdates || mockMode) return;

    const themesToUpdate: { theme: CommunityTheme; fileVersion?: string }[] = [];

    for (const communityTheme of themes) {
      if (triedUpdatesRef.current.has(communityTheme)) continue;

      // A theme the person made can have the id of a community theme, and it is never replaced
      const installedTheme = installedThemes.find(
        (t) => t.meta.isCommunityTheme && t.meta.id === communityTheme.meta?.id
      );

      if (installedTheme && communityTheme.meta?.version && installedTheme.meta.version) {
        const comparison = compareVersions(
          communityTheme.meta.version,
          installedTheme.meta.version
        );

        if (comparison > 0) {
          triedUpdatesRef.current.add(communityTheme);
          themesToUpdate.push({ theme: communityTheme, fileVersion: installedTheme.fileVersion });
        }
      }
    }

    if (themesToUpdate.length > 0) {
      let successCount = 0;
      for (const [index, { theme, fileVersion }] of themesToUpdate.entries()) {
        // Demo Mode refuses the rest, so they count as not tried and the next check sends them
        if (ApiService.mockMode) {
          themesToUpdate
            .slice(index)
            .forEach((unsent) => triedUpdatesRef.current.delete(unsent.theme));
          break;
        }
        const success = await updateThemeSilently(theme, fileVersion);
        if (success) successCount++;
      }

      if (successCount > 0) {
        showToast(
          'success',
          t('management.themes.community.autoUpdateSuccess', { count: successCount })
        );
      }
    }
  };

  const updateThemeSilently = async (
    theme: CommunityTheme,
    fileVersion: string | undefined
  ): Promise<boolean> => {
    if (!isAdmin) return false;

    setUpdatingThemes((prev) => new Set([...prev, theme.fileName]));

    try {
      // Add isCommunityTheme flag to the TOML content
      const modifiedContent = addCommunityFlag(theme.content);

      const body = uploadBody(modifiedContent, theme.fileName);
      // Refused when the file changed after the list was read, such as in another window
      if (fileVersion) body.append('expectedVersion', fileVersion);
      const response = await fetch(
        `${API_BASE}/themes/upload`,
        ApiService.getFetchOptions({
          method: 'POST',
          body
        })
      );

      await assertOk(response);
      const { themeId } = (await response.json()) as StoredTheme;

      if (onThemeImported) {
        void onThemeImported(themeId);
      }

      return true;
    } catch (err: unknown) {
      // Silent auto-update sweep by design (see successCount toast above); a single theme's
      // update failure must not interrupt the others or surface as a hard error.
      notifyError(t('management.themes.errors.failedToUpdate'), err, {
        silent: true,
        logLabel: `Failed to auto-update theme ${theme.meta?.name || theme.name}`
      });
      return false;
    } finally {
      setUpdatingThemes((prev) => {
        const next = new Set(prev);
        next.delete(theme.fileName);
        return next;
      });
    }
  };

  const getColorPreview = (colors: ColorPreview | undefined) => {
    if (!colors) return [];
    return [
      colors.primaryColor,
      colors.secondaryColor,
      colors.accentColor,
      colors.bgPrimary,
      colors.textPrimary
    ].filter(Boolean) as string[];
  };

  // Count themes that would be visible
  const visibleThemesCount = communityThemes.filter(
    (theme) => showImported || !isThemeInstalled(theme.meta?.id || '')
  ).length;

  const allImported = communityThemes.length > 0 && visibleThemesCount === 0 && !showImported;

  const headerActions = (
    <SectionHeaderActions>
      {loadError !== null && !sectionExpanded && <SectionErrorChip />}
      <SectionActionsMenu label={t('management.actions.menuLabel')}>
        {(close) => (
          <>
            {communityThemes.length > 0 && (
              <ActionMenuItem
                icon={<Eye className="w-3.5 h-3.5" />}
                selected={showImported}
                onClick={() => {
                  setShowImported(!showImported);
                  close();
                }}
              >
                {t('management.themes.community.showImported')}
              </ActionMenuItem>
            )}
            <ActionMenuItem
              icon={<RefreshCw className="w-3.5 h-3.5" />}
              disabled={loading}
              onClick={() => {
                void loadCommunityThemes();
                close();
              }}
            >
              {t('management.themes.community.refresh')}
            </ActionMenuItem>
            <ActionMenuItem
              icon={<ExternalLink className="w-3.5 h-3.5" />}
              onClick={() => {
                window.open(COMMUNITY_THEMES_GITHUB_URL, '_blank', 'noopener,noreferrer');
                close();
              }}
            >
              {t('management.themes.community.github')}
            </ActionMenuItem>
          </>
        )}
      </SectionActionsMenu>
    </SectionHeaderActions>
  );

  const helpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.themes.community.help.aboutTitle')}>
        {t('management.themes.community.summary')}
      </HelpSection>
    </HelpPopover>
  );

  return (
    <AccordionSection
      title={t('management.themes.community.title')}
      titleAccessory={helpAccessory}
      icon={Globe}
      isExpanded={sectionExpanded}
      onToggle={() => setSectionExpanded((prev) => !prev)}
      badge={headerActions}
    >
      {loadError !== null && (
        <ErrorBlock
          title={t('management.themes.errors.failedToLoadCommunity')}
          message={loadError}
          retryLabel={t('common.retry')}
          onRetry={() => loadCommunityThemes()}
          retrying={loading}
          className="mb-4 last:mb-0"
        />
      )}

      {/* Auto-Update Progress */}
      {updatingThemes.size > 0 && (
        <div className="flex items-center gap-2 mb-4 p-3 rounded-lg bg-themed-info">
          <LoadingSpinner inline size="sm" className="icon-info" />
          <span className="text-sm text-themed-info">
            {t('management.themes.community.autoUpdating', { count: updatingThemes.size })}...
          </span>
        </div>
      )}

      {/* Loading State */}
      {loading && loadError === null && communityThemes.length === 0 && (
        <div className="flex items-center justify-center py-8 text-themed-muted">
          <LoadingSpinner inline size="md" className="mr-2" />
          <span className="text-sm">{t('management.themes.community.loading')}</span>
        </div>
      )}

      {/* Empty State */}
      {!loading && loadError === null && communityThemes.length === 0 && (
        <EmptyState title={t('management.themes.community.noThemes')} />
      )}

      {/* All Imported State */}
      {allImported && (
        <EmptyState
          icon={Check}
          title={t('management.themes.community.allImported.title')}
          subtitle={t('management.themes.community.allImported.description')}
        />
      )}

      {/* Community Themes Grid */}
      {communityThemes.length > 0 && !allImported && (
        <div className="grid grid-cols-1 lg:grid-cols-2 gap-3">
          {communityThemes.map((theme) => {
            const isInstalled = isThemeInstalled(theme.meta?.id || '');
            const isImporting = importing === theme.fileName;
            const isUpdating = updatingThemes.has(theme.fileName);
            const colorPreview = getColorPreview(theme.colors);
            const shouldHide = !showImported && isInstalled;

            if (shouldHide) return null;

            return (
              <div
                key={theme.fileName}
                className={`rounded-lg border p-3 transition hover:border-themed-primary bg-themed-secondary ${
                  isInstalled ? 'border-success' : 'border-themed-secondary'
                }`}
              >
                {/* Theme Header */}
                <div className="flex items-start justify-between mb-2">
                  <div className="flex-1 min-w-0">
                    <div className="flex items-center gap-2 mb-1">
                      <Tooltip
                        content={theme.meta?.name || theme.name}
                        position="top"
                        className="block min-w-0 truncate"
                      >
                        <span className="font-medium text-themed-primary text-sm">
                          {theme.meta?.name || theme.name}
                        </span>
                      </Tooltip>
                      {theme.meta?.isDark ? (
                        <Moon className="w-3 h-3 text-themed-muted flex-shrink-0" />
                      ) : (
                        <Sun className="w-3 h-3 text-themed-muted flex-shrink-0" />
                      )}
                    </div>
                    {theme.meta?.description && (
                      <p className="text-xs text-themed-muted line-clamp-2 mb-1">
                        {theme.meta.description}
                      </p>
                    )}
                    <div className="flex items-center gap-2 text-xs text-themed-muted">
                      {theme.meta?.author && (
                        <span className="min-w-0 break-words">
                          {t('management.themes.by')} {theme.meta.author}
                        </span>
                      )}
                      {theme.meta?.version && (
                        <Badge variant="neutral">v{theme.meta.version}</Badge>
                      )}
                    </div>
                  </div>
                  {isInstalled && !isUpdating && (
                    <div className="flex-shrink-0 w-6 h-6 rounded-full flex items-center justify-center bg-themed-success">
                      <Check className="w-3 h-3 icon-success" />
                    </div>
                  )}
                  {isUpdating && (
                    <div className="flex-shrink-0 w-6 h-6 rounded-full flex items-center justify-center bg-themed-info">
                      <LoadingSpinner inline size="xs" className="icon-info" />
                    </div>
                  )}
                </div>

                {/* Color Preview */}
                <div className="flex gap-1 mb-3">
                  {colorPreview.map((color, idx) => (
                    <Tooltip key={idx} content={color} position="bottom" className="flex-1">
                      <div
                        className="h-5 rounded"
                        style={{
                          backgroundColor: color,
                          border:
                            color === '#ffffff' || color.toLowerCase().includes('fff')
                              ? '1px solid var(--theme-border-secondary)'
                              : 'none'
                        }}
                      />
                    </Tooltip>
                  ))}
                </div>

                {/* Import Button */}
                <DisabledActionGate
                  disabled={mockMode}
                  reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
                  label={t('management.themes.community.import')}
                  className="block w-full"
                >
                  <Button
                    variant={isInstalled ? 'default' : 'filled'}
                    color={isInstalled ? 'secondary' : 'run'}
                    size="xs"
                    fullWidth
                    onClick={() => handleImportTheme(theme)}
                    disabled={!isAdmin || isInstalled || mockMode}
                    loading={isImporting}
                  >
                    {isInstalled
                      ? t('management.themes.community.installed')
                      : t('management.themes.community.import')}
                  </Button>
                </DisabledActionGate>
              </div>
            );
          })}
        </div>
      )}
    </AccordionSection>
  );
};
