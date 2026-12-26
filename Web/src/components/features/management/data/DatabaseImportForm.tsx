import { noAutofill } from '@utils/autofill';
import { useEffect, useRef, useState } from 'react';
import { CheckCircle, XCircle, ChevronDown, ChevronUp } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import type {
  DataImportCompleteEvent,
  DataImportProgressEvent
} from '@contexts/SignalRContext/types';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useTimeoutCallback } from '@hooks/useTimeoutCallback';
import { Button } from '@components/ui/Button';
import { Checkbox } from '@components/ui/Checkbox';
import { Alert } from '@components/ui/Alert';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import FormField from '@components/ui/FormField';
import { PostgresConnectionFields } from '@components/ui/PostgresConnectionFields';
import type {
  PostgresConnectionField,
  PostgresConnectionValues
} from '@components/ui/PostgresConnectionFields.types';
import ApiService from '@services/api.service';
import { ApiError } from '@services/apiError';
import { formatCount } from '@utils/formatters';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { getErrorMessage, isUnansweredError } from '@utils/error';
import { VARIANT_BY_STATUS } from '@utils/statusVariant';
import {
  IMPORT_CANCELED_STAGE_KEY,
  type ImportResult,
  type ValidationResult
} from '@/types/migration';
import './DatabaseImportForm.css';

// The server answers for an ended run for about 5 minutes, so the reads must come well within that.
const FOLLOW_READ_MS = 10_000;

// Shown in an empty field, and sent for it.
const DEFAULT_PORT = '5432';
const DEFAULT_BATCH_SIZE = '1000';

/** The import this form started, until it has ended. */
interface SentImport {
  /** Null until a progress event or the server's status names the run. */
  operationId: string | null;
  /** The ending the server announced while the request could still answer. */
  ended: DataImportCompleteEvent | null;
  /** The request ended without an answer, so the run is followed by its events and by reads. */
  unanswered: boolean;
}

