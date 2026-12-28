// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import React, { useState, useCallback } from 'react';
import { Database, CheckCircle } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import FormField from '@components/ui/FormField';
import { PasswordField } from '@components/ui/PasswordField';
import { PasswordStrengthMeter } from '@components/ui/PasswordStrengthMeter';
import { StepHeader } from '@components/initialization/StepHeader';
import { useAuth } from '@contexts/useAuth';
import ApiService from '@services/api.service';
import { validateAccountCredentials } from '@utils/accountCredentials';
import { API_BASE } from '@utils/constants';
import { getChangeErrorMessage } from '@utils/error';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';

interface DatabaseSetupStepProps {
  onSetupComplete: () => void;
}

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

interface CredentialsResponse {
  success: boolean;
  message: string;
}

export const DatabaseSetupStep: React.FC<DatabaseSetupStepProps> = ({ onSetupComplete }) => {
  const { t } = useTranslation();
  const { authenticationEnabled } = useAuth();
  const [form, setForm] = useState<FormState>({
    username: 'lancache',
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
  const [setupSuccess, setSetupSuccess] = useState(false);

  const validateForm = useCallback((): boolean => {
    const newErrors: FormErrors = {
      username: null,
      password: null,
      confirmPassword: null,
      apiKey: null
    };

    if (!form.username.trim()) {
      newErrors.username = t('initialization.databaseSetup.errors.usernameRequired');
    }

    const blockedPasswords = [
      'lancache',
      'password',
      '12345678',
      'admin123',
      'qwerty123',
      'lancache1',
      'lancache123'
    ];
    // Every password in this list is also too short, so the list is asked first, as on the server.
    const passwordError = blockedPasswords.includes(form.password.toLowerCase())
      ? 'initialization.databaseSetup.errors.passwordTooCommon'
      : validateAccountCredentials(form.username, form.password, form.confirmPassword).password;
    newErrors.password = passwordError && t(passwordError);

    if (!form.confirmPassword) {
      newErrors.confirmPassword = t('initialization.databaseSetup.errors.confirmPasswordRequired');
    } else if (form.password !== form.confirmPassword) {
      newErrors.confirmPassword = t('initialization.databaseSetup.errors.passwordsDoNotMatch');
    }

    if (authenticationEnabled === false && !form.apiKey.trim()) {
      newErrors.apiKey = t('initialization.apiKey.errors.required');
    }

    setErrors(newErrors);
    setCheckAttempt((attempt) => attempt + 1);
    return Object.values(newErrors).every((error) => error === null);
  }, [authenticationEnabled, form, t]);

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
        `${API_BASE}/setup/credentials`,
        ApiService.getJsonFetchOptions(
          {
            username: form.username.trim(),
            password: form.password
          },
          {
            method: 'POST',
            ...(authenticationEnabled === false
              ? { headers: { 'X-Api-Key': form.apiKey.trim() } }
              : {})
          }
        )
      );

      // A refusal throws here and carries its i18n key to getChangeErrorMessage below.
      await ApiService.handleResponse<CredentialsResponse>(response);

      setSetupSuccess(true);
      setTimeout(() => {
        onSetupComplete();
      }, 1500);
    } catch (error: unknown) {
      setSubmitError(failedAttempt(getChangeErrorMessage(error)));
    } finally {
      setIsSubmitting(false);
    }
  }, [authenticationEnabled, form, validateForm, onSetupComplete]);

  if (setupSuccess) {
    return (
      <div className="space-y-5">
        <StepHeader
          icon={<CheckCircle className="w-7 h-7 icon-success" />}
          iconBackground="bg-themed-success"
          title={t('initialization.databaseSetup.savedHeading')}
          description={t('initialization.databaseSetup.savedDescription')}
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
        icon={<Database className="w-7 h-7 icon-info" />}
        iconBackground="bg-themed-info"
        title={t('initialization.databaseSetup.heading')}
        description={t('initialization.databaseSetup.description')}
      />

      {/* Username Input */}
      <div>
        <FormField
          label={t('initialization.databaseSetup.usernameLabel')}
          error={errors.username}
          attempt={checkAttempt}
        >
          {(field) => (
            <input
              {...field}
              type="text"
              value={form.username}
              onChange={handleInputChange('username')}
              placeholder={t('initialization.databaseSetup.usernamePlaceholder')}
              className="themed-input setup-input"
              autoComplete="username"
              // Held while Submit sends it, so the credentials saved are the ones on screen.
              readOnly={isSubmitting}
            />
          )}
        </FormField>
      </div>

      {/* Password Input */}
      <div>
        <PasswordField
          label={t('initialization.databaseSetup.passwordLabel')}
          value={form.password}
          onChange={handleInputChange('password')}
          error={errors.password}
          attempt={checkAttempt}
          placeholder={t('initialization.databaseSetup.passwordPlaceholder')}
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
          label={t('initialization.databaseSetup.confirmPasswordLabel')}
          value={form.confirmPassword}
          onChange={handleInputChange('confirmPassword')}
          error={errors.confirmPassword}
          attempt={checkAttempt}
          placeholder={t('initialization.databaseSetup.confirmPasswordPlaceholder')}
          autoComplete="new-password"
          readOnly={isSubmitting}
          inputClassName="themed-input setup-input"
          showPasswordLabel={t('aria.showPassword')}
          hidePasswordLabel={t('aria.hidePassword')}
        />
      </div>

      {authenticationEnabled === false && (
        <div>
          <FormField
            label={t('initialization.databaseSetup.apiKeyLabel')}
            error={errors.apiKey}
            attempt={checkAttempt}
            hint={t('initialization.databaseSetup.apiKeyHint')}
          >
            {(field) => (
              <input
                {...noAutofill}
                {...field}
                type="password"
                value={form.apiKey}
                onChange={handleInputChange('apiKey')}
                placeholder={t('initialization.databaseSetup.apiKeyPlaceholder')}
                className="themed-input setup-input"
                readOnly={isSubmitting}
              />
            )}
          </FormField>
        </div>
      )}

      {/* Submit Button */}
      <div className="space-y-3">
        <Button variant="filled" color="primary" type="submit" loading={isSubmitting} fullWidth>
          {t('initialization.databaseSetup.submit')}
        </Button>
      </div>

      {/* Info Box */}
      <div className="p-3 rounded-lg text-sm bg-themed-tertiary">
        <p className="text-themed-secondary">
          <strong className="text-themed-primary">
            {t('initialization.databaseSetup.infoTitle')}
          </strong>{' '}
          {t('initialization.databaseSetup.infoBody')}
        </p>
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
