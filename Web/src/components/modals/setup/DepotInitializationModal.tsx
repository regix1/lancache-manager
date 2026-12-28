// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { Rocket, ArrowLeft } from 'lucide-react';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { Alert } from '@components/ui/Alert';
import { Tooltip } from '@components/ui/Tooltip';
import { Button } from '@components/ui/Button';
import { SetupGate } from '@components/modals/SetupGate';
import { useTranslation } from 'react-i18next';
import { useInitializationFlow, type InitStep } from '@hooks/useInitializationFlow';
import {
  DatabaseSetupStep,
  ExternalDatabaseSetupStep,
  ExternalDbInfoStep,
  PermissionsCheckStep,
  ImportHistoricalDataStep,
  PlatformSetupStep,
  EpicAuthStep,
  XboxAuthStep,
  SteamApiKeyStep,
  SteamPicsAuthStep,
  DepotInitStep,
  PicsProgressStep,
  LogProcessingStep,
  AdminAccountStep
} from '../../initialization/steps';

interface DepotInitializationModalProps {
  /** False fades the wizard out; the host keeps it drawn until the fade has run. */
  opened: boolean;
  onInitialized: () => void;
}

const DepotInitializationModal: React.FC<DepotInitializationModalProps> = ({
  opened,
  onInitialized
}) => {
  const { t } = useTranslation();

  const {
    currentStep,
    stepInfo,
    dataSourceChoice,
    syncError,
    isCheckingAuth,
    picsData,
    usingSteamAuth,
    backButtonDisabled,
    setBackButtonDisabled,
    completedPlatforms,
    handleGoBack,
    handleDatabaseSetupComplete,
    handleExternalDbFormComplete,
    handleExternalDbConfirmContinue,
    handlePermissionsCheckComplete,
    handleImportComplete,
    handleSelectPlatform,
    handlePlatformContinue,
    handlePlatformSkip,
    handleEpicAuthComplete,
    handleEpicAuthSkip,
    handleXboxAuthComplete,
    handleXboxAuthSkip,
    handleSteamApiKeyComplete,
    handleSteamAuthComplete,
    handleDepotInitComplete,
    handleDepotInitGenerateOwn,
    handleDepotInitContinue,
    handlePicsProgressComplete,
    handlePicsProgressCancel,
    handleLogProcessingComplete,
    handleLogProcessingSkip,
    handleBackToSteamAuth
  } = useInitializationFlow({ onInitialized });

  const renderStep = (step: InitStep): React.ReactNode => {
    // Show loading until setup status is known and the correct step is resolved.
    if (isCheckingAuth) {
      return (
        <div className="flex flex-col items-center justify-center py-12">
          <LoadingSpinner size="lg" className="icon-primary mb-4" />
          <p className="text-themed-secondary">{t('common.loading')}</p>
        </div>
      );
    }

    switch (step) {
      case 'database-setup':
        return <DatabaseSetupStep onSetupComplete={handleDatabaseSetupComplete} />;

      case 'external-db-form':
        return <ExternalDatabaseSetupStep onSetupComplete={handleExternalDbFormComplete} />;

      case 'external-db-confirm':
        return <ExternalDbInfoStep onContinue={handleExternalDbConfirmContinue} />;

      case 'permissions-check':
        return <PermissionsCheckStep onComplete={handlePermissionsCheckComplete} />;

      case 'import-historical-data':
        return (
          <ImportHistoricalDataStep
            onComplete={handleImportComplete}
            onSkip={handleImportComplete}
          />
        );

      case 'platform-setup':
        return (
          <PlatformSetupStep
            onSelectPlatform={handleSelectPlatform}
            onContinue={handlePlatformContinue}
            onSkip={handlePlatformSkip}
            completedPlatforms={completedPlatforms}
          />
        );

      case 'steam-api-key':
        return <SteamApiKeyStep onComplete={handleSteamApiKeyComplete} />;

      case 'steam-auth':
        return <SteamPicsAuthStep onComplete={handleSteamAuthComplete} />;

      case 'depot-init':
        return (
          <DepotInitStep
            picsData={picsData}
            usingSteamAuth={usingSteamAuth}
            hideOptions={dataSourceChoice === 'github'}
            onGenerateOwn={handleDepotInitGenerateOwn}
            onContinue={handleDepotInitContinue}
            onComplete={handleDepotInitComplete}
            onBackToSteamAuth={handleBackToSteamAuth}
          />
        );

      case 'pics-progress':
        return (
          <PicsProgressStep
            onComplete={handlePicsProgressComplete}
            onProcessingStateChange={setBackButtonDisabled}
            onCancel={handlePicsProgressCancel}
          />
        );

      case 'epic-auth':
        return (
          <EpicAuthStep
            onComplete={handleEpicAuthComplete}
            onSkip={handleEpicAuthSkip}
            onAuthStateChange={setBackButtonDisabled}
          />
        );

      case 'xbox-auth':
        return (
          <XboxAuthStep
            onComplete={handleXboxAuthComplete}
            onSkip={handleXboxAuthSkip}
            onAuthStateChange={setBackButtonDisabled}
          />
        );

      case 'log-processing':
        return (
          <LogProcessingStep
            onComplete={handleLogProcessingComplete}
            onSkip={handleLogProcessingSkip}
            onProcessingStateChange={setBackButtonDisabled}
          />
        );

      // The step takes no completion callback: an installation reaches it only because no account
      // exists, so re-reading the setup status is what ends it, and the step does that itself.
      case 'admin-account':
        return <AdminAccountStep />;

      default:
        return null;
    }
  };

  return (
    <SetupGate
      maxWidth="4xl"
      opened={opened}
      icon={<Rocket className="w-5 h-5 text-primary" aria-hidden="true" />}
      title={t('initialization.modal.setupWizard')}
      leading={
        currentStep !== 'database-setup' &&
        currentStep !== 'external-db-form' &&
        currentStep !== 'external-db-confirm' &&
        currentStep !== 'admin-account' && (
          <Tooltip
            content={
              backButtonDisabled
                ? t('initialization.modal.cannotGoBack')
                : t('initialization.modal.goBack')
            }
            position="top"
          >
            <Button
              type="button"
              variant="transparent"
              className={`btn-icon-square btn-icon-square--sm pointer-target-44 p-1.5 rounded-lg transition-colors ${
                backButtonDisabled
                  ? 'text-themed-muted cursor-not-allowed opacity-50'
                  : 'text-themed-secondary cursor-pointer'
              }`}
              onClick={backButtonDisabled ? undefined : handleGoBack}
              disabled={backButtonDisabled}
              aria-label={
                backButtonDisabled
                  ? t('initialization.modal.cannotGoBack')
                  : t('initialization.modal.goBack')
              }
            >
              <ArrowLeft className="w-5 h-5" />
            </Button>
          </Tooltip>
        )
      }
      steps={{ current: stepInfo.number, total: stepInfo.total, label: t('aria.progressLabel') }}
    >
      {syncError && (
        <Alert color="error" className="mb-4" key={syncError.attempt}>
          {syncError.text}
        </Alert>
      )}
      {renderStep(currentStep)}
    </SetupGate>
  );
};

export default DepotInitializationModal;
