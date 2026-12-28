// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { Moon, Sun, Lock, Check, Eye, EyeOff, Edit, Download, Trash2 } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { type Theme } from './types';
import { ActionMenuItem, ActionMenuDivider, ActionMenuDangerItem } from '@components/ui/ActionMenu';
import { RowActionsMenu } from '@components/ui/RowActionsMenu';
import Badge from '@components/ui/Badge';
import { Tooltip } from '@components/ui/Tooltip';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { useMockMode } from '@contexts/useMockMode';

interface ThemeCardProps {
  theme: Theme;
  isActive: boolean;
  isPreviewing: boolean;
  isSystem: boolean;
  isAdmin: boolean;
  isGuest: boolean;
  themeActionMenu: string | null;
  currentMenuId: string;
  onApplyTheme: (themeId: string) => void;
  onPreview: (themeId: string) => void;
  onEdit: (theme: Theme) => void;
  onExport: (theme: Theme) => void;
  onDelete: (themeId: string, themeName: string) => void;
  onMenuToggle: (themeId: string | null) => void;
}

export const ThemeCard: React.FC<ThemeCardProps> = ({
  theme,
  isActive,
  isPreviewing,
  isSystem,
  isAdmin,
  isGuest,
  themeActionMenu,
  currentMenuId,
  onApplyTheme,
  onPreview,
  onEdit,
  onExport,
  onDelete,
  onMenuToggle
}) => {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();
  const mockModeReason = mockMode ? t('management.sections.settings.mockModeActive') : '';
  const isMenuOpen = themeActionMenu === currentMenuId;

  const colorPreview = [
    { label: t('management.themes.colorLabels.primary'), color: theme.colors.primaryColor },
    { label: t('management.themes.colorLabels.secondary'), color: theme.colors.secondaryColor },
    { label: t('management.themes.colorLabels.accent'), color: theme.colors.accentColor },
    { label: t('management.themes.colorLabels.background'), color: theme.colors.bgPrimary },
    { label: t('management.themes.colorLabels.text'), color: theme.colors.textPrimary }
  ].filter((item) => Boolean(item.color)) as { label: string; color: string }[];

  return (
    <div
      className={`rounded-lg p-4 transition themed-card relative group isolate bg-themed-secondary border ${
        isActive ? 'border-primary' : isPreviewing ? 'border-warning' : 'border-themed-secondary'
      }`}
    >
      {/* Status Badge - Top Right. Each state takes the fill and the ink of one status pair rather
          than putting a fixed white on a themed fill: white on the accent was 3.68:1 on the dark
          theme and 2.77:1 on graphite, and on the light theme's amber-100 preview ground it was
          1.11:1 - white on near-white. Both pairs below clear 4.5:1 in all three themes. */}
      {(isActive || isPreviewing) && (
        <div
          className={`absolute -top-2 -right-2 px-2 py-0.5 text-xs font-medium rounded-full ${
            isActive ? 'bg-info text-info' : 'bg-warning text-warning'
          }`}
        >
          {isActive ? t('management.themes.activeBadge') : t('management.themes.previewBadge')}
        </div>
      )}

      {/* Theme Header */}
      <div className="flex items-start justify-between mb-3">
        <div className="flex-1 min-w-0">
          <div className="flex items-center gap-2 mb-1">
            <Tooltip content={theme.meta.name} position="top" className="block min-w-0 truncate">
              <span className="font-semibold text-themed-primary text-sm">{theme.meta.name}</span>
            </Tooltip>
            {theme.meta.isDark ? (
              <Moon className="w-3.5 h-3.5 text-themed-muted flex-shrink-0" />
            ) : (
              <Sun className="w-3.5 h-3.5 text-themed-muted flex-shrink-0" />
            )}
            {isSystem && <Lock className="w-3 h-3 text-themed-muted flex-shrink-0" />}
          </div>

          {/* Badges Row */}
          <div className="flex flex-wrap gap-1 mb-2">
            {theme.meta.isCommunityTheme && (
              <Badge variant="info">{t('management.themes.communityBadge')}</Badge>
            )}
            {theme.meta.basedOn && (
              <span className="px-1.5 py-0.5 text-xs rounded bg-themed-accent-subtle text-themed-primary">
                {t('management.themes.customBadge')}
              </span>
            )}
          </div>

          {theme.meta.basedOn && (
            <p className="text-xs text-themed-muted mb-1 break-words">
              {t('management.themes.basedOn')} {theme.meta.basedOn}
            </p>
          )}
          {theme.meta.description && (
            <p className="text-xs text-themed-muted line-clamp-2 mb-1">{theme.meta.description}</p>
          )}
          <div className="flex items-center gap-2 text-xs text-themed-muted">
            {theme.meta.author && (
              <span className="min-w-0 break-words">
                {t('management.themes.by')} {theme.meta.author}
              </span>
            )}
            {theme.meta.version && <Badge variant="neutral">v{theme.meta.version}</Badge>}
          </div>
        </div>

        {/* Action Menu Button */}
        <RowActionsMenu
          open={isMenuOpen}
          onOpenChange={(open) => onMenuToggle(open ? currentMenuId : null)}
          revealOnHover
        >
          {(close) => (
            <>
              {!isGuest && !isActive && (
                <ActionMenuItem
                  onClick={() => {
                    onApplyTheme(currentMenuId);
                    close();
                  }}
                  icon={<Check className="w-3.5 h-3.5" />}
                >
                  {t('management.themes.actions.applyTheme')}
                </ActionMenuItem>
              )}
              {!isGuest && !isActive && (
                <ActionMenuItem
                  onClick={() => {
                    onPreview(currentMenuId);
                    close();
                  }}
                  icon={
                    isPreviewing ? (
                      <EyeOff className="w-3.5 h-3.5" />
                    ) : (
                      <Eye className="w-3.5 h-3.5" />
                    )
                  }
                >
                  {isPreviewing
                    ? t('management.themes.actions.stopPreview')
                    : t('management.themes.actions.preview')}
                </ActionMenuItem>
              )}
              {!isSystem && isAdmin && (
                <DisabledActionGate
                  disabled={mockMode}
                  reason={mockModeReason}
                  label={t('management.themes.actions.editTheme')}
                  position="left"
                  className="block w-full"
                >
                  <ActionMenuItem
                    disabled={mockMode}
                    onClick={() => {
                      onEdit(theme);
                      close();
                    }}
                    icon={<Edit className="w-3.5 h-3.5" />}
                  >
                    {t('management.themes.actions.editTheme')}
                  </ActionMenuItem>
                </DisabledActionGate>
              )}
              <ActionMenuItem
                onClick={() => {
                  onExport(theme);
                  close();
                }}
                icon={<Download className="w-3.5 h-3.5" />}
              >
                {t('management.themes.actions.export')}
              </ActionMenuItem>
              {!isSystem && isAdmin && (
                <>
                  <ActionMenuDivider />
                  <DisabledActionGate
                    disabled={mockMode}
                    reason={mockModeReason}
                    label={t('management.themes.actions.delete')}
                    position="left"
                    className="block w-full"
                  >
                    <ActionMenuDangerItem
                      disabled={mockMode}
                      onClick={() => {
                        onDelete(currentMenuId, theme.meta.name);
                        close();
                      }}
                      icon={<Trash2 className="w-3.5 h-3.5" />}
                    >
                      {t('management.themes.actions.delete')}
                    </ActionMenuDangerItem>
                  </DisabledActionGate>
                </>
              )}
            </>
          )}
        </RowActionsMenu>
      </div>

      {/* Color Preview Strip */}
      <div className="flex gap-1">
        {colorPreview.map((item, idx) => (
          <Tooltip key={idx} content={item.label} position="bottom" className="flex-1">
            <div
              className="h-5 rounded transition-transform hover:scale-y-125"
              style={{
                backgroundColor: item.color,
                border:
                  item.color === '#ffffff' || item.color.toLowerCase().includes('fff')
                    ? '1px solid var(--theme-border-secondary)'
                    : 'none'
              }}
            />
          </Tooltip>
        ))}
      </div>
    </div>
  );
};
