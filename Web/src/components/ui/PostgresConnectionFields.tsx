// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import type { ChangeEvent } from 'react';
import FormField from '@components/ui/FormField';
import { PasswordField } from '@components/ui/PasswordField';
import type {
  PostgresConnectionField,
  PostgresConnectionLabels,
  PostgresConnectionValues
} from './PostgresConnectionFields.types';

interface PostgresConnectionFieldsProps {
  values: PostgresConnectionValues;
  labels: PostgresConnectionLabels;
  onFieldChange: (field: PostgresConnectionField, value: string) => void;
  /** Shown in an empty port field, for a caller that sends a default for it. */
  portPlaceholder?: string;
  /** Full input class string, copied verbatim from the caller's family of forms. */
  inputClassName: string;
  disabled?: boolean;
  /** Keeps the values fixed while a submit that sent them runs, without disabling the fields. */
  readOnly?: boolean;
  /** Renders the password field as a `PasswordField` with a reveal toggle when set. Only
   *  `ExternalDatabaseSetupStep` offers a reveal today; `DatabaseImportForm` does not. */
  passwordReveal?: { showLabel: string; hideLabel: string };
  /** Per-field validation message, shown under the matching input. `ExternalDatabaseSetupStep`
   *  validates before submit; `DatabaseImportForm` names a wrong port in its result box and
   *  omits this. */
  errors?: Partial<Record<PostgresConnectionField, string | null>>;
  /** The caller's check count, handed to each field so a repeat of the same error is read again. */
  attempt?: number;
}

/**
 * Host / port / database / username / password fields for a Postgres connection, shared by
 * the external-database setup step and the historical-data import form. The port field uses
 * `inputMode="numeric"` on a text input rather than `type="number"`, so it never gets the
 * browser's native spinner.
 */
export const PostgresConnectionFields: React.FC<PostgresConnectionFieldsProps> = ({
  values,
  labels,
  onFieldChange,
  portPlaceholder,
  inputClassName,
  disabled,
  readOnly,
  passwordReveal,
  errors,
  attempt
}) => {
  const handleChange =
    (field: PostgresConnectionField) => (event: ChangeEvent<HTMLInputElement>) => {
      onFieldChange(field, event.target.value);
    };

  return (
    <>
      <div className="grid grid-cols-1 sm:grid-cols-3 gap-3">
        <div className="sm:col-span-2">
          <FormField label={labels.host} error={errors?.host} attempt={attempt}>
            {(field) => (
              <input
                {...noAutofill}
                {...field}
                type="text"
                value={values.host}
                onChange={handleChange('host')}
                disabled={disabled}
                readOnly={readOnly}
                className={inputClassName}
              />
            )}
          </FormField>
        </div>
        <div>
          <FormField label={labels.port} error={errors?.port} attempt={attempt}>
            {(field) => (
              <input
                {...noAutofill}
                {...field}
                type="text"
                inputMode="numeric"
                value={values.port}
                onChange={handleChange('port')}
                placeholder={portPlaceholder}
                disabled={disabled}
                readOnly={readOnly}
                className={inputClassName}
              />
            )}
          </FormField>
        </div>
      </div>

      <FormField label={labels.database} error={errors?.database} attempt={attempt}>
        {(field) => (
          <input
            {...noAutofill}
            {...field}
            type="text"
            value={values.database}
            onChange={handleChange('database')}
            disabled={disabled}
            readOnly={readOnly}
            className={inputClassName}
          />
        )}
      </FormField>

      <FormField label={labels.username} error={errors?.username} attempt={attempt}>
        {(field) => (
          <input
            {...field}
            type="text"
            value={values.username}
            onChange={handleChange('username')}
            disabled={disabled}
            readOnly={readOnly}
            className={inputClassName}
          />
        )}
      </FormField>

      {passwordReveal ? (
        <PasswordField
          label={labels.password}
          value={values.password}
          onChange={handleChange('password')}
          error={errors?.password}
          attempt={attempt}
          disabled={disabled}
          readOnly={readOnly}
          inputClassName={inputClassName}
          showPasswordLabel={passwordReveal.showLabel}
          hidePasswordLabel={passwordReveal.hideLabel}
        />
      ) : (
        <FormField label={labels.password} error={errors?.password} attempt={attempt}>
          {(field) => (
            <input
              {...field}
              type="password"
              // A database password typed into a server's own setup form, not a sign-in this
              // browser should remember and offer back later.
              autoComplete="new-password"
              value={values.password}
              onChange={handleChange('password')}
              disabled={disabled}
              readOnly={readOnly}
              className={inputClassName}
            />
          )}
        </FormField>
      )}
    </>
  );
};
