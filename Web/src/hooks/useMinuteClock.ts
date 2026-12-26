import { useEffect, useState } from 'react';

/** The current time in milliseconds, read again every minute until the component is left. */
export function useMinuteClock(): number {
  const [now, setNow] = useState(Date.now);

  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 60_000);
    return () => clearInterval(timer);
  }, []);

  return now;
}
