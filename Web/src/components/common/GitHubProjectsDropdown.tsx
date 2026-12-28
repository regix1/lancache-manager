// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useRef, useEffect, useCallback } from 'react';
import { createPortal } from 'react-dom';
import { useTranslation } from 'react-i18next';
import { Github, ExternalLink, Heart, Star } from 'lucide-react';
import { Tooltip } from '@components/ui/Tooltip';
import { useAnchoredPanel } from '@hooks/useAnchoredPanel';
import { useMediaQuery } from '@hooks/useMediaQuery';
import { MANAGER_REPO_URL } from '@utils/constants';
import { MENU_GUTTER_PX } from '@utils/viewportClamp';

interface GitHubRepo {
  name: string;
  url: string;
  descriptionKey: string;
  type: 'installable' | 'dependency';
  isFork?: boolean;
}

const INSTALLABLE_REPOS: GitHubRepo[] = [
  {
    name: 'LANCache Manager',
    url: MANAGER_REPO_URL,
    descriptionKey: 'nav.githubProjects.repos.lancacheManager',
    type: 'installable'
  },
  {
    name: 'Monolithic',
    url: 'https://github.com/regix1/monolithic',
    descriptionKey: 'nav.githubProjects.repos.monolithic',
    type: 'installable',
    isFork: true
  }
];

const DEPENDENCY_REPOS: GitHubRepo[] = [
  {
    name: 'LANCache Pics',
    url: 'https://github.com/regix1/lancache-pics',
    descriptionKey: 'nav.githubProjects.repos.lancachePics',
    type: 'dependency'
  },
  {
    name: 'Steam Prefill Daemon',
    url: 'https://github.com/regix1/steam-prefill-daemon',
    descriptionKey: 'nav.githubProjects.repos.steamPrefillDaemon',
    type: 'dependency'
  },
  {
    name: 'Epic Prefill Daemon',
    url: 'https://github.com/regix1/epic-prefill-daemon',
    descriptionKey: 'nav.githubProjects.repos.epicPrefillDaemon',
    type: 'dependency'
  },
  {
    name: 'Battle.net Prefill Daemon',
    url: 'https://github.com/regix1/battlenet-prefill-daemon',
    descriptionKey: 'nav.githubProjects.repos.battlenetPrefillDaemon',
    type: 'dependency'
  },
  {
    name: 'Riot Prefill Daemon',
    url: 'https://github.com/regix1/riot-prefill-daemon',
    descriptionKey: 'nav.githubProjects.repos.riotPrefillDaemon',
    type: 'dependency'
  },
  {
    name: 'Xbox Prefill Daemon',
    url: 'https://github.com/regix1/xbox-prefill-daemon',
    descriptionKey: 'nav.githubProjects.repos.xboxPrefillDaemon',
    type: 'dependency'
  }
];

const DONATION_URL = 'https://buymeacoffee.com/regix';
const GITHUB_PROFILE = 'https://github.com/regix1';

interface GitHubRepoRowProps {
  repo: GitHubRepo;
  onSelect: () => void;
}

const GitHubRepoRow: React.FC<GitHubRepoRowProps> = ({ repo, onSelect }) => {
  const { t } = useTranslation();

  return (
    <a
      href={repo.url}
      target="_blank"
      rel="noopener noreferrer"
      className={`github-repo-item ${repo.type}`}
      onClick={onSelect}
    >
      <div className="icon-box github-repo-icon">
        <Github size={16} />
      </div>
      <div className="github-repo-info">
        <div className="github-repo-name-row">
          <span className="github-repo-name">{repo.name}</span>
          {repo.isFork && (
            <span className="themed-badge github-fork-pill">{t('nav.githubProjects.fork')}</span>
          )}
        </div>
        <span className="github-repo-description">{t(repo.descriptionKey)}</span>
      </div>
    </a>
  );
};

interface GitHubProjectsDropdownProps {
  iconOnly?: boolean;
}

