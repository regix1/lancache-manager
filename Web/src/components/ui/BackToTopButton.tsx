// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useState, type RefObject } from 'react';
import { useTranslation } from 'react-i18next';
import { ChevronUp } from 'lucide-react';
import { Button } from '@components/ui/Button';
import './BackToTopButton.css';

interface BackToTopButtonProps {
  scrollContainerRef: RefObject<HTMLElement | null>;
  threshold?: number;
  className?: string;
}

export function BackToTopButton({
  scrollContainerRef,
  threshold = 300,
  className
}: BackToTopButtonProps): React.ReactElement {
  const { t } = useTranslation();
  const [visible, setVisible] = useState<boolean>(false);

  useEffect(() => {
    const el = scrollContainerRef.current;
    if (!el) return;
    const handler = (): void => setVisible(el.scrollTop > threshold);
    handler();
    el.addEventListener('scroll', handler, { passive: true });
    return () => {
      el.removeEventListener('scroll', handler);
    };
  }, [scrollContainerRef, threshold]);

  const handleClick = (): void => {
    scrollContainerRef.current?.scrollTo({ top: 0, behavior: 'smooth' });
  };

  const classes = ['back-to-top-button', 'focus-ring', visible ? 'is-visible' : '', className ?? '']
    .filter(Boolean)
    .join(' ');

  return (
    <Button
      type="button"
      variant="transparent"
      aria-label={t('ui.backToTop.label')}
      className={classes}
      onClick={handleClick}
      tabIndex={visible ? 0 : -1}
    >
      <ChevronUp size={18} aria-hidden="true" />
    </Button>
  );
}
