// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import React, { useState, useCallback } from 'react';
import { UserPlus, CheckCircle } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import FormField from '@components/ui/FormField';
import { PasswordField } from '@components/ui/PasswordField';
import { PasswordStrengthMeter } from '@components/ui/PasswordStrengthMeter';
import { StepHeader } from '@components/initialization/StepHeader';
import { useSetupStatus } from '@contexts/useSetupStatus';
import { useAuth } from '@contexts/useAuth';
import ApiService from '@services/api.service';
import { API_BASE } from '@utils/constants';
import { validateAccountCredentials } from '@utils/accountCredentials';
import { getChangeErrorMessage } from '@utils/error';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';

interface FormState {
  username: string;
  password: string;
  confirmPassword: string;
  apiKey: string;
}

interface FormErrors {
  username: string | null;
  password: string | null;
  confirmPassword: string | null;
  apiKey: string | null;
}

/**
 * The fields this screen reads from POST /api/account-setup/first-admin and recover-main-admin.
 * `success` comes from MessageResponse. Every refusal either endpoint decides, and the
 * ValidationFilter refusal, names its reason in `stageKey` (with `context` for its values), so it
 * is read in the operator's language; the English `error` beside it is for logs only.
 */
interface CreateAccountResponse {
  success?: boolean;
  stageKey?: string;
  context?: Record<string, unknown>;
}

