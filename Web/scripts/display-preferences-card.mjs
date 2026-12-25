import { customTheme, themePage } from './theme-page.mjs';
import { compileToUrl, moduleUrl } from './transpile-module.mjs';

/**
 * Management > Display Preferences: the card's file, the shipped pending store its switches hold a
 * click in, and each switch with the server row it starts from. Moved from
 * `test-display-switch-two-refused-saves-show-server-value.mjs`.
 */

export const DISPLAY = 'src/components/features/management/sections/DisplayPreferences.tsx';

const preferenceTypesUrl = await compileToUrl('../src/types/userPreferences.ts');
export const pendingStore = await import(
  await compileToUrl('../src/utils/pendingPreferences.ts', {
    '../types/userPreferences.ts': preferenceTypesUrl
  })
);

// The broadcast listener sends these events; each needs its own name, or one of them reaches the
// reset listener. Moved from `test-display-switch-refused-save-keeps-other-session-value.mjs`.
export const DISPLAY_EVENTS = moduleUrl(
  `export const APP_EVENTS = {
    SHOW_TOAST: 'show-toast',
    PREFERENCE_CHANGED: 'preference-changed',
    PREFERENCES_RESET: 'preferences-reset',
    THEME_CHANGE: 'themechange',
    THEME_PREVIEW_CHANGE: 'themepreviewchange',
    TOOLTIPS_CHANGE: 'tooltipschange',
    NOTIFICATION_VISIBILITY_CHANGE: 'notificationvisibilitychange',
    STICKY_NOTIFICATIONS_CHANGE: 'stickynotificationschange'
  };
  export const PREVIEW_THEME_ID = 'theme-draft-preview';`
);

/** The row the server holds: every switch at its default. */
export const SERVER_ROW = {
  sharpCorners: false,
  disableTooltips: false,
  disableStickyNotifications: false,
  picsAlwaysVisible: false,
  showDatasourceLabels: true,
  selectedTheme: null
};

/** Each switch: its label key, the stored key, and the theme service getter that holds it, if any. */
export const SWITCHES = [
  {
    label: 'management.sections.displayPreferences.sharpCorners',
    key: 'sharpCorners',
    held: (service) => service.getSharpCornersSync()
  },
  {
    label: 'activeSessions.preferencesModal.tooltips',
    key: 'disableTooltips',
    held: (service) => service.getDisableTooltipsSync()
  },
  {
    label: 'activeSessions.preferencesModal.stickyNotifications.title',
    key: 'disableStickyNotifications',
    held: (service) => service.getDisableStickyNotificationsSync()
  },
  {
    label: 'management.sections.displayPreferences.keepNotificationsVisible',
    key: 'picsAlwaysVisible',
    held: (service) => service.getPicsAlwaysVisibleSync()
  },
  {
    label: 'management.sections.displayPreferences.showDatasourceLabels',
    key: 'showDatasourceLabels',
    held: null
  }
];

/** The theme page on the preferences service at `preferencesUrl`, with `SERVER_ROW` stored. */
export const storedThemePage = async (preferencesUrl) => {
  const page = await themePage({
    '@utils/constants': DISPLAY_EVENTS,
    './preferences.service': preferencesUrl
  });
  globalThis.window = new EventTarget();
  globalThis.document = { documentElement: { setAttribute: () => undefined } };
  page.themeService.initializePreferences(SERVER_ROW);
  page.themeService.currentTheme = customTheme('dark-default');
  return page;
};
