import React from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@components/ui/Button';

interface SaveBarProps {
  dirty: boolean;
  saving: boolean;
  /** The caller's own error Alert for the last save, or null. */
  failure: React.ReactNode | null;
  label: string;
  onSave: () => void;
}

/** The footer of a form whose settings save together: the last failure, "Unsaved changes" and Save. */
const SaveBar: React.FC<SaveBarProps> = ({ dirty, saving, failure, label, onSave }) => {
  const { t } = useTranslation();
  return (
    <div className="save-bar">
      {failure}
      <div className="save-bar__row">
        {dirty && (
          <span className="text-sm text-themed-secondary">{t('user.panes.unsavedChanges')}</span>
        )}
        <Button
          variant="filled"
          color="primary"
          className="pane-btn"
          loading={saving}
          disabled={!dirty}
          onClick={onSave}
        >
          {label}
        </Button>
      </div>
    </div>
  );
};

export default SaveBar;