export const AdminAccountStep: React.FC = () => {
  const { t } = useTranslation();
  const { setupStatus, refreshSetupStatus } = useSetupStatus();
  const { refreshAuth } = useAuth();
  const recovering = setupStatus?.mainAdminRecoveryAvailable === true;
  const [form, setForm] = useState<FormState>({
    username: '',
    password: '',
    confirmPassword: '',
    apiKey: ''
  });
  const [errors, setErrors] = useState<FormErrors>({
    username: null,
    password: null,
    confirmPassword: null,
    apiKey: null
  });
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [submitError, setSubmitError] = useState<FailureAttempt | null>(null);
  // Moves on every check of the fields, so a check that fails the same way again is read out.
  const [checkAttempt, setCheckAttempt] = useState(0);
  const [accountCreated, setAccountCreated] = useState(false);

  const validateForm = useCallback((): boolean => {
    // The credential rules live in one place, shared with the local-password panel of the access
    // setup dialog, so the two screens refuse the same passwords. The server stays the authority.
    const credentials = validateAccountCredentials(
      form.username,
      form.password,
      form.confirmPassword
    );
    const newErrors: FormErrors = {
      username: credentials.username && t(credentials.username),
      password: credentials.password && t(credentials.password),
      confirmPassword: credentials.confirmPassword && t(credentials.confirmPassword),
      apiKey: form.apiKey.trim() ? null : t('initialization.adminAccount.errors.apiKeyRequired')
    };

    setErrors(newErrors);
    setCheckAttempt((attempt) => attempt + 1);
    return Object.values(newErrors).every((error) => error === null);
  }, [form, t]);

  const handleInputChange = useCallback(
    (field: keyof FormState) => (e: React.ChangeEvent<HTMLInputElement>) => {
      setForm((prev: FormState) => ({ ...prev, [field]: e.target.value }));
      setErrors((prev: FormErrors) => ({ ...prev, [field]: null }));
      setSubmitError(null);
    },
    []
  );

  const handleSubmit = useCallback(async () => {
    if (!validateForm()) {
      return;
    }

    setIsSubmitting(true);

    try {
      const response = await fetch(
        `${API_BASE}/account-setup/${recovering ? 'recover-main-admin' : 'first-admin'}`,
        ApiService.getJsonFetchOptions(
          {
            username: form.username.trim(),
            password: form.password,
            apiKey: form.apiKey.trim()
          },
          { method: 'POST' }
        )
      );

      // The endpoint permits five attempts a minute per address, and a throttled request carries
      // no body at all, so parsing it as JSON would report a syntax error instead of the wait.
      if (response.status === 429) {
        setSubmitError(failedAttempt(t('initialization.adminAccount.errors.tooManyAttempts')));
        return;
      }

      // A reverse proxy's HTML error page (502/503/504) is not JSON; fall through to the
      // screen's translated failure sentence instead of showing the raw parser SyntaxError.
      const data: CreateAccountResponse = await response.json().catch(() => ({}));

      if (response.ok && data.success) {
        if (recovering) await refreshAuth();
        setAccountCreated(true);
        // The account now exists and the server has closed the claim window, so re-reading setup
        // status drops the recovery gate and lets this screen close.
        setTimeout(() => {
          void refreshSetupStatus();
        }, 1500);
      } else {
        // Only the key is shown, never the English beside it. The form checks every rule the
        // server's validator holds before it sends (utils/accountCredentials.ts), so a per-field
        // refusal follows only a request built by hand and reads as the "Validation failed"
        // sentence. A body with no key (a framework exception in Development) gets this screen's
        // own sentence.
        setSubmitError(
          failedAttempt(
            data.stageKey
              ? t(data.stageKey, data.context ?? undefined)
              : t(
                  recovering
                    ? 'initialization.adminAccount.errors.recoverFailed'
                    : 'initialization.adminAccount.errors.createFailed'
                )
          )
        );
      }
    } catch (error: unknown) {
      setSubmitError(failedAttempt(getChangeErrorMessage(error)));
    } finally {
      setIsSubmitting(false);
    }
  }, [form, recovering, refreshAuth, refreshSetupStatus, t, validateForm]);

  if (accountCreated) {
    return (
      <div className="space-y-5">
        <StepHeader
          icon={<CheckCircle className="w-7 h-7 icon-success" />}
          iconBackground="bg-themed-success"
          title={t(
            recovering
              ? 'initialization.adminAccount.recoveredHeading'
              : 'initialization.adminAccount.createdHeading'
          )}
          description={t(
            recovering
              ? 'initialization.adminAccount.recoveredDescription'
              : 'initialization.adminAccount.createdDescription'
          )}
        />
      </div>
    );
  }

  return (
    <form
      className="space-y-5"
      onSubmit={(event) => {
        event.preventDefault();
        void handleSubmit();
      }}
    >
      <StepHeader
        icon={<UserPlus className="w-7 h-7 icon-info" />}
        iconBackground="bg-themed-info"
        title={t(
          recovering
            ? 'initialization.adminAccount.recoveryHeading'
            : 'initialization.adminAccount.heading'
        )}
        description={t(
          recovering
            ? 'initialization.adminAccount.recoveryDescription'
            : 'initialization.adminAccount.description'
        )}
      />

      {/* The session cookie is only marked Secure on an HTTPS request, because forcing it on a
          plain-HTTP LAN deployment would stop the browser sending it at all. That was a fair trade
          while the only credential was an API key typed once; a password typed on every sign-in
          crosses the same network. isSecureContext is the browser's own answer, so a loopback
          address during setup is not warned about. */}
      {!window.isSecureContext && (
        <Alert color="warning" title={t('initialization.adminAccount.insecureConnection.title')}>
          {t('initialization.adminAccount.insecureConnection.description')}
        </Alert>
      )}

      {/* Username Input */}
      <div>
        <FormField
          label={t('initialization.adminAccount.usernameLabel')}
          error={errors.username}
          attempt={checkAttempt}
        >
          {(field) => (
            <input
              {...field}
              type="text"
              value={form.username}
              onChange={handleInputChange('username')}
              placeholder={t('initialization.adminAccount.usernamePlaceholder')}
              className="themed-input setup-input"
              autoComplete="username"
              // Held while Submit sends it, so the account created is the one on screen.
              readOnly={isSubmitting}
            />
          )}
        </FormField>
      </div>

      {/* Password Input */}
      <div>
        <PasswordField
          label={t('initialization.adminAccount.passwordLabel')}
          value={form.password}
          onChange={handleInputChange('password')}
          error={errors.password}
          attempt={checkAttempt}
          placeholder={t('initialization.adminAccount.passwordPlaceholder')}
          autoComplete="new-password"
          readOnly={isSubmitting}
          inputClassName="themed-input setup-input"
          showPasswordLabel={t('aria.showPassword')}
          hidePasswordLabel={t('aria.hidePassword')}
        />
        <PasswordStrengthMeter
          password={form.password}
          weakLabel={t('passwordStrength.weak')}
          mediumLabel={t('passwordStrength.medium')}
          strongLabel={t('passwordStrength.strong')}
        />
      </div>

      {/* Confirm Password Input */}
      <div>
        <PasswordField
          label={t('initialization.adminAccount.confirmPasswordLabel')}
          value={form.confirmPassword}
          onChange={handleInputChange('confirmPassword')}
          error={errors.confirmPassword}
          attempt={checkAttempt}
          placeholder={t('initialization.adminAccount.confirmPasswordPlaceholder')}
          autoComplete="new-password"
          readOnly={isSubmitting}
          inputClassName="themed-input setup-input"
          showPasswordLabel={t('aria.showPassword')}
          hidePasswordLabel={t('aria.hidePassword')}
        />
      </div>

      {/* API key Input */}
      <div>
        <FormField
          label={t('initialization.adminAccount.apiKeyLabel')}
          error={errors.apiKey}
          attempt={checkAttempt}
          hint={t('initialization.adminAccount.apiKeyHint')}
        >
          {(field) => (
            <input
              {...noAutofill}
              {...field}
              type="password"
              value={form.apiKey}
              onChange={handleInputChange('apiKey')}
              placeholder={t('initialization.adminAccount.apiKeyPlaceholder')}
              className="themed-input setup-input"
              readOnly={isSubmitting}
            />
          )}
        </FormField>
      </div>

      {/* Submit Button */}
      <div className="space-y-3">
        <Button variant="filled" color="primary" type="submit" loading={isSubmitting} fullWidth>
          {t(
            recovering
              ? 'initialization.adminAccount.recoverSubmit'
              : 'initialization.adminAccount.submit'
          )}
        </Button>
      </div>

      {/* Error */}
      {submitError && (
        <Alert key={submitError.attempt} color="error">
          {submitError.text}
        </Alert>
      )}
    </form>
  );
};
