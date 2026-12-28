// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import FormField from './FormField';
import type { CredentialFieldsProps } from './CredentialFields.types';
import { noAutofill } from '@utils/autofill';
import { requiresApiKey, usesOidc } from '@utils/accountMode';

const inputClassName = 'w-full px-3 text-sm themed-input control-h-md';

/**
 * The API key, username and password block that every sign-in surface renders.
 *
 * Three copies of it drifted apart: one screen rendered the API key as plain text while the other
 * two masked it, so the same secret was readable over a shoulder on one screen and not the others.
 * The key owns the whole installation, so it is masked here the way a password is, once, for every
 * caller.
 *
 * Enter lives here too. Each copy carried its own key handler that submitted only once all three
 * fields were filled, and each checked a differently named loading flag. The caller's submit handler
 * ignores a repeat submit while one runs, so this component only checks that the fields are filled.
 */
const CredentialFields: React.FC<CredentialFieldsProps> = ({
  apiKey,
  username,
  password,
  onChange,
  onSubmit,
  apiKeyPlaceholder,
  autoFocus,
  accountMode = 'apiKeyPassword'
}) => {
  const { t } = useTranslation();

  const keyRequired = requiresApiKey(accountMode);
  const oidc = usesOidc(accountMode);
  const credentialsFilled =
    (!keyRequired || apiKey.trim() !== '') && (oidc || (username.trim() !== '' && password !== ''));

  const handleKeyDown = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (e.key === 'Enter') {
      e.preventDefault();
      if (credentialsFilled) onSubmit();
    }
  };

  return (
    <>
      {keyRequired && (
        <div>
          <FormField label={t('modals.auth.labels.apiKey')}>
            {(field) => (
              <input
                {...field}
                type="password"
                value={apiKey}
                onChange={(e) => onChange('apiKey', e.target.value)}
                onKeyDown={handleKeyDown}
                placeholder={apiKeyPlaceholder}
                className={inputClassName}
                {...noAutofill}
                name="installation-key"
                spellCheck={false}
                autoFocus={autoFocus}
              />
            )}
          </FormField>
        </div>
      )}

      {!oidc && (
        <>
          <div>
            <FormField label={t('modals.auth.labels.username')}>
              {(field) => (
                <input
                  {...field}
                  type="text"
                  value={username}
                  onChange={(e) => onChange('username', e.target.value)}
                  onKeyDown={handleKeyDown}
                  placeholder={t('modals.auth.placeholders.enterUsername')}
                  className={inputClassName}
                  autoComplete="username"
                  name="username"
                  autoFocus={autoFocus && !keyRequired}
                />
              )}
            </FormField>
          </div>

          <div>
            <FormField label={t('modals.auth.labels.password')}>
              {(field) => (
                <input
                  {...field}
                  type="password"
                  value={password}
                  onChange={(e) => onChange('password', e.target.value)}
                  onKeyDown={handleKeyDown}
                  placeholder={t('modals.auth.placeholders.enterPassword')}
                  className={inputClassName}
                  autoComplete="current-password"
                  name="password"
                />
              )}
            </FormField>
          </div>
        </>
      )}
    </>
  );
};

export default CredentialFields;
