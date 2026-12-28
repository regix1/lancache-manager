// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { use, useCallback, useEffect, useState } from 'react';
import { Trans, useTranslation } from 'react-i18next';
import ApiService from '@services/api.service';
import { Modal } from '@components/ui/Modal';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { MANAGER_REPO_URL } from '@utils/constants';
import type { VersionResponse } from '@/types';

const BUILD_LINK_CLASS =
  'text-themed-primary hover:underline focus:underline transition-colors whitespace-nowrap';
const UPDATE_LINK_CLASS =
  'text-themed-warning hover:underline focus:underline transition-colors whitespace-nowrap';

// The server looks for a newer version every 6 hours, so an open page asks again as often.
const VERSION_REREAD_MS = 6 * 60 * 60 * 1000;

// Fetch version metadata from the API. Intentionally silent/background: the footer build line is
// informational, so a failed initial fetch degrades to the product name alone and a failed
// later read keeps the previously displayed line.
const fetchVersion = async (): Promise<VersionResponse | null> => {
  try {
    const response = await ApiService.getVersionResponse();
    return response ?? null;
  } catch (error) {
    console.error('Failed to fetch version:', error);
    return null;
  }
};

// Keep the first promise fixed so React's use() never suspends again without a Suspense boundary,
// and cache the newest confirmed answer so a remount after sign-out starts with the latest build.
let versionPromise: Promise<VersionResponse | null> | null = null;
let cachedVersion: VersionResponse | null = null;

const getVersionPromise = () => {
  if (!versionPromise) {
    versionPromise = fetchVersion();
  }
  return versionPromise;
};

const Footer: React.FC = () => {
  const initialVersion = use(getVersionPromise());
  const [version, setVersion] = useState<VersionResponse | null>(
    () => cachedVersion ?? initialVersion
  );
  const [licenseOpened, setLicenseOpened] = useState(false);
  const { isConnected } = useSignalR();
  const { t } = useTranslation();

  const rereadVersion = useCallback((): void => {
    void fetchVersion().then((next) => {
      if (!next) return;
      cachedVersion = next;
      setVersion(next);
    });
  }, []);

  useReconnectRefetch(isConnected, rereadVersion);

  useEffect(() => {
    const interval = setInterval(rereadVersion, VERSION_REREAD_MS);
    return () => clearInterval(interval);
  }, [rereadVersion]);

  const renderContent = (): React.ReactNode => {
    if (!version || !version.version) {
      return null;
    }

    if (version.channel === 'latest') {
      return (
        <>
          <a
            href={`${MANAGER_REPO_URL}/releases/tag/v${version.version}`}
            target="_blank"
            rel="noopener noreferrer"
            className={BUILD_LINK_CLASS}
          >
            {t('footer.versionNumber', { version: version.version })}
          </a>
          {version.newerVersion && (
            <>
              {' · '}
              <a
                href={`${MANAGER_REPO_URL}/releases/tag/v${version.newerVersion}`}
                target="_blank"
                rel="noopener noreferrer"
                className={UPDATE_LINK_CLASS}
              >
                {t('footer.updateAvailableVersion', { version: version.newerVersion })}
              </a>
            </>
          )}
        </>
      );
    }

    if (version.channel === 'dev' && version.commit) {
      const shortCommit = version.commit.slice(0, 7);
      return (
        <>
          {t('footer.dev')}
          {' · '}
          <a
            href={`${MANAGER_REPO_URL}/commit/${version.commit}`}
            target="_blank"
            rel="noopener noreferrer"
            className={BUILD_LINK_CLASS}
          >
            {shortCommit}
          </a>
          {version.newerCommit && (
            <>
              {' · '}
              <a
                href={`${MANAGER_REPO_URL}/compare/${version.commit}...main`}
                target="_blank"
                rel="noopener noreferrer"
                className={UPDATE_LINK_CLASS}
              >
                {t('footer.updateAvailable')}
              </a>
            </>
          )}
        </>
      );
    }

    return t('footer.versionNumber', { version: version.version });
  };

  const release = version?.channel === 'latest' && version.version ? `v${version.version}` : null;
  const build = version?.channel === 'dev' && version.commit ? version.commit : release;
  const content = renderContent();

  return (
    <footer className="py-4 text-center text-sm border-t bg-themed-nav border-themed-nav text-themed-secondary">
      <div className="container mx-auto px-4">
        <p>
          {t('footer.name')}
          {content && ' '}
          <span className="whitespace-nowrap">
            {content}
            {' · '}
            <button
              type="button"
              className={BUILD_LINK_CLASS}
              onClick={() => setLicenseOpened(true)}
            >
              {t('footer.license')}
            </button>
          </span>
        </p>
      </div>
      <Modal
        opened={licenseOpened}
        onClose={() => setLicenseOpened(false)}
        title={t('footer.license')}
      >
        <div className="space-y-4 text-sm text-themed-secondary">
          <p className="text-themed-primary font-medium">{t('footer.licenseCopyright')}</p>
          <p>
            <Trans
              i18nKey="footer.licenseTerms"
              components={{ nowrap: <span className="whitespace-nowrap" /> }}
            />
          </p>
          <p>
            <Trans
              i18nKey="footer.licenseSteamKit"
              components={{ nowrap: <span className="whitespace-nowrap" /> }}
            />
          </p>
          <p className="font-medium">
            <a
              href={`${MANAGER_REPO_URL}/blob/${build ?? 'HEAD'}/LICENSE`}
              target="_blank"
              rel="noopener noreferrer"
              className={BUILD_LINK_CLASS}
            >
              {t('footer.license')}
            </a>
            {' · '}
            <a
              href={build ? `${MANAGER_REPO_URL}/tree/${build}` : MANAGER_REPO_URL}
              target="_blank"
              rel="noopener noreferrer"
              className={BUILD_LINK_CLASS}
            >
              {t('footer.sourceCode')}
            </a>
            {' · '}
            <a
              href={`${MANAGER_REPO_URL}/blob/${build ?? 'HEAD'}/THIRD-PARTY-NOTICES.txt`}
              target="_blank"
              rel="noopener noreferrer"
              className={BUILD_LINK_CLASS}
            >
              {t('footer.thirdPartyNotices')}
            </a>
          </p>
        </div>
      </Modal>
    </footer>
  );
};

export default Footer;