/** The box above the buttons: a check, or a failed import with the values its own sentence names. */
type ShownCheck = ValidationResult & Pick<DataImportCompleteEvent, 'context'>;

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

  const [pgConfig, setPgConfig] = useState<PostgresConnectionValues>({
    host: 'localhost',
    port: DEFAULT_PORT,
    database: 'lancache',
    username: 'lancache',
    password: ''
  });
  const [showRawConnectionString, setShowRawConnectionString] = useState(false);
  const [rawConnectionString, setRawConnectionString] = useState('');
  const [batchSize, setBatchSize] = useState(DEFAULT_BATCH_SIZE);
  const [overwriteExisting, setOverwriteExisting] = useState(false);
  const [showAdvanced, setShowAdvanced] = useState(false);
  const [validating, setValidating] = useState(false);
  const [importing, setImporting] = useState(false);
  const [validationResult, setValidationResult] = useState<ShownCheck | null>(null);
  const validationRequestRef = useRef(0);
  const [importResult, setImportResult] = useState<ImportResult | null>(null);
  // How an import ended when the server gave no counts for it.
  const [uncountedEnding, setUncountedEnding] = useState<'completed' | 'canceled' | null>(null);
  const sentImportRef = useRef<SentImport | null>(null);
  const scheduleRead = useTimeoutCallback(FOLLOW_READ_MS);
  const [progress, setProgress] = useState<{
    processed: number;
    total: number;
    percent: number;
  } | null>(null);

  // Each ending clears the sent import first, so a second report of the same ending finds none.
  const finishImport = () => {
    sentImportRef.current = null;
    setImporting(false);
  };

  const showImportResult = (result: ImportResult) => {
    finishImport();
    setImportResult(result);
    if (result.stageKey !== IMPORT_CANCELED_STAGE_KEY) onImportComplete(result);
  };

  const showUncountedEnding = (ending: 'completed' | 'canceled') => {
    finishImport();
    setUncountedEnding(ending);
    if (ending === 'completed') {
      // The page needs to hear that the import finished; these zeros are never shown.
      onImportComplete({
        message: '',
        stageKey: 'signalr.generic.complete',
        totalRecords: 0,
        imported: 0,
        skipped: 0,
        errors: 0
      });
    }
  };

  const showImportFailure = (failure: Omit<ShownCheck, 'valid'>) => {
    finishImport();
    setValidationResult({ valid: false, ...failure });
  };

  const showAnnouncedEnding = (event: DataImportCompleteEvent) => {
    if (!event.success && !event.canceled) {
      showImportFailure({ message: '', stageKey: event.stageKey, context: event.context });
      return;
    }
    const { recordsImported, recordsSkipped, recordsErrors, totalRecords } = event;
    if (
      recordsImported == null ||
      recordsSkipped == null ||
      recordsErrors == null ||
      totalRecords == null
    ) {
      showUncountedEnding(event.canceled ? 'canceled' : 'completed');
      return;
    }
    showImportResult({
      message: '',
      stageKey: event.canceled ? IMPORT_CANCELED_STAGE_KEY : event.stageKey,
      totalRecords,
      imported: recordsImported,
      skipped: recordsSkipped,
      errors: recordsErrors
    });
  };

  /** Reads how the import `sent` stands, once its request has ended without an answer. */
  const readImport = async (sent: SentImport): Promise<void> => {
    if (sentImportRef.current !== sent) return;
    // Planned before this read is sent, so one that fails or hangs is followed by another.
    scheduleRead(() => void readImport(sent));
    try {
      const status = await ApiService.getDatabaseImportStatus();
      if (sentImportRef.current !== sent) return;
      if (status.isProcessing) {
        sent.operationId ??= status.operationId ?? null;
        if (sent.operationId === null || status.operationId === sent.operationId) return;
      }
      if (
        sent.ended &&
        (sent.operationId === null || sent.ended.operationId === sent.operationId)
      ) {
        showAnnouncedEnding(sent.ended);
        return;
      }

      const run = sent.operationId ? await ApiService.getTrackedOperation(sent.operationId) : null;
      if (sentImportRef.current !== sent) return;
      switch (run?.status) {
        case 'queued':
        case 'running':
        case 'canceling':
          // The run is still saving how it ended.
          return;
        case 'completed':
        case 'canceled':
          showUncountedEnding(run.status);
          return;
        case 'failed':
          showImportFailure({ message: '', stageKey: 'signalr.dataImport.failed' });
          return;
        default:
          showImportFailure({ message: '', stageKey: 'common.errors.changeNoAnswer' });
      }
    } catch (error: unknown) {
      console.warn('The state of the database import could not be read:', error);
    }
  };

  const { on, off, isConnected } = useSignalR();

  // An ending announced while the connection was down is not sent again.
  useReconnectRefetch(isConnected, () => {
    const sent = sentImportRef.current;
    if (sent?.unanswered) void readImport(sent);
  });

  const handleComplete = (event: DataImportCompleteEvent) => {
    const sent = sentImportRef.current;
    if (!sent || (sent.operationId !== null && event.operationId !== sent.operationId)) return;
    sent.ended = event;
    // The request still brings the ending itself.
    if (!sent.unanswered) return;
    if (sent.operationId === null) void readImport(sent);
    else showAnnouncedEnding(event);
  };
  const handleCompleteRef = useRef(handleComplete);
  handleCompleteRef.current = handleComplete;

  // The import already broadcasts its progress; before this nothing listened, so a long import
  // sat on a spinner telling the user to go and watch the notification bar instead.
  useEffect(() => {
    if (!importing) return;

    const handleProgress = (event: DataImportProgressEvent) => {
      const sent = sentImportRef.current;
      if (!sent) return;
      sent.operationId ??= event.operationId;
      if (event.operationId !== sent.operationId) return;
      setProgress({
        processed: event.recordsProcessed ?? 0,
        total: event.totalRecords ?? 0,
        percent: event.percentComplete
      });
    };

    const onComplete = (event: DataImportCompleteEvent) => handleCompleteRef.current(event);

    on('DataImportProgress', handleProgress as (...args: unknown[]) => void);
    on('DataImportComplete', onComplete as (...args: unknown[]) => void);
    return () => {
      off('DataImportProgress', handleProgress as (...args: unknown[]) => void);
      off('DataImportComplete', onComplete as (...args: unknown[]) => void);
    };
  }, [importing, on, off]);

  // An edit ends the running check: its answer is for a connection no longer in the form.
  const resetValidation = () => {
    validationRequestRef.current += 1;
    setValidating(false);
    setValidationResult(null);
  };

  const handlePostgresFieldChange = (field: PostgresConnectionField, value: string) => {
    setPgConfig((prev) => ({ ...prev, [field]: value }));
    resetValidation();
  };

  const getEffectiveConnectionString = (): string => {
    if (showRawConnectionString) return rawConnectionString;
    const { host, port, database, username, password } = pgConfig;
    // Quotes keep a `;`, a quote or an outer space inside its value. An empty value stays bare,
    // which the parser reads as not given.
    const quoted = (value: string): string =>
      value === '' ? '' : `"${value.replace(/"/g, '""')}"`;
    return `Host=${quoted(host.trim())};Port=${Number(port.trim() || DEFAULT_PORT)};Database=${quoted(database)};Username=${quoted(username)};Password=${quoted(password)}`;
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

    const port = pgConfig.port.trim();
    if (
      !showRawConnectionString &&
      port !== '' &&
      (!/^\d+$/.test(port) || Number(port) < 1 || Number(port) > 65535)
    ) {
      setValidationResult({
        valid: false,
        message: '',
        stageKey: 'initialization.externalDb.errors.portRange'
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

    const sent: SentImport = { operationId: null, ended: null, unanswered: false };
    sentImportRef.current = sent;
    setImporting(true);
    setImportResult(null);
    setUncountedEnding(null);
    // Drop any counts left by a previous run so the bar cannot open on stale numbers.
    setProgress(null);

    const cs = getEffectiveConnectionString();

    try {
      showImportResult(
        await ApiService.importFromLancacheManager(
          cs,
          parseInt(batchSize) || Number(DEFAULT_BATCH_SIZE),
          overwriteExisting
        )
      );
    } catch (error: unknown) {
      const status = error instanceof ApiError ? error.status : null;
      // The server answered with a refusal, even when its body names no reason.
      const answered = status !== null && ![502, 503, 504].includes(status);
      if (answered || !isUnansweredError(error)) {
        showImportFailure({
          message: getErrorMessage(error),
          stageKey: 'initialization.importHistorical.importFailed'
        });
        return;
      }
      // The import does not stop when its request is lost.
      sent.unanswered = true;
      if (sent.ended && sent.ended.operationId === sent.operationId) {
        showAnnouncedEnding(sent.ended);
      } else {
        await readImport(sent);
      }
    }
  };

  const importCanceled = importResult?.stageKey === IMPORT_CANCELED_STAGE_KEY;
  // The setup step moves on by itself after an import, so its form stays locked until then.
  const setupFinished =
    showSkipButton &&
    ((importResult !== null && !importCanceled) || uncountedEnding === 'completed');
  const isDisabled = disabled || importing || setupFinished;
  const hasValidInput = getEffectiveConnectionString().trim().length > 0;

  return (
    <div className={`database-import-form ${className}`}>
      {/* LANCache Manager form */}
      <div className="database-import-form__postgres-fields">
        {!showRawConnectionString && (
          <PostgresConnectionFields
            values={pgConfig}
            labels={{
              host: t('initialization.postgresFields.host'),
              port: t('initialization.postgresFields.port'),
              database: t('initialization.postgresFields.database'),
              username: t('initialization.postgresFields.username'),
              password: t('initialization.postgresFields.password')
            }}
            onFieldChange={handlePostgresFieldChange}
            portPlaceholder={DEFAULT_PORT}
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
              onChange={(e) => setBatchSize(e.target.value)}
              placeholder={DEFAULT_BATCH_SIZE}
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
          {t(validationResult.stageKey, {
            detail: validationResult.message,
            ...validationResult.context
          })}
          {validationResult.recordCount != null &&
            ` ${t('initialization.importHistorical.foundRecords', {
              count: validationResult.recordCount ?? 0,
              formattedCount: formatCount(validationResult.recordCount ?? 0)
            })}`}
        </Alert>
      )}

      {/* Import in Progress */}
      {importing && (
        <Alert color="info" icon={<LoadingSpinner inline size="sm" />}>
          {progress && progress.total > 0
            ? `${t('signalr.dataImport.progress', {
                processed: formatCount(progress.processed),
                total: formatCount(progress.total)
              })} (${Math.round(progress.percent)}%)`
            : `${t('initialization.importHistorical.importing')} - ${t('initialization.importHistorical.checkNotifications')}`}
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

      {uncountedEnding && (
        <Alert color={VARIANT_BY_STATUS[uncountedEnding]}>
          {t(
            uncountedEnding === 'canceled'
              ? 'signalr.dataImport.canceled'
              : 'signalr.generic.complete'
          )}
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
