// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useCallback, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { AccordionSection } from '@components/ui/AccordionSection';
import { SectionErrorChip, SectionHeaderChip } from '@components/ui/SectionHeaderActions';
import { Button } from '@components/ui/Button';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldHeight } from '@components/ui/HeldHeight';
import { HelpPopover, HelpSection, HelpNote, HelpDefinition } from '@components/ui/HelpPopover';
import { LoadingState } from '@components/ui/ManagerCard';
import { SignInReason } from '@components/initialization/SignInReason';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import type { ColorToken } from '@utils/eventColors';
import type { DaemonStatusHelpContent, DaemonStatusIcon } from './daemonStatus.types';

/**
 * Login/logout controls for the authenticated variant of the card. Supplying `auth` is what turns a
 * connectivity-only card into one that can sign in; the login-free services pass a `readout`.
 */
interface DaemonStatusAuth {
  /** The control is an admin affordance and is omitted entirely when false. */
  enabled: boolean;
  loginLabel: string;
  logoutLabel: string;
  onLogin: () => void;
  onLogout: () => void;
  loggingOut: boolean;
  /**
   * Xbox mints an operation id and its own terminal notification per login start, so its button must
   * also block a second click while one attempt owns the flow. Epic's flow has no such cost and
   * leaves these unset.
   */
  loginPending?: boolean;
  loginDisabled?: boolean;
  logoutDisabled?: boolean;
  reason?: string | null;
}

interface DaemonStatusCardProps {
  accordionId: string;
  title: string;
  /** Opening block of the header help popover, above the per-service definitions. */
  description: string;
  icon: DaemonStatusIcon;
  iconColor: ColorToken;
  help: DaemonStatusHelpContent;
  loading: boolean;
  loadingMessage: string;
  /** The failed status read's sentence, `null` when the last read answered. */
  loadError: string | null;
  /** "Failed to load {service} status", the box title. */
  loadErrorTitle: string;
  /** Reads the status again; the Retry of the box and of the reason. */
  onRetry: () => Promise<unknown>;
  /** Drives the badge and selects between the connected and disconnected copy. */
  connected: boolean;
  connectedLabel: string;
  notConnectedLabel: string;
  /** Bold first line of the status panel. */
  headline: string;
  /** Muted second line of the status panel. */
  detail: string;
  /** Further muted lines under `detail` — Xbox's Microsoft-account login expiry. */
  extraDetail?: React.ReactNode;
  /**
   * What `detail` and `extraDetail` say once connected. Both answers get the room of these lines, so
   * the card is as high before a read answers as after it, whatever the answer is.
   */
  connectedDetail: string;
  connectedExtraDetail?: React.ReactNode;
  /** Right-hand readout on cards with no login control, e.g. the active session count. */
  readout?: React.ReactNode;
  auth?: DaemonStatusAuth;
  /** Rendered under the status panel — the per-service mapping table on the authenticated cards. */
  children?: React.ReactNode;
}

/**
 * Shared shell for every per-service daemon card. It owns the accordion wiring, the connected badge,
 * the loading and load-error states and the status panel, so a service contributes only its brand,
 * its copy and either a readout or a login control.
 */
