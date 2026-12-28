// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useRef, useState } from 'react';
import { ApiError } from '@services/apiError';
import type { SaveResult } from '@/types';

interface RefusedSaveForm<TValues, TSaved, TCurrent, TFrom> {
  /** What the form shows now. The fields stay editable while a save runs. */
  values: TValues;
  send: (values: TValues, from: TCurrent | TFrom) => Promise<SaveResult<TSaved, TCurrent>>;
  /** Whether `current` holds the values a save of this form sent. */
  landed: (current: TCurrent, sent: TValues) => boolean;
  show: (current: TCurrent) => void;
  giveBack: (typed: TValues) => void;
}

/** `TFrom` is what a save starts from, when that can be something else than a stored version. */
export function useRefusedSave<TValues, TSaved, TCurrent, TFrom = TCurrent>(
  form: RefusedSaveForm<TValues, TSaved, TCurrent, TFrom>
) {
  const latest = useRef(form.values);
  latest.current = form.values;
  const sent = useRef<TValues[]>([]);
  const [refusal, setRefusal] = useState<{ typed: TValues; attempt: number } | null>(null);

  const save = async (from: TFrom): Promise<SaveResult<TSaved, TCurrent>> => {
    const values = form.values;
    sent.current.push(values);
    let answer: SaveResult<TSaved, TCurrent>;
    try {
      answer = await form.send(values, from);
      if (answer.status === 'stale') {
        const { current } = answer;
        if (sent.current.some((one) => form.landed(current, one))) {
          answer = await form.send(values, current);
        }
      }
    } catch (err: unknown) {
      // The server turned this form down, such as for a name in use, so it was not stored. A form
      // sent before it may still have been.
      if (err instanceof ApiError && err.status >= 400 && err.status < 500) {
        sent.current = sent.current.filter((one) => one !== values);
      }
      throw err;
    }
    // The server answered, so a later value equal to one of these forms is another person's change.
    sent.current = [];
    if (answer.status === 'stale') {
      const typed = latest.current;
      form.show(answer.current);
      setRefusal((last) => ({ typed, attempt: (last?.attempt ?? 0) + 1 }));
    } else {
      setRefusal(null);
    }
    return answer;
  };
  const putBack = () => {
    if (!refusal) return;
    form.giveBack(refusal.typed);
    setRefusal(null);
  };
  const startOver = () => {
    sent.current = [];
    setRefusal(null);
  };
  return { save, latest, refusal, putBack, startOver };
}
