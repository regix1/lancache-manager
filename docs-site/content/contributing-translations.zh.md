# 贡献翻译 { #contributing-translations }

本页说明如何为 LANCache Manager 添加新语言或改进现有翻译。适用于能够编辑 JSON 文件并在 GitHub 上提交 Pull Request 的贡献者。UI 的文字都来自 `Web/src/i18n/locales/` 中的语言文件。

### 如何贡献

1. 在 GitHub 上 Fork 这个仓库。
2. 打开 `Web/src/i18n/locales/`。
3. 把 `en.json` 复制一份，以你的语言命名，例如 `de.json`、`fr.json`、`es.json` 或 `pt-BR.json`。如果是改进现有语言，请直接编辑对应文件，并跳过第 5 步。
4. 翻译其中的值，键保持不变。
5. 注册这门语言。缺少这一步，应用不会读取你的文件。
    - 在 `Web/src/i18n/index.ts` 中导入你的文件，并把它加入 `resources` 和 `supportedLngs`。
    - 在 `Web/src/components/common/LanguageSelector.tsx` 中，把它的标签加入 `LANGUAGE_LABELS`。
6. 在本地运行应用（见[从源码构建](building-from-source.md)）并选择你的语言。它会出现在语言选择器中，译文会显示在整个 UI 中。
7. 使用 `git commit -s` 提交，它会添加[贡献条款](https://github.com/regix1/lancache-manager/blob/main/CONTRIBUTING.md)要求的签署行。
8. 提交 Pull Request。

### 文件结构

```
Web/src/i18n/locales/
├── en.json          ← 英语（参考）
├── de.json          ← 德语（你的贡献）
├── fr.json          ← 法语（你的贡献）
└── ...
```

### 指南

- **不要更改 JSON 键。** 只翻译字符串值。
- **保留占位符。** `{{variable}}` 保持原样，例如 `{{name}}`。
- **保留格式。** `<strong>` 这类 HTML 标签保持不变。

### 翻译示例

```json
// 简化示意，真实的键在 en.json 中
{
  "dashboard": {
    "cards": {
      "bandwidthSaved": "Bandwidth Saved",
      "driveCapacityValue": "Drive: {{size}}"
    }
  }
}

// 你的翻译（de.json）
{
  "dashboard": {
    "cards": {
      "bandwidthSaved": "Eingesparte Bandbreite",
      "driveCapacityValue": "Laufwerk: {{size}}"
    }
  }
}
```
