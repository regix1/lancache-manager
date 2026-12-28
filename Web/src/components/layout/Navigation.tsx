// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import {
  LayoutDashboard,
  Download,
  Laptop,
  Settings,
  Menu,
  Users,
  Key,
  CalendarDays,
  Terminal
} from 'lucide-react';
import type { AuthMode } from '@services/auth.service';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';

interface NavigationProps {
  activeTab: string;
  setActiveTab: (tab: string) => void;
  onTabHover?: (tab: string) => void;
  authMode?: AuthMode;
  prefillEnabled?: boolean;
  dockerAvailable?: boolean;
}

const Navigation: React.FC<NavigationProps> = React.memo(
  ({
    activeTab,
    setActiveTab,
    onTabHover,
    authMode = 'unauthenticated',
    prefillEnabled = false,
    dockerAvailable = false
  }) => {
    const { t } = useTranslation();
    const [mobileMenuOpen, setMobileMenuOpen] = useState(false);

    const allTabs = [
      {
        id: 'dashboard',
        label: t('nav.dashboard'),
        icon: LayoutDashboard,
        requiresAuth: false,
        guestOnly: false,
        guestOrder: 1,
        authOrder: 1
      },
      {
        id: 'downloads',
        label: t('nav.downloads'),
        icon: Download,
        requiresAuth: false,
        guestOnly: false,
        guestOrder: 2,
        authOrder: 2
      },
      {
        id: 'clients',
        label: t('nav.clients'),
        icon: Laptop,
        requiresAuth: false,
        guestOnly: false,
        guestOrder: 3,
        authOrder: 3
      },
      {
        id: 'prefill',
        label: t('nav.prefill'),
        icon: Terminal,
        requiresAuth: false,
        guestOnly: false,
        requiresPrefill: true,
        guestOrder: 4,
        authOrder: 7
      },
      {
        id: 'authenticate',
        label: t('nav.authenticate'),
        icon: Key,
        requiresAuth: false,
        guestOnly: true,
        guestOrder: 5,
        authOrder: 0
      },
      {
        id: 'users',
        label: t('nav.users'),
        icon: Users,
        requiresAuth: true,
        guestOnly: false,
        guestOrder: 0,
        authOrder: 4
      },
      {
        id: 'events',
        label: t('nav.events'),
        icon: CalendarDays,
        requiresAuth: true,
        guestOnly: false,
        guestOrder: 0,
        authOrder: 5
      },
      {
        id: 'management',
        label: t('nav.management'),
        icon: Settings,
        requiresAuth: true,
        guestOnly: false,
        guestOrder: 0,
        authOrder: 8
      }
    ];

    // Filter and sort tabs based on authentication and prefill permission
    const tabs = useMemo(() => {
      const filtered = allTabs.filter((tab) => {
        // Show auth-required tabs only to authenticated users
        if (tab.requiresAuth) {
          return authMode === 'authenticated';
        }
        // Show guest-only tabs only to guests
        if (tab.guestOnly) {
          return authMode === 'guest';
        }
        // Prefill tab: show to authenticated users OR guests with prefill permission, but hide if Docker not available
        if ('requiresPrefill' in tab && tab.requiresPrefill) {
          if (!dockerAvailable) return false; // Hide if Docker socket not mounted
          return authMode === 'authenticated' || prefillEnabled;
        }
        // Show public tabs to everyone
        return true;
      });

      // Sort by appropriate order based on auth mode
      const orderKey = authMode === 'authenticated' ? 'authOrder' : 'guestOrder';
      return filtered.sort((a, b) => a[orderKey] - b[orderKey]);
      // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [authMode, prefillEnabled, dockerAvailable, t]);

    const TabButton: React.FC<{
      tab: (typeof tabs)[0];
      isActive: boolean;
      onClick: () => void;
      onHover?: () => void;
      className?: string;
    }> = React.memo(
      ({ tab, isActive, onClick, onHover, className = '' }) => {
        const Icon = tab.icon;

        return (
          <button
            onClick={onClick}
            aria-current={isActive ? 'page' : undefined}
            className={`flex items-center space-x-2 px-3 py-2 rounded-md font-medium transition duration-200 bg-transparent ${className}`}
            style={{
              color: isActive ? 'var(--theme-nav-tab-active)' : 'var(--theme-nav-tab-inactive)'
            }}
            onMouseEnter={(e) => {
              onHover?.();
              if (!isActive) {
                e.currentTarget.style.color = 'var(--theme-nav-tab-hover)';
                e.currentTarget.style.backgroundColor = 'var(--theme-nav-mobile-item-hover)';
              }
            }}
            onMouseLeave={(e) => {
              if (!isActive) {
                e.currentTarget.style.color = 'var(--theme-nav-tab-inactive)';
                e.currentTarget.style.backgroundColor = 'transparent';
              }
            }}
          >
            <Icon className="w-5 h-5" />
            <span>{tab.label}</span>
            {isActive && (
              <div className="absolute bottom-0 left-3 right-3 h-0.5 rounded-lg bg-themed-nav-tab-active-border" />
            )}
          </button>
        );
      },
      (prevProps, nextProps) => {
        // Only re-render if isActive state changes for this specific button
        return prevProps.isActive === nextProps.isActive && prevProps.tab.id === nextProps.tab.id;
      }
    );
    TabButton.displayName = 'TabButton';

    return (
      <nav className="border-b sticky top-0 z-50 md:relative bg-themed-nav border-themed-nav">
        <div className="container mx-auto px-4">
          {/* Desktop Navigation */}
          <div
            className="hidden lg:flex space-x-1 h-12 items-center"
            aria-label={t('nav.mainNavigation')}
          >
            {tabs.map((tab) => (
              <div key={tab.id} className="relative">
                <TabButton
                  tab={tab}
                  isActive={activeTab === tab.id}
                  onClick={() => setActiveTab(tab.id)}
                  onHover={() => onTabHover?.(tab.id)}
                />
              </div>
            ))}
          </div>

          {/* Mobile Navigation */}
          <div className="lg:hidden">
            <div className="flex items-center justify-between h-12">
              <div className="flex items-center space-x-2">
                <span className="font-medium text-themed-primary">
                  {tabs.find((t) => t.id === activeTab)?.label || t('nav.dashboard')}
                </span>
              </div>
              <button
                onClick={() => setMobileMenuOpen(!mobileMenuOpen)}
                className="focus-ring p-2 min-w-[44px] min-h-[44px] rounded-lg transition-colors flex items-center justify-center bg-transparent text-[var(--theme-nav-tab-inactive)] hover:bg-[var(--theme-nav-mobile-item-hover)]"
                aria-label={t('nav.mainNavigation')}
                aria-expanded={mobileMenuOpen}
              >
                <Menu className="w-5 h-5" />
              </button>
            </div>

            {/* Mobile Menu - Animated */}
            <CollapsibleRegion open={mobileMenuOpen}>
              {/* The bar sticks, so a menu higher than the room under its 3rem scrolls on its own. */}
              <CustomScrollbar maxHeight="calc(100dvh - 3rem)" variant="float" radius="none">
                <div className="border-t py-2 space-y-1 bg-themed-nav-mobile border-themed-nav">
                  {tabs.map((tab, index) => (
                    <div
                      key={tab.id}
                      className="transition-[opacity,transform] duration-300 ease-out"
                      style={{
                        opacity: mobileMenuOpen ? 1 : 0,
                        transform: mobileMenuOpen ? 'translateX(0)' : 'translateX(-10px)',
                        transitionDelay: mobileMenuOpen ? `${index * 50}ms` : '0ms'
                      }}
                    >
                      <TabButton
                        tab={tab}
                        isActive={activeTab === tab.id}
                        onClick={() => {
                          setActiveTab(tab.id);
                          setMobileMenuOpen(false);
                        }}
                        onHover={() => onTabHover?.(tab.id)}
                        className="w-full justify-start"
                      />
                    </div>
                  ))}
                </div>
              </CustomScrollbar>
            </CollapsibleRegion>
          </div>
        </div>
      </nav>
    );
  },
  (prevProps, nextProps) => {
    // Only re-render if activeTab, authMode, prefillEnabled, or dockerAvailable changes
    return (
      prevProps.activeTab === nextProps.activeTab &&
      prevProps.authMode === nextProps.authMode &&
      prevProps.prefillEnabled === nextProps.prefillEnabled &&
      prevProps.dockerAvailable === nextProps.dockerAvailable
    );
  }
);

Navigation.displayName = 'Navigation';

export default Navigation;
