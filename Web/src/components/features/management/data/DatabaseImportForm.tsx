import { noAutofill } from '@utils/autofill';
import { useEffect, useRef, useState } from 'react';
import { CheckCircle, XCircle, ChevronDown, ChevronUp } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import type { DataImportProgressEvent } from '@contexts/SignalRContext/types';
import { Button } from '@components/ui/Button';
import { Checkbox } from '@components/ui/Checkbox';
import { Alert } from '@components/ui/Alert';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import FormField from '@components/ui/FormField';
import { PostgresConnectionFields } from '@components/ui/PostgresConnectionFields';
import type { PostgresConnectionField } from '@components/ui/PostgresConnectionFields.types';
import ApiService from '@services/api.service';
import { formatCount } from '@utils/formatters';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { getErrorMessage } from '@utils/error';
import {
  IMPORT_CANCELED_STAGE_KEY,
  type ImportResult,
  type ValidationResult,
  type PostgresConnectionConfig
} from '@/types/migration';
import './DatabaseImportForm.css';

interface DatabaseImportFormProps {
  onImportComplete: (result: ImportResult) => void;
  onSkip?: () => void;
  showSkipButton?: boolean;
  disabled?: boolean;
  className?: string;
}

export function DatabaseImportForm({
  onImportComplete,
  onSkip,
  showSkipButton = false,
  disabled = false,
  className = ''
}: DatabaseImportFormProps) {
  const { t } = useTranslation();

  const [pgConfig, setPgConfig] = useState<PostgresConnectionConfig>({
    host: 'localhost',
    port: 5432,
    database: 'lancache',
    username: 'lancache',
    password: ''
  });
  const [showRawConnectionString, setShowRawConnectionString] = useState(false);
  const [rawConnectionString, setRawConnectionString] = useState('');
  const [batchSize, setBatchSize] = useState(1000);
  const [overwriteExisting, setOverwriteExisting] = useState(false);
  const [showAdvanced, setShowAdvanced] = useState(false);
  const [validating, setValidating] = useState(false);
  const [importing, setImporting] = useState(false);
  const [validationResult, setValidationResult] = useState<ValidationResult | null>(null);
  const validationRequestRef = useRef(0);
  const [importResult, setImportResult] = useState<ImportResult | null>(null);
  const [progress, setProgress] = useState<{
    processed: number;
    total: number;
    percent: number;
  } | null>(null);

  // The import already broadcasts its progress; before this nothing listened, so a long import
  // sat on a spinner telling the user to go and watch the notification bar instead.
  const { on, off } = useSignalR();
  useEffect(() => {
    if (!importing) return;

    const handleProgress = (event: DataImportProgressEvent) => {
      setProgress({
        processed: event.recordsProcessed ?? 0,
        total: event.totalRecords ?? 0,
        percent: event.percentComplete
      });
    };

    on('DataImportProgress', handleProgress as (...args: unknown[]) => void);
    return () => {
      off('DataImportProgress', handleProgress as (...args: unknown[]) => void);
    };
  }, [importing, on, off]);

  // An edit ends the running check: its answer is for a connection no longer in the form.
  const resetValidation = () => {
    validationRequestRef.current += 1;
    setValidating(false);
    setValidationResult(null);
  };

  const handlePostgresFieldChange = (field: PostgresConnectionField, value: string) => {
    setPgConfig((prev) => ({
      ...prev,
      [field]: field === 'port' ? parseInt(value) || 5432 : value
    }));
    resetValidation();
  };

  const getEffectiveConnectionString = (): string => {
    if (showRawConnectionString) return rawConnectionString;
    const { host, port, database, username, password } = pgConfig;
    // Quotes keep a `;`, a quote or an outer space inside its value. An empty value stays bare,
    // which the parser reads as not given.
    const quoted = (value: string): string =>
      value === '' ? '' : `"${value.replace(/"/g, '""')}"`;
    return `Host=${quoted(host.trim())};Port=${port};Database=${quoted(database)};Username=${quoted(username)};Password=${quoted(password)}`;
  };

  const handleValidate = async () => {
    const cs = getEffectiveConnectionString().trim();
    if (!cs) {
      setValidationResult({
        valid: false,
        message: '',
        stageKey: 'initialization.importHistorical.pleaseEnter'
      });
      return;
    }

    setValidating(true);
    const request = ++validationRequestRef.current;

    try {
      const result = await ApiService.validateMigrationConnection(cs);
      if (validationRequestRef.current !== request) return;
      setValidationResult(result);
    } catch (error: unknown) {
      if (validationRequestRef.current !== request) return;
      setValidationResult({
        valid: false,
        message: getErrorMessage(error),
        stageKey: 'management.database.import.connectionFailed'
      });
    } finally {
      if (validationRequestRef.current === request) setValidating(false);
    }
  };

  const handleImport = async () => {
    if (!validationResult?.valid) return;

    setImporting(true);
    setImportResult(null);
    // Drop any counts left by a previous run so the bar cannot open on stale numbers.
    setProgress(null);

    const cs = getEffectiveConnectionString();

    try {
      const result = await ApiService.importFromLancacheManager(cs, batchSize, overwriteExisting);
      setImportResult(result);
      onImportComplete(result);
    } catch (error: unknown) {
      setValidationResult({
        valid: false,
        message: getErrorMessage(error),
        stageKey: 'initialization.importHistorical.importFailed'
      });
    } finally {
      setImporting(false);
    }
  };

  const importCanceled = importResult?.stageKey === IMPORT_CANCELED_STAGE_KEY;
  // The setup step moves on by itself after an import, so its form stays locked until then.
  const setupFinished = showSkipButton && importResult !== null && !importCanceled;
  const isDisabled = disabled || importing || setupFinished;
  const hasValidInput = getEffectiveConnectionString().trim().length > 0;

  return (
    <div className={`database-import-form ${className}`}>
      {/* LANCache Manager form */}
      <div className="database-import-form__postgres-fields">
        {!showRawConnectionString && (
          <PostgresConnectionFields
            values={{
              host: pgConfig.host,
              port: String(pgConfig.port),
              database: pgConfig.database,
              username: pgConfig.username,
              password: pgConfig.password
            }}
            labels={{
              host: t('initialization.postgresFields.host'),
              port: t('initialization.postgresFields.port'),
              database: t('initialization.postgresFields.database'),
              username: t('initialization.postgresFields.username'),
              password: t('initialization.postgresFields.password')
            }}
            onFieldChange={handlePostgresFieldChange}
            inputClassName="w-full px-3 py-2.5 themed-input"
            disabled={isDisabled}
          />
        )}

        {showRawConnectionString && (
          <div className="database-import-form__field">
            <FormField label={t('initialization.importHistorical.connectionString')}>
              {(field) => (
                <input
                  {...noAutofill}
                  {...field}
                  type="text"
                  value={rawConnectionString}
                  onChange={(e) => {
                    setRawConnectionString(e.target.value);
                    resetValidation();
                  }}
                  placeholder="Host=localhost;Port=5432;Database=lancache;Username=postgres;Password=..."
                  className="w-full px-3 py-2.5 themed-input"
                  disabled={isDisabled}
                />
              )}
            </FormField>
          </div>
        )}

        <Button
          type="button"
          variant="transparent"
          size="xs"
          onClick={() => {
            setShowRawConnectionString((prev) => !prev);
            resetValidation();
          }}
          className="text-xs text-themed-muted hover:text-themed-secondary transition-colors text-left"
          disabled={isDisabled}
        >
          {showRawConnectionString
            ? t('initialization.importHistorical.useFields')
            : t('initialization.importHistorical.useConnectionString')}
        </Button>
      </div>

      {/* Advanced Options */}
      <div className="database-import-form__advanced-toggle border border-themed-secondary">
        <Button
          type="button"
          variant="default"
          fullWidth
          onClick={() => setShowAdvanced(!showAdvanced)}
          className="database-import-form__advanced-toggle-btn text-themed-secondary bg-themed-tertiary hover:bg-themed-hover"
        >
          <span>{t('initialization.importHistorical.advancedOptions')}</span>
          {showAdvanced ? <ChevronUp className="w-4 h-4" /> : <ChevronDown className="w-4 h-4" />}
        </Button>
        <CollapsibleRegion
          open={showAdvanced}
          contentClassName="database-import-form__advanced-content bg-themed-secondary"
        >
          <div className="flex items-center gap-2">
            <label className="text-sm text-themed-secondary whitespace-nowrap">
              {t('initialization.importHistorical.batchSize')}:
            </label>
            <input
              {...noAutofill}
              type="number"
              value={batchSize}
              onChange={(e) => setBatchSize(parseInt(e.target.value) || 1000)}
              min="100"
              max="10000"
              step="100"
              className="w-24 px-2 py-1 themed-input text-sm"
              disabled={isDisabled}
            />
          </div>
          <Checkbox
            checked={overwriteExisting}
            onChange={(e) => setOverwriteExisting(e.target.checked)}
            label={t('initialization.importHistorical.updateExisting')}
            disabled={isDisabled}
          />
        </CollapsibleRegion>
      </div>

      {/* Validation Result */}
      {validationResult && (
        <Alert
          color={validationResult.valid ? 'success' : 'error'}
          icon={
            validationResult.valid ? (
              <CheckCircle className="w-4 h-4" />
            ) : (
              <XCircle className="w-4 h-4" />
            )
          }
        >
          {t(validationResult.stageKey, { detail: validationResult.message })}
          {validationResult.recordCount != null &&
            ` ${t('initialization.importHistorical.foundRecords', {
              count: validationResult.recordCount ?? 0,
              formattedCount: formatCount(validationResult.recordCount ?? 0)
            })}`}
        </Alert>
      )}

      {/* Import in Progress */}
      {importing && (
        <Alert color="info">
          <div className="flex items-center gap-2">
            <LoadingSpinner inline size="sm" />
            <span>
              {progress && progress.total > 0
                ? `${t('signalr.dataImport.progress', {
                    processed: formatCount(progress.processed),
                    total: formatCount(progress.total)
                  })} (${Math.round(progress.percent)}%)`
                : `${t('initialization.importHistorical.importing')} - ${t('initialization.importHistorical.checkNotifications')}`}
            </span>
          </div>
        </Alert>
      )}

      {/* Import Result */}
      {importResult && (
        <Alert
          color={importCanceled || importResult.errors > 0 ? 'warning' : 'success'}
          title={t(importResult.stageKey, {
            imported: formatCount(importResult.imported),
            skipped: formatCount(importResult.skipped),
            errors: formatCount(importResult.errors)
          })}
        >
          <div className="database-import-form__import-result-grid">
            <div>
              <span>
                {t('initialization.importHistorical.total', {
                  count: importResult.totalRecords,
                  formattedCount: formatCount(importResult.totalRecords)
                })}
              </span>
            </div>
            <div>
              <span>
                {t('initialization.importHistorical.imported', {
                  count: importResult.imported,
                  formattedCount: formatCount(importResult.imported)
                })}
              </span>
            </div>
            <div>
              <span>
                {t('initialization.importHistorical.skipped', {
                  count: importResult.skipped,
                  formattedCount: formatCount(importResult.skipped)
                })}
              </span>
            </div>
            <div>
              <span>
                {t('initialization.importHistorical.errors', {
                  count: importResult.errors,
                  formattedCount: formatCount(importResult.errors)
                })}
              </span>
            </div>
          </div>
        </Alert>
      )}

      {/* Action Buttons */}
      {!setupFinished && (
        <div
          className={`database-import-form__action-buttons ${showSkipButton ? 'database-import-form__action-buttons--with-skip' : ''}`}
        >
          <Button
            variant="default"
            onClick={handleValidate}
            loading={validating}
            disabled={disabled || !hasValidInput || importing}
          >
            {t('initialization.importHistorical.validate')}
          </Button>

          <Button
            variant="filled"
            color="run"
            onClick={handleImport}
            loading={importing}
            disabled={disabled || !validationResult?.valid || validating}
          >
            {t('management.dataImporter.buttons.importRecords', {
              count: validationResult?.recordCount ?? 0,
              formattedCount: formatCount(validationResult?.recordCount ?? 0)
            })}
          </Button>

          {showSkipButton && onSkip && (
            <Button variant="default" onClick={onSkip} disabled={importing}>
              {t('initialization.importHistorical.skip')}
            </Button>
          )}
        </div>
      )}

      {showSkipButton && !setupFinished && (
        <p className="text-xs text-themed-muted text-center">
          {t('initialization.importHistorical.skipNotice')}
        </p>
      )}
    </div>
  );
}
