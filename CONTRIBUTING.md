# Contributing to LANCache Manager

Thanks for your interest in contributing. Bug reports, fixes, translations, and
features are all welcome.

## How to contribute

1. Open an issue first for anything non-trivial so we can agree on the approach.
2. Fork the repo and create a branch for your change.
3. Keep changes focused and include a clear description of what and why.
4. Make sure the project builds and lints before opening a pull request.

## License of contributions

This project is licensed under version 3 of the GNU Affero General Public
License only (AGPL-3.0-only, see [LICENSE](LICENSE) and
[NOTICE.md](NOTICE.md)). By submitting a contribution (a pull request, patch,
or any other change), you agree that:

- Your contribution is licensed to the project and its users under AGPL-3.0-only.
- You have the right to submit the work under that license.
- The maintainer may distribute your contribution as part of the project.

Start each new source file with this header and a blank line, in the comment
style of its language. A shebang stays on the first line, above the header.

```
LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
SPDX-License-Identifier: AGPL-3.0-only
See LICENSE and NOTICE.md in the repository root.
```

Database migrations, generated files, JSON, tests, `Web/scripts/` and
`docs-site/` need no header.

## Developer Certificate of Origin (DCO)

We use the [Developer Certificate of Origin](https://developercertificate.org/).
It is a simple statement that you wrote the contribution or otherwise have the
right to submit it under the project's license. To sign off, add a line to each
commit message:

```
Signed-off-by: Your Name <your.email@example.com>
```

You can do this automatically with `git commit -s`. The sign-off certifies that
you agree to the DCO for that contribution.
