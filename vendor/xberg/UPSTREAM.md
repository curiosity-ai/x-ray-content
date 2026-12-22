# Upstream reference tree

Everything in this directory is a verbatim copy of
[**xberg-io/xberg**](https://github.com/xberg-io/xberg), the project this repository was
forked from. `X-Ray.Content` under `../../dotnet/` is a native C# port of its extraction engine;
this tree is kept so that port can be re-derived against the Rust it came from.

**Nothing here is built, published, or edited.** It is not part of the `X-Ray.Content`
package. Keeping it byte-identical to upstream is what makes the next sync mechanical; see
[`.claude/skills/sync-upstream-reference`](../../.claude/skills/sync-upstream-reference/SKILL.md).

## Sync state

| | |
|---|---|
| Upstream | `https://github.com/xberg-io/xberg` |
| Upstream commit | `97c2defb2dfe4473d736533a192a5d0829d17261` (2026-12-21, version 2.0.0) |
| Previous sync | `5717407b` (2026-09-08) |
| Route | Snapshot. The 7,597 commits between the two include merges, which a patch series drops |
| Licence | MIT, `LICENSE` unchanged since the previous sync |

**This table is the record.** Update it in the same commit as the sync, or the next one cannot tell where
to start.

## Known local deltas

- **`UPSTREAM.md`**: this file.
- **`test_documents`**: upstream's submodule entry is left out. The corpus is this repository's own submodule at
  the root, and an entry here with no mapping in the root `.gitmodules` breaks `git submodule update`.
- Nothing else. If you must edit a file here, record it in this list.

`git diff --stat <upstream commit>: HEAD:vendor/xberg` must list exactly those two paths.
