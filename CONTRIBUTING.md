# Contributing to PurrNet

## Setup

1. Fork the repo and clone **your fork**.
2. Branch off `dev`. PRs always target `dev`.
3. Open the cloned folder in Unity (it's a Unity project, use the version in `ProjectSettings/ProjectVersion.txt`). The package itself is `Assets/PurrNet`, everything else is tests and samples.

To try your changes in your own game instead, remove any existing PurrNet copy there and point its `Packages/manifest.json` at your clone:

```json
"dev.purrnet.purrnet": "file:C:/path/to/PurrNet/Assets/PurrNet"
```

IDE showing errors Unity doesn't? **Preferences > External Tools**, tick **Registry packages** and **Git packages**, then **Regenerate project files**.

## Commit messages

Releases are automatic: every `fix:` or `feat:` that lands on `dev` publishes a beta, and the commit subject goes straight into the public changelog. Use [Conventional Commits](https://www.conventionalcommits.org/) and write the subject for users:

| Type | Releases |
| --- | --- |
| `fix:` / `perf:` | patch |
| `feat:` | minor |
| `refactor:`, `docs:`, `test:`, `chore:`, `ci:` | nothing |

```
fix: kicked clients can no longer re-authenticate before their connection closes
```

- `refactor:` doesn't release. If users can notice the change, it's a `fix:` or `feat:`.
- Don't use `BREAKING CHANGE` (major bump) without asking first.
- Your PR title should follow the same format.
- Don't touch `CHANGELOG.md` or package versions, CI does that.

## Testing

Tests don't run automatically on PRs, so please run them locally:

- **Unit tests:** Test Runner (**Window > General > Test Runner**). Most runtime tests are in `BitPacker.Tests` under **PlayMode**.
- **Network tests:** open `Assets/PlayModeTests/Bootstrap.unity` and press Play, with Multiplayer Play Mode clones joining as clients. Try both host and server.

## Before opening a PR

- Keep it to one fix or feature.
- New code must still compile on Unity 2022.3 (guard newer APIs with `#if UNITY_6000_0_OR_NEWER`).
- Only commit `.meta` files for files you added, not ones Unity rewrote.
- Say what you tested in the PR description.

Questions? Ask on [Discord](https://discord.gg/HnNKdkq9ta).
