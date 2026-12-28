// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useState, useEffect, useContext } from 'react';
import { ImageCacheContext } from '@components/common/ImageCacheContext';
import ApiService from '@services/api.service';

/**
 * How long a loaded id set is treated as current for a component that mounts at the cache buster it
 * was loaded at. A new cache buster is a change already known to have happened, so it takes the
 * forced path and never waits on this window.
 */
const STALE_AFTER_MS = 30_000;

/**
 * The ids every row checks with `.has()` before it renders a banner, grouped by service, carrying
 * the version each image's bytes were stored at. A banner's URL is built from its own version, so
 * replacing one game's artwork changes one URL and leaves every other banner in the browser's cache.
 */
class AvailableGameImages {
  /** How many ids the set holds across every service; 0 after a failed or empty load. */
  readonly size: number;
  /** Keyed by service as sent, then by lower-cased id. See the case note on `has`. */
  private readonly versions: Record<string, Record<string, number>>;

  constructor(versions: Record<string, Record<string, number>>) {
    this.versions = {};
    let size = 0;
    for (const [service, ids] of Object.entries(versions)) {
      const own: Record<string, number> = {};
      for (const [id, version] of Object.entries(ids)) {
        own[id.toLowerCase()] = version;
      }
      this.versions[service] = own;
      size += Object.keys(own).length;
    }
    this.size = size;
  }

  /**
   * Matched without regard to case within one service. An Epic id keeps whatever case Epic gave it,
   * so a download row asks for "Fortnite" while the same game can be advertised as "fortnite", and a
   * case-sensitive check answered no and hid a banner whose bytes the server was serving perfectly
   * well. Within one service ids never differ by case alone: Steam's are digits, Epic's never differ
   * by case alone, Blizzard product codes and Riot patchlines are lower case, and Xbox product ids
   * are Store ids. The same id in two services is two entries, so one service's id never answers
   * for another's.
   */
  has(service: string, id: string): boolean {
    return this.versions[service]?.[id.toLowerCase()] !== undefined;
  }

  /**
   * 0 for an id the server no longer offers, which happens for the render between the cache being
   * cleared and the next response landing. No image is ever stored at second 0, so the URL it builds
   * is answered with the current bytes and is never kept.
   */
  versionOf(service: string, id: string): number {
    return this.versions[service]?.[id.toLowerCase()] ?? 0;
  }

  /** True when both hold the same services, the same ids in each, and the same versions. */
  sameAs(other: AvailableGameImages): boolean {
    const services = Object.keys(this.versions);
    if (services.length !== Object.keys(other.versions).length) {
      return false;
    }
    return services.every((service: string): boolean => {
      const own = this.versions[service];
      const theirs = other.versions[service];
      if (theirs === undefined) {
        return false;
      }
      const ids = Object.keys(own);
      return (
        ids.length === Object.keys(theirs).length &&
        ids.every((id: string): boolean => theirs[id] === own[id])
      );
    });
  }
}

let available = new AvailableGameImages({});
let lastCacheBuster = -1;
let loadedAt = 0;
let fetchPromise: Promise<void> | null = null;

/**
 * Drops the shared id set and its freshness stamp so the next mount always fetches.
 * @public exercised by the guard script, which cannot be seen from the bundle's entry points.
 */
export function resetAvailableGameImages(): void {
  available = new AvailableGameImages({});
  lastCacheBuster = -1;
  loadedAt = 0;
  fetchPromise = null;
}

function fetchAvailableIds(cacheBuster: number): Promise<void> {
  const forced = lastCacheBuster !== cacheBuster;
  // Joined before the freshness check: while a request is out, the loaded set is the one it
  // replaces, so a component mounting then would keep the older set until its next mount.
  if (fetchPromise && !forced) {
    return fetchPromise;
  }
  if (!forced && available.size > 0 && Date.now() - loadedAt < STALE_AFTER_MS) {
    return Promise.resolve();
  }
  const previousCacheBuster = lastCacheBuster;
  lastCacheBuster = cacheBuster;
  const issuedFor = cacheBuster;
  fetchPromise = ApiService.getAvailableGameImages()
    .then((versions: Record<string, Record<string, number>>) => {
      // Two bumps can land inside one round trip, because a depot mapping triggers a fetch pass
      // that can arrive alongside the scheduled one. If this response is no longer the newest one
      // asked for, it is already out of date: publishing it would put the older set back and stamp
      // it fresh, and clearing the slot would drop the newer request still in flight.
      if (lastCacheBuster !== issuedFor) {
        return;
      }
      available = new AvailableGameImages(versions);
      loadedAt = Date.now();
      fetchPromise = null;
    })
    .catch((err: unknown) => {
      // Module-scope helper (no hook context available) - background image-availability check,
      // only affects whether game icons show a fallback. Log for debugging and keep whatever set
      // was last loaded rather than wiping mounted banners or crashing the consuming component.
      console.error('Failed to load available game images, keeping last loaded set:', err);
      if (lastCacheBuster === issuedFor) {
        // Nothing was loaded at this cache buster, so the next mount at it must read again.
        lastCacheBuster = previousCacheBuster;
        fetchPromise = null;
      }
    });
  return fetchPromise;
}

export function useAvailableGameImages(): AvailableGameImages {
  const cacheBuster = useContext(ImageCacheContext);
  const [images, setImages] = useState<AvailableGameImages>(available);

  useEffect(() => {
    fetchAvailableIds(cacheBuster).then(() => {
      setImages((prev: AvailableGameImages): AvailableGameImages => {
        // A refetch that found the same artwork must not publish a new object, or every row on the
        // page re-renders each time the set goes stale. A moved version counts as different, or a
        // replaced banner would keep the URL it was already showing.
        return prev.sameAs(available) ? prev : available;
      });
    });
  }, [cacheBuster]);

  return images;
}
