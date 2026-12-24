# Contributing Translations { #contributing-translations }

This page shows how to add a language to LANCache Manager or improve an existing one. It is for contributors who can edit JSON files and open a pull request on GitHub. The UI reads its text from the locale files in `Web/src/i18n/locales/`.

### How to contribute

1. Fork the repository on GitHub.
2. Open `Web/src/i18n/locales/`.
3. Copy `en.json` to a file named for your language, for example `de.json`, `fr.json`, `es.json`, or `pt-BR.json`. To improve an existing language, edit its file and skip step 5.
4. Translate the values. Leave the keys unchanged.
5. Register the language. Without this step the app never reads your file.
    - In `Web/src/i18n/index.ts`, import your file and add it to `resources` and `supportedLngs`.
    - In `Web/src/components/common/LanguageSelector.tsx`, add its label to `LANGUAGE_LABELS`.
6. Run the app locally (see [Building from Source](building-from-source.md)) and select your language. It appears in the language selector, and the translated text shows across the UI.
7. Commit with `git commit -s`, which adds the sign-off line that the [contribution terms](https://github.com/regix1/lancache-manager/blob/main/CONTRIBUTING.md) ask for.
8. Submit a pull request.

### File layout

```
Web/src/i18n/locales/
├── en.json          ← English (reference)
├── de.json          ← German (your contribution)
├── fr.json          ← French (your contribution)
└── ...
```

### Guidelines

- **Do not change JSON keys.** Translate only the string values.
- **Preserve placeholders.** Keep `{{variable}}` intact, for example `{{name}}`.
- **Preserve formatting.** Leave HTML tags such as `<strong>` unchanged.

### Example

```json
// simplified illustration - the real keys live in en.json
{
  "dashboard": {
    "cards": {
      "bandwidthSaved": "Bandwidth Saved",
      "driveCapacityValue": "Drive: {{size}}"
    }
  }
}

// your translation (de.json)
{
  "dashboard": {
    "cards": {
      "bandwidthSaved": "Eingesparte Bandbreite",
      "driveCapacityValue": "Laufwerk: {{size}}"
    }
  }
}
```
