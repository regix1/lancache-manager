import React from 'react';
import { useTranslation } from 'react-i18next';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';

interface ChangedElsewhereAlertProps {
  onPutBack: () => void;
}

export const ChangedElsewhereAlert: React.FC<ChangedElsewhereAlertProps> = ({ onPutBack }) => {
  const { t } = useTranslation();

  return (
    <Alert
      color="error"
      title={t('common.changedElsewhere.title')}
      className="w-full"
      action={
        <Button
          type="button"
          variant="filled"
          color="secondary"
          size="sm"
          className="pointer-target-44"
          onClick={onPutBack}
        >
          {t('common.changedElsewhere.putBack')}
        </Button>
      }
    >
      <p className="text-sm">{t('common.changedElsewhere.message')}</p>
    </Alert>
  );
};
