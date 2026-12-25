# Contributing to NetToolkits

Thanks for your interest in NetToolkits. This guide covers how to build the
project, how to check a change, what belongs in the repository, and the
conventions a pull request is expected to follow.

## Reporting problems

- **Bugs and feature requests**: open an issue. For bugs, include the output of
  "复制诊断信息" (copy diagnostics) on the About page. It contains the version,
  mode, platform and DPI, but no user name or IP address.
- **Security vulnerabilities**: do not open a public issue. Follow
  [SECURITY.md](SECURITY.md).

## Language

Write new documentation, issues, pull requests, release notes and commit
messages in English. Existing Chinese documents can stay as they are until
someone translates them; keep each document in one language. The application's
user interface is in Chinese.

## Getting started

You need:

1. Windows 10 1809 or later, or Windows 11 (x64)
2. The .NET 11 SDK, in the version band set by [global.json](../global.json)

Build the application, or build every release package:

```powershell
dotnet build src/NetToolkits/NetToolkits.csproj
powershell -ExecutionPolicy Bypass -File build.ps1
```

`build.ps1` writes the installer, the portable package, `install.ps1` and
`SHA256SUMS.txt` to `artifacts/`.

On Linux or macOS you can check that the application compiles, but you cannot
run it or build the packages:

```sh
dotnet build src/NetToolkits/NetToolkits.csproj -p:EnableWindowsTargeting=true
```

Start with [ARCHITECTURE.md](ARCHITECTURE.md) before changing anything
structural.

## Before you open a pull request

1. Run `build.ps1`.
2. Start `artifacts/publish/NetToolkits.exe` and go through every page your
   change affects, in both the light and the dark theme.
3. If you changed the installer, test a first install, an update over an
   existing version, and an uninstall.

There is no automated test suite yet. CI runs `build.ps1` on every pull request
and attaches the packages to the workflow run, so reviewers can try them. A
green build only shows that the project compiles and packages.

If you could not check something, for example because you have no Windows
machine, say so in the pull request.

## Version numbers

The version lives in `Directory.Build.props`, and
[VERSIONING.md](VERSIONING.md) defines the rules:

| Change | Update |
| --- | --- |
| New module | `NetToolkitsMajor` + 1, reset the other two to 0 |
| New capability in a module | `NetToolkitsMinor` + 1, reset `NetToolkitsPatch` to 0 |
| Fix or polish | `NetToolkitsPatch` + 1 |

Changes that do not affect the shipped application, such as documentation or
CI, do not need a new version.

## Code conventions

- The application uses WPF on .NET 11 with nullable reference types enabled.
  Do not add third-party UI libraries; charts are drawn by the project's own
  controls.
- Use theme resources (`{DynamicResource XxxBrush}`) for colours. Hard-coded
  colours break one of the two themes.
- Network features must be **off by default, explicitly confirmed, reversible,
  and must never upload private data**.
- If a change adds or alters a network request or stored data, update
  [PRIVACY.md](PRIVACY.md) in the same pull request.
- Code comments explain the code itself. Do not point them at documents that
  only exist outside the repository.

## What belongs in the repository

- **Documentation**: `docs/` holds documentation that stays true of the current
  code, plus the release notes. Keep plans, task lists and investigation notes
  out; put the reasoning a reviewer needs in the pull request description.
- **Scripts**: only reusable tooling that anyone can run. Scripts written for
  one investigation stay local.
- **Private data**: never commit captures, certificates, tokens, databases or
  logs, and check screenshots for personal information.
- **Build output**: never commit anything under `artifacts/`, `bin/` or `obj/`.

## Commits and pull requests

- Branch from `main`, for example `feat/noder-icmp` or `fix/alert-cooldown`.
- Keep a pull request to one topic, and link the issue it addresses.
- Use `type(scope): summary` for commit messages, for example
  `feat(netcapture): support HAR export`. Say what changed and why.
- In the pull request, describe the scope, how you tested it and the privacy
  impact. For a change that makes network requests, state who receives them and
  what they contain.
- Commit with an email address you are happy to publish. GitHub's
  `ID+username@users.noreply.github.com` address works well.

## Data contributions

The risk library and the NetNoder site list are maintained in
[NetToolkits-data](https://github.com/Zymjason/NetToolkits-data). Changes there
are reviewed by the project owner.

- **Risk rules**: edit `rules` in `risk-library.json`. Explain the evidence,
  such as process name patterns, official documentation or reproducible traffic
  patterns. Use a `score` of 70 or more only for high-risk entries.
- **Sites**: edit `entries` in `sourcenode-whitelist.json`. A site must be
  public, have a stable probe path and not be a personal or internal system.

Never include IP addresses, DNS answers, certificates, file paths, user names,
host names, file hashes or captured content. Do not use this project to monitor
devices you are not authorised to inspect.

## Releasing

This section is for maintainers.

1. In a pull request, update the version in `Directory.Build.props` and the
   README, and add `docs/RELEASE_NOTES_v<version>.md`. Merge it into `main`.
2. Tag the merged commit and push the tag:

   ```sh
   git tag -a v0.1.6-beta -m "NetToolkits 0.1.6-beta"
   git push origin v0.1.6-beta
   ```

3. The release workflow checks the tag, builds the packages, signs a build
   provenance attestation and creates a **draft** release. Versions with
   `-beta` are marked as pre-releases.
4. Download the installer from the draft and test a first install and an
   update. Then publish the draft on GitHub.

Anyone can check that a downloaded file was built by this repository:

```sh
gh attestation verify NetToolkits-Setup-0.1.6-beta.exe --repo Zymjason/NetToolkits
```

## License of contributions

NetToolkits is licensed under the [GNU General Public License v3.0](../LICENSE).
By submitting a contribution, you agree that it is licensed under the same
license. You keep the copyright on what you write.

Only submit work you wrote yourself or have the right to submit. If a change
includes code from another project, say so in the pull request and keep that
code's original copyright and license notices.