const DaemonStatusCard: React.FC<DaemonStatusCardProps> = ({
  accordionId,
  title,
  description,
  icon,
  iconColor,
  help,
  loading,
  loadingMessage,
  loadError,
  loadErrorTitle,
  onRetry,
  connected,
  connectedLabel,
  notConnectedLabel,
  headline,
  detail,
  extraDetail,
  connectedDetail,
  connectedExtraDetail,
  readout,
  auth,
  children
}) => {
  const { t } = useTranslation();
  const [expanded, setExpanded] = useState(false);
  const toggleExpanded = useCallback(() => setExpanded((prev) => !prev), []);
  useAccordionGroupItem(accordionId, expanded, toggleExpanded);

  const statusBadge = !loading ? (
    connected ? (
      <SectionHeaderChip variant="success">{connectedLabel}</SectionHeaderChip>
    ) : (
      <SectionHeaderChip variant="neutral">{notConnectedLabel}</SectionHeaderChip>
    )
  ) : (
    // On a phone the chip has a line of its own, which the closed card holds until the read answers.
    <span className="skeleton-shimmer rounded h-[1.0625rem] w-20" aria-hidden="true" />
  );

  const answered = !loading && loadError === null;
  // Until a read answers, the hidden panel gives the card its height, without a reason.
  const reason = answered ? auth?.reason : undefined;
  const statusPanel = (
    <div className="p-3 rounded-lg bg-themed-tertiary">
      {/* With a reason, its Retry and the sign-in button stand on one line at the bottom. */}
      <div
        className={`flex flex-col sm:flex-row ${reason ? 'sm:items-end' : 'sm:items-center'} sm:justify-between gap-4`}
      >
        <div className="flex-1 min-w-0">
          <HeldHeight
            loading={
              <>
                <p className="text-sm font-medium mb-1">{connectedLabel}</p>
                <p className="text-xs">{connectedDetail}</p>
                {connectedExtraDetail}
              </>
            }
          >
            <p className="text-themed-primary text-sm font-medium mb-1 break-words">{headline}</p>
            <p className="text-xs text-themed-muted">{detail}</p>
            {extraDetail}
            {reason && (
              <div className="mt-2 sm:[&_button]:self-end">
                <SignInReason reason={reason} onRetry={auth?.enabled ? onRetry : undefined} />
              </div>
            )}
          </HeldHeight>
        </div>
        {readout && <div className="flex-shrink-0">{readout}</div>}
        {/* Stacked, the row is a column and the button would sit against the left edge while
            Steam's card keeps its actions on the right. self-end holds that edge below sm;
            above it justify-between already does the job. */}
        {auth?.enabled && (
          <div className="flex-shrink-0 self-end sm:self-auto">
            {connected ? (
              <Button
                onClick={auth.onLogout}
                loading={auth.loggingOut}
                disabled={auth.logoutDisabled}
                variant="filled"
                color="secondary"
                size="sm"
              >
                {auth.logoutLabel}
              </Button>
            ) : (
              <Button
                onClick={auth.onLogin}
                loading={auth.loginPending}
                disabled={auth.loginDisabled}
                variant="filled"
                color="primary"
                size="sm"
              >
                {auth.loginLabel}
              </Button>
            )}
          </div>
        )}
      </div>
    </div>
  );

  const helpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.sections.integrations.daemon.help.aboutTitle')}>
        {description}
      </HelpSection>
      <HelpSection title={help.title} variant="subtle">
        <HelpDefinition items={help.definitions} />
      </HelpSection>
      <HelpNote type="info">{help.note}</HelpNote>
    </HelpPopover>
  );

  return (
    <AccordionSection
      title={title}
      titleAccessory={helpAccessory}
      icon={icon}
      iconColor={iconColor}
      isExpanded={expanded}
      onToggle={toggleExpanded}
      // The open card's headline says the same status, so the chip is for the closed card.
      badge={expanded ? undefined : loadError !== null ? <SectionErrorChip /> : statusBadge}
    >
      {answered ? (
        statusPanel
      ) : (
        <HeldHeight loading={statusPanel}>
          {loading ? (
            <LoadingState message={loadingMessage} shape="panel" />
          ) : (
            loadError !== null && (
              // Lower than the usual box, so that it fits the panel's height.
              <ErrorBlock
                className="py-2"
                title={loadErrorTitle}
                message={loadError}
                retryLabel={t('common.retry')}
                onRetry={onRetry}
              />
            )
          )}
        </HeldHeight>
      )}

      {children && <div className="mt-4">{children}</div>}
    </AccordionSection>
  );
};

export default DaemonStatusCard;
