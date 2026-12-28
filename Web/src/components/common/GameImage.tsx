// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useMemo, useEffect, useCallback } from 'react';
import { useAvailableGameImages } from '@hooks/useAvailableGameImages';

const API_BASE = import.meta.env.VITE_API_URL || '/api';

interface GameImageProps {
  steamAppId?: string | number;
  alt: string;
  className?: string;
  loading?: 'lazy' | 'eager';
  onError: (imageKey: string) => void;
  sizes?: string;
  epicAppId?: string;
  /** Canonical service ("blizzard" | "riot" | "xbox") for games keyed by a game key. */
  bannerService?: string;
  /** The game key (product code, patchline or Store product id), paired with bannerService. */
  bannerKey?: string;
}

/**
 * Game image: always loads from /api/game-images proxy.
 */
export const GameImage: React.FC<GameImageProps> = ({
  steamAppId,
  alt,
  className,
  loading = 'lazy',
  onError,
  sizes,
  epicAppId,
  bannerService,
  bannerKey
}) => {
  const appId = steamAppId != null ? String(steamAppId) : '';
  const isKeyed = Boolean(bannerService && bannerKey);
  const imageKey = isKeyed
    ? `${bannerService}-${bannerKey}`
    : epicAppId
      ? `epic-${epicAppId}`
      : appId;
  const [failed, setFailed] = useState(false);

  // The same id the row already looked up to decide whether to render this banner at all, which is
  // what /available reports a version for. The version is therefore known at first paint, so the
  // element is never given one URL and then handed another. It is looked up in the set of the
  // service whose route draws the banner, in the same branch order as `src` below.
  const availableKey = (isKeyed ? bannerKey : epicAppId) ?? appId;
  const version = useAvailableGameImages().versionOf(
    bannerService ?? (epicAppId ? 'epicgames' : 'steam'),
    availableKey
  );

  useEffect(() => {
    setFailed(false);
  }, [imageKey, version]);

  // The version is part of the path, so replaced artwork is a different resource the browser has to
  // go and get, while an unchanged banner keeps the URL it already has cached. A caching proxy sits
  // between this and the server on a LAN box by definition, and a path segment is opaque to one
  // where a query string is what such a layer refuses or normalizes away.
  const src = useMemo(() => {
    if (isKeyed)
      return `${API_BASE}/game-images/key/${bannerService}/${bannerKey}/header/${version}`;
    if (epicAppId) return `${API_BASE}/game-images/epic/${epicAppId}/header/${version}`;
    if (appId) return `${API_BASE}/game-images/${appId}/header/${version}`;
    return null;
  }, [isKeyed, bannerService, bannerKey, epicAppId, appId, version]);

  useEffect(() => {
    if (failed || !src) {
      onError(imageKey);
    }
  }, [failed, src, imageKey, onError]);

  // The url whose bytes have landed, so replaced artwork reveals again on its own load while the
  // url it replaced cannot leave the new one marked as shown. Keyed on the url rather than reset
  // from an effect: an effect runs after the ref below has already marked a cached banner, and
  // would wipe that mark for one frame.
  const [loadedSrc, setLoadedSrc] = useState<string | null>(null);

  // A banner the browser already holds can be complete the moment the element gets its url, so it
  // is asked on mount rather than made to wait for a load event it may have already fired.
  const markIfComplete = useCallback((img: HTMLImageElement | null): void => {
    if (img?.complete && img.naturalWidth > 0) {
      setLoadedSrc(img.getAttribute('src'));
    }
  }, []);

  if (failed || !src) return null;

  const isLoaded = loadedSrc === src;

  return (
    <img
      ref={markIfComplete}
      src={src}
      sizes={sizes}
      alt={alt}
      className={`game-image${isLoaded ? ' is-loaded' : ''}${className ? ` ${className}` : ''}`}
      loading={loading}
      onLoad={() => setLoadedSrc(src)}
      onError={() => setFailed(true)}
    />
  );
};
