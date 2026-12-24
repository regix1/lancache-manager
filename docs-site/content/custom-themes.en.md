# Custom Themes { #custom-themes }

This page shows how to add your own color theme to LANCache Manager. It is for users who are signed in with an account, because guests cannot change themes.

All theme tools are at **Management → Theme**:

| Tool | Use it to |
|---|---|
| **Create new theme** | Build a theme from scratch with a live preview of every color group |
| **Community Themes** | Browse and import ready-made themes |
| **Upload Custom Theme** | Import a theme from a TOML file |
| **Export**, in a theme's menu | Save a theme as a TOML file |

## Add a theme from a file

1. Create a file named after the theme's `id`, for example `my-theme.toml`:

    ```toml
    [meta]
    name = "My Theme"
    id = "my-theme"

    [colors]
    primaryColor = "#3b82f6"
    bgPrimary = "#111827"
    bgSecondary = "#1f2937"
    textPrimary = "#ffffff"
    ```

2. Open **Management → Theme → Theme Management** and drop the file under **Upload Custom Theme**, or click **Browse Files**.
3. In **Installed Themes**, open the menu on the new theme and choose **Apply Theme**.

The app changes to the new colors at once.

## File requirements

- `meta.name`, `meta.id`, and the four colors above are required. A theme that is missing any of them is rejected when it loads.
- The file name becomes the theme's ID, cut to 50 characters. Use lowercase letters, numbers, hyphens, and underscores, and give `meta.id` the same value.
- An uploaded file must end in `.toml` and be smaller than 1 MB.
- `isDark`, `version`, and `author` are optional and go under `[meta]`.
- Creating a new theme (or saving a copy of a community theme) with the name of an existing theme is refused. Edit or delete that theme, or choose another name. Uploading a TOML file with an existing ID replaces that theme.

Theme files are stored in `/data/themes/`. You can also copy a file there and choose **Refresh themes** from the **Actions** menu.
