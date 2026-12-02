import type {
  PersistentPrefillServiceId,
  PersistentPrefillServiceKey
} from './persistentPrefillTypes';

export const PERSISTENT_PREFILL_SERVICES = [
  {
    key: 'steam',
    service: 'Steam',
    labelKey: 'prefill.persistent.services.steam'
  },
  {
    key: 'epic',
    service: 'Epic',
    labelKey: 'prefill.persistent.services.epic'
  },
  {
    key: 'xbox',
    service: 'Xbox',
    labelKey: 'prefill.persistent.services.xbox'
  },
  {
    key: 'battleNet',
    service: 'BattleNet',
    labelKey: 'prefill.persistent.services.battleNet'
  },
  {
    key: 'riot',
    service: 'Riot',
    labelKey: 'prefill.persistent.services.riot'
  }
] as const satisfies readonly {
  key: PersistentPrefillServiceKey;
  service: PersistentPrefillServiceId;
  labelKey: string;
}[];

export const PERSISTENT_PREFILL_VALIDITY_BOUNDS = {
  min: 1,
  max: 365
} as const;
