# Code signing policy

**Current state: the Windows programs are not signed yet.** We are applying to the SignPath Foundation. Until a release says that it is signed,
compare its files with `SHA256SUMS`. This page is the policy for signed releases:

> Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org)

## Roles

| Role | Who | What they do |
|---|---|---|
| Committers and reviewers | [ssan9876](https://github.com/ssan9876) | Change the source code. Review every change from anybody else, including automatic ones, before it is merged |
| Approvers | [ssan9876](https://github.com/ssan9876) | Decide for each release whether it may be signed |

Everybody with one of these roles uses multi-factor authentication for GitHub and for SignPath.

## What is signed

Only programs built from the source code in this repository, by the [release workflow](../.github/workflows/release.yml) on GitHub's own machines, from a version tag:

- `OpenSiteServerSetup.exe`, the site server for Windows
- `OpenSiteConsole.exe`, the console as a Windows program
- `opensite-agent.exe`, `opensite-dp.exe` and `OpenSiteSoftwareCenter.exe`, which the site server contains and hands out

Each has the product name **OpenSite** and the version of the release in its file details. The release workflow checks this.

Programs from other projects are never signed as ours. iPXE, its shim and wimboot are included exactly as their makers publish them; see [third-party software](THIRD-PARTY.md).

## Before a release is approved

1. The tests on GitHub passed for the commit of the tag.
2. All changes since the last release were reviewed, with special attention to `.github/`, `packaging/` and new dependencies.
3. The version and `CHANGELOG.md` are right, and the packages were tried.

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.
[Privacy](PRIVACY.md) says what is stored and which connections there are.

## Report a problem

If a signed file looks wrong or harmful, report it [privately](../SECURITY.md), and to SignPath at support@signpath.io.
