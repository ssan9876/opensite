# Contributing

Bug reports, test results from real hardware and pull requests are welcome.

**Reports of what worked are as useful as bugs.** Many computer models, network cards and firmware versions have never been tried. Use the hardware report form.

## Pull requests

1. For anything larger than a fix, open an issue first, so that we agree on the direction.
2. Build and test as described in [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md).
3. Add a test that fails without your change. If only a lab can test it, say in the pull request what you tried and on what.
4. A maintainer reviews every pull request before it is merged; see the [roles](docs/CODE-SIGNING.md#roles).
5. Update the guide in `docs/` if something changes for administrators.

## Rules of this code

- Warnings are errors.
- Every console function declares the permission it needs, and what it means for administrators who are limited to collections. Without that it is refused.
- Whatever arrives from a computer, a file or the network is checked before use. File names go through `Manifest.PathProblem`.
- Changes are written to the audit log. Secrets never are.
- Anything that erases disks or runs on many computers needs a safeguard, not only a warning.
- Messages say what is wrong and what to do about it, in plain words.
- No Microsoft code, icons, images or files. New libraries need a licence that allows redistribution; list them in `docs/THIRD-PARTY.md`.

Contributions are accepted under the [Apache-2.0 licence](LICENSE) of the project.

Security problems do not belong in issues. See [SECURITY.md](SECURITY.md).
