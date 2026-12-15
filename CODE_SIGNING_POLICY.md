# Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

## What is signed

Only `CalloutsHelper.exe`, built by this repository's GitHub Actions workflow ([.github/workflows/release.yml](.github/workflows/release.yml)) from the tagged source in this repository. Nothing built on a personal machine is sent for signing.

## Team and roles

- **Committers and reviewers:** the members of this repository with write access.
- **Approvers:** the repository owner approves each signing request in SignPath before a release is signed.

Everyone with these roles uses multi-factor authentication for GitHub and SignPath.

## Releases

A release is made by pushing a tag `vX.Y.Z` that matches the version in `src/CalloutsHelper.csproj`. The workflow then:

1. builds the program;
2. sends it to SignPath for signing;
3. puts the signed program in a draft GitHub release.

The draft is published after a second, separate signature: callouts.io's update key signs a small description of the release (`CalloutsHelper.json`). Installed copies of the helper check that signature before installing an update (see the README).

## Privacy

This program does not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it. In detail:

- It talks to callouts.io pages only in the player's own browser, on the same PC (127.0.0.1), after the player allowed that browser.
- To look for updates, it asks GitHub for this repository's latest release. This can be turned off in its menu.

Nothing about the player or their files is sent anywhere by the program.