const GitHubProjectsDropdown: React.FC<GitHubProjectsDropdownProps> = ({ iconOnly = false }) => {
  const { t } = useTranslation();
  const [isOpen, setIsOpen] = useState(false);
  const [isIconSpinning, setIsIconSpinning] = useState(false);
  const triggerRef = useRef<HTMLButtonElement>(null);
  const dropdownRef = useRef<HTMLDivElement>(null);
  const spinningRef = useRef(false);

  const prefersReducedMotion = useMediaQuery('(prefers-reduced-motion: reduce)');

  const closeDropdown = useCallback((): void => setIsOpen(false), []);
  const focusTrigger = useCallback((): void => triggerRef.current?.focus(), []);
  const handleRepoSelect = useCallback((): void => {
    setIsOpen(false);
    focusTrigger();
  }, [focusTrigger]);

  const { present, closing, position } = useAnchoredPanel({
    open: isOpen,
    anchorRef: triggerRef,
    panelRef: dropdownRef,
    onClose: closeDropdown,
    onEscape: focusTrigger,
    gutter: MENU_GUTTER_PX,
    align: 'right'
  });

  // Click-outside only. Escape belongs to the shared hook, and the old
  // reposition-on-scroll listener is gone: the menu is positioned on the page now, so
  // a scroll carries it and its trigger together with no JavaScript at all.
  useEffect(() => {
    if (!isOpen) return;

    const handleClickOutside = (event: MouseEvent) => {
      if (
        dropdownRef.current &&
        !dropdownRef.current.contains(event.target as Node) &&
        triggerRef.current &&
        !triggerRef.current.contains(event.target as Node)
      ) {
        setIsOpen(false);
      }
    };

    document.addEventListener('mousedown', handleClickOutside);
    return () => document.removeEventListener('mousedown', handleClickOutside);
  }, [isOpen]);

  const handleSpinAnimationEnd = useCallback(() => {
    if (!spinningRef.current) return;
    spinningRef.current = false;
    setIsIconSpinning(false);
  }, []);

  // Reduced motion turned on mid-spin cancels the CSS animation without firing animationend,
  // so clear the state here so the icon can spin again once reduced motion turns off.
  useEffect(() => {
    if (!prefersReducedMotion || !spinningRef.current) return;
    spinningRef.current = false;
    setIsIconSpinning(false);
  }, [prefersReducedMotion]);

  const handleButtonClick = useCallback(
    (_e: React.MouseEvent) => {
      const willOpen = !isOpen;
      setIsOpen(willOpen);

      if (willOpen && !spinningRef.current && !prefersReducedMotion) {
        spinningRef.current = true;
        setIsIconSpinning(true);
      }
    },
    [isOpen, prefersReducedMotion]
  );

  const triggerContent = iconOnly ? (
    <div
      className={`github-icon-container ${isIconSpinning ? 'spinning' : ''}`}
      onAnimationEnd={handleSpinAnimationEnd}
    >
      <Github size={18} className="flex-shrink-0 text-[var(--theme-primary)]" />
    </div>
  ) : (
    <>
      <div
        className={`github-icon-container ${isIconSpinning ? 'spinning' : ''}`}
        onAnimationEnd={handleSpinAnimationEnd}
      >
        <Github size={16} className="flex-shrink-0 text-[var(--theme-primary)]" />
      </div>
      <span className="hidden sm:inline">{t('nav.githubProjects.trigger')}</span>
    </>
  );

  const dropdown =
    present &&
    createPortal(
      <div
        ref={dropdownRef}
        data-closing={closing ? '' : undefined}
        className={`github-dropdown-container absolute w-80 max-w-[calc(100vw-16px)] z-[85] motion-reduce:animate-none ${
          closing
            ? position.openUpward
              ? 'animate-[dropdownSlideOutUp_0.14s_ease-in_forwards]'
              : 'animate-[dropdownSlideOutDown_0.14s_ease-in_forwards]'
            : position.openUpward
              ? 'animate-[dropdownSlideUp_0.15s_cubic-bezier(0.16,1,0.3,1)]'
              : 'animate-[dropdownSlideDown_0.15s_cubic-bezier(0.16,1,0.3,1)]'
        }`}
        style={{
          top: position.top,
          left: position.left,
          pointerEvents: closing ? 'none' : undefined
        }}
      >
        <div className="github-dropdown themed-border-radius-sm border light-card-shadow">
          {/* Header */}
          <div className="github-dropdown-header">
            <div className="github-dropdown-header-content">
              <Github size={18} />
              <span>{t('nav.githubProjects.header')}</span>
            </div>
            <a
              href={GITHUB_PROFILE}
              target="_blank"
              rel="noopener noreferrer"
              className="github-profile-link"
              onClick={(e: React.MouseEvent) => e.stopPropagation()}
            >
              <span>@regix1</span>
              <ExternalLink size={12} />
            </a>
          </div>

          {/* Installable Projects */}
          <div className="github-dropdown-section">
            <div className="github-section-header">
              <span className="caps-label github-section-label installable">
                {t('nav.githubProjects.installable')}
              </span>
              <span className="github-section-hint">{t('nav.githubProjects.installableHint')}</span>
            </div>
            <div className="github-dropdown-repos">
              {INSTALLABLE_REPOS.map((repo) => (
                <GitHubRepoRow key={repo.url} repo={repo} onSelect={handleRepoSelect} />
              ))}
            </div>
          </div>

          {/* Dependencies */}
          <div className="github-dropdown-section">
            <div className="github-section-header">
              <span className="caps-label github-section-label dependency">
                {t('nav.githubProjects.dependencies')}
              </span>
              <span className="github-section-hint">
                {t('nav.githubProjects.dependenciesHint')}
              </span>
            </div>
            <div className="github-dropdown-repos">
              {DEPENDENCY_REPOS.map((repo) => (
                <GitHubRepoRow key={repo.url} repo={repo} onSelect={handleRepoSelect} />
              ))}
            </div>
          </div>

          {/* Divider */}
          <div className="github-dropdown-divider" />

          {/* Star Link */}
          <a
            href={MANAGER_REPO_URL}
            target="_blank"
            rel="noopener noreferrer"
            className="flex items-center gap-2 m-2 max-sm:m-1.5 min-h-10 max-sm:min-h-11 px-4 py-2 btn-field-surface text-themed-primary border border-themed-secondary themed-button-radius font-medium text-xs no-underline"
            onClick={(e) => e.stopPropagation()}
          >
            <Star size={16} className="shrink-0" />
            <span className="whitespace-nowrap">{t('nav.githubProjects.star')}</span>
          </a>

          {/* Donation Button */}
          <a
            href={DONATION_URL}
            target="_blank"
            rel="noopener noreferrer"
            className="github-donation-btn"
            onClick={(e) => e.stopPropagation()}
          >
            <div className="github-donation-icon">
              <Heart size={16} className="heart-pulse" />
            </div>
            <div className="github-donation-text">
              <span className="github-donation-title">{t('nav.githubProjects.supportTitle')}</span>
              <span className="github-donation-subtitle">
                {t('nav.githubProjects.supportSubtitle')}
              </span>
            </div>
            <ExternalLink size={14} className="github-donation-external" />
          </a>
        </div>
      </div>,
      document.body
    );

  return (
    <>
      <Tooltip content={t('nav.githubProjects.tooltip')}>
        <button
          ref={triggerRef}
          onClick={handleButtonClick}
          className={`ed-trigger github-trigger px-3 h-10 themed-border-radius-sm border text-left flex items-center text-sm themed-card text-themed-primary ${
            isOpen ? 'border-themed-focus' : ''
          } ${iconOnly ? 'justify-center' : 'gap-1.5'} cursor-pointer`}
          aria-label={t('nav.githubProjects.ariaLabel')}
          aria-expanded={isOpen}
          aria-haspopup="true"
        >
          {triggerContent}
        </button>
      </Tooltip>
      {dropdown}
    </>
  );
};

export default GitHubProjectsDropdown;
