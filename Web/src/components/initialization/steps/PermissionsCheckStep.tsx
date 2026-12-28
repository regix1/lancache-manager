// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import {
  Shield,
  CheckCircle,
  AlertTriangle,
  XCircle,
  FolderOpen,
  FileText,
  Container
} from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { StepHeader } from '@components/initialization/StepHeader';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { Tooltip } from '@components/ui/Tooltip';
import { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } from '@utils/statusVariant';
import { useDirectoryPermissions } from '@/hooks/useDirectoryPermissions';

interface PermissionsCheckStepProps {
  onComplete: () => void;
}

type CheckStatus = 'loading' | 'success' | 'warning' | 'error';

interface PermissionCheck {
  id: string;
  label: string;
  path?: string;
  status: CheckStatus;
  message: string;
  impact?: string;
}

export const PermissionsCheckStep: React.FC<PermissionsCheckStepProps> = ({ onComplete }) => {
  const { t } = useTranslation();
  const {
    cacheExist,
    cacheWritable,
    cacheReadOnly,
    cacheDiskFull,
    cachePath,
    logsExist,
    logsWritable,
    logsReadOnly,
    logsDiskFull,
    logsPath,
    dockerSocketAvailable,
    checkingPermissions,
    timedOut,
    error,
    reload
  } = useDirectoryPermissions();
  const [showForceContinue, setShowForceContinue] = React.useState(false);
  // Counts the checks that have ended, moved in the draw that sees one end (as useHeldValue holds
  // its value) so the count is current before anything is shown. The cards read "checking" only
  // until the first check ends; after that a Recheck keeps the last results and their message
  // drawn until the new ones land. The failure box is keyed on it, so a Recheck that fails with
  // the same text is a new alert and is announced again.
  const [checkEnds, setCheckEnds] = React.useState({ checking: checkingPermissions, ended: 0 });
  if (checkEnds.checking !== checkingPermissions) {
    setCheckEnds({
      checking: checkingPermissions,
      ended: checkingPermissions ? checkEnds.ended : checkEnds.ended + 1
    });
  }
  const hasResults = checkEnds.ended > 0;

  React.useEffect(() => {
    if (!checkingPermissions) {
      setShowForceContinue(false);
      return;
    }

    const timer = setTimeout(() => {
      setShowForceContinue(true);
    }, 15000);

    return () => clearTimeout(timer);
  }, [checkingPermissions]);

  const getDirectoryStatus = (
    dir: { exists: boolean; writable: boolean; readOnly: boolean; diskFull: boolean },
    impactKey: string
  ): Pick<PermissionCheck, 'status' | 'message' | 'impact'> => {
    if (!dir.exists) {
      return {
        status: 'warning',
        message: t('initialization.permissionsCheck.notFound'),
        impact: t(`initialization.permissionsCheck.${impactKey}NotFound`)
      };
    }
    if (dir.writable) {
      return { status: 'success', message: t('initialization.permissionsCheck.writable') };
    }
    if (dir.readOnly) {
      return {
        status: 'warning',
        message: t('initialization.permissionsCheck.readOnly'),
        impact: t(`initialization.permissionsCheck.${impactKey}Impact`)
      };
    }
    if (dir.diskFull) {
      return {
        status: 'warning',
        message: t('errors.cache.diskFull'),
        impact: t(
          impactKey === 'cache'
            ? 'management.directoryNotice.cacheDiskFullDescription'
            : 'initialization.permissionsCheck.logsImpact'
        )
      };
    }
    return {
      status: 'error',
      message: t('initialization.permissionsCheck.checkingFailed'),
      impact: t(`initialization.permissionsCheck.${impactKey}Impact`)
    };
  };

  const buildChecks = (): PermissionCheck[] => {
    if (!hasResults) {
      return [
        {
          id: 'cache',
          label: t('initialization.permissionsCheck.cacheDirectory'),
          status: 'loading',
          message: t('initialization.permissionsCheck.checking')
        },
        {
          id: 'logs',
          label: t('initialization.permissionsCheck.logsDirectory'),
          status: 'loading',
          message: t('initialization.permissionsCheck.checking')
        },
        {
          id: 'docker',
          label: t('initialization.permissionsCheck.dockerSocket'),
          status: 'loading',
          message: t('initialization.permissionsCheck.checking')
        }
      ];
    }

    const cacheStatus = getDirectoryStatus(
      {
        exists: cacheExist,
        writable: cacheWritable,
        readOnly: cacheReadOnly,
        diskFull: cacheDiskFull
      },
      'cache'
    );
    const logsStatus = getDirectoryStatus(
      { exists: logsExist, writable: logsWritable, readOnly: logsReadOnly, diskFull: logsDiskFull },
      'logs'
    );

    return [
      {
        id: 'cache',
        label: t('initialization.permissionsCheck.cacheDirectory'),
        path: cachePath || undefined,
        ...cacheStatus
      },
      {
        id: 'logs',
        label: t('initialization.permissionsCheck.logsDirectory'),
        path: logsPath || undefined,
        ...logsStatus
      },
      {
        id: 'docker',
        label: t('initialization.permissionsCheck.dockerSocket'),
        status: dockerSocketAvailable ? 'success' : 'warning',
        message: dockerSocketAvailable
          ? t('initialization.permissionsCheck.available')
          : t('initialization.permissionsCheck.notAvailable'),
        impact: dockerSocketAvailable
          ? undefined
          : t('initialization.permissionsCheck.dockerImpact')
      }
    ];
  };

  const checks = buildChecks();

  const getStatusIcon = (status: CheckStatus) => {
    switch (status) {
      case 'loading':
        return <LoadingSpinner inline size="md" className="text-themed-muted" />;
      case 'success':
        return <CheckCircle className={`w-5 h-5 icon-${VARIANT_BY_STATUS.completed}`} />;
      case 'warning':
        return <AlertTriangle className={`w-5 h-5 icon-${VARIANT_BY_STATUS.warning}`} />;
      case 'error':
        return <XCircle className={`w-5 h-5 icon-${VARIANT_BY_STATUS.failed}`} />;
    }
  };

  const getCheckIcon = (id: string) => {
    switch (id) {
      case 'cache':
        return <FolderOpen className="w-5 h-5" />;
      case 'logs':
        return <FileText className="w-5 h-5" />;
      case 'docker':
        return <Container className="w-5 h-5" />;
      default:
        return null;
    }
  };

  const hasErrors = checks.some((c) => c.status === 'error');
  const allSuccess = checks.every((c) => c.status === 'success');
  const isChecking = checkingPermissions;

  // Once a check ends exactly one result message shows (error, summary or timeout), and Recheck
  // belongs inside it rather than in the step's own action row.
  const recheckAction = (
    <Button
      variant="filled"
      color="secondary"
      size="sm"
      className="pointer-target-44"
      onClick={reload}
      loading={isChecking}
    >
      {t('initialization.permissionsCheck.recheck')}
    </Button>
  );

  return (
    <div className="space-y-4">
      <StepHeader
        icon={<Shield className="w-7 h-7 icon-info" />}
        iconBackground="bg-themed-info"
        title={t('initialization.permissionsCheck.title')}
        description={t('initialization.permissionsCheck.subtitle')}
      />

      {/* Permission Checks Grid */}
      <div className="grid grid-cols-1 sm:grid-cols-3 gap-3">
        {checks.map((check) => {
          const checkSurface =
            STATUS_SURFACE_CLASSES[
              check.status === 'success'
                ? VARIANT_BY_STATUS.completed
                : check.status === 'warning'
                  ? VARIANT_BY_STATUS.warning
                  : check.status === 'error'
                    ? VARIANT_BY_STATUS.failed
                    : VARIANT_BY_STATUS.running
            ];
          return (
            <div
              key={check.id}
              className="p-4 rounded-lg border-2 flex flex-col bg-themed-tertiary border-themed-primary"
            >
              {/* Icon and Status Row */}
              <div className="flex items-center justify-between mb-3">
                <div
                  className={`w-10 h-10 rounded-lg flex items-center justify-center ${checkSurface.bg} ${checkSurface.icon}`}
                >
                  {getCheckIcon(check.id)}
                </div>
                {getStatusIcon(check.status)}
              </div>

              {/* Label */}
              <h4 className="font-semibold text-themed-primary text-sm mb-1">{check.label}</h4>

              {/* Status Message */}
              <p className={`text-xs font-medium mb-2 ${checkSurface.text}`}>{check.message}</p>

              {/* Impact message (if exists) */}
              {check.impact && (
                <p
                  className={`text-xs text-themed-muted leading-relaxed${check.path ? ' mb-2' : ''}`}
                >
                  {check.impact}
                </p>
              )}

              {/* Path (if exists). Pinned to the card bottom, so the chips line up across cards. */}
              {check.path && (
                <Tooltip content={check.path} position="top" className="block min-w-0 mt-auto">
                  <code className="block text-xs px-2 py-1 rounded bg-themed-secondary text-themed-muted truncate">
                    {check.path}
                  </code>
                </Tooltip>
              )}
            </div>
          );
        })}
      </div>

      {/* Error message */}
      {error && !timedOut && (
        <Alert color="error" key={checkEnds.ended} action={recheckAction}>
          {error}
        </Alert>
      )}

      {/* Summary Banner */}
      {hasResults && !error && (
        <Alert
          color={allSuccess ? 'success' : hasErrors ? 'error' : 'warning'}
          action={recheckAction}
        >
          {allSuccess
            ? t('initialization.permissionsCheck.allGood')
            : hasErrors
              ? t('initialization.permissionsCheck.hasErrors')
              : t('initialization.permissionsCheck.hasWarnings')}
        </Alert>
      )}

      {timedOut && (
        <Alert color="warning" action={recheckAction}>
          {t('initialization.permissionsCheck.timeoutMessage')}
        </Alert>
      )}

      {/* Action Buttons */}
      <div className="setup-actions">
        <Button
          variant="filled"
          color="secondary"
          onClick={onComplete}
          disabled={isChecking && !showForceContinue}
          className="flex-1"
        >
          {isChecking && showForceContinue
            ? t('initialization.permissionsCheck.continueAnyway')
            : t('initialization.permissionsCheck.continue')}
        </Button>
      </div>
    </div>
  );
};
