# Matched Chat app-shell comparison

Design evidence for [#68 / PR #69](https://github.com/plasne/ai-studio/pull/69), run `994f1f04-6807-4b35-9b64-b90802ba4210`. No application source changes, live service access, production data, or deployment.

| Focused idle viewport | Header, CSS px | Transcript, CSS px | Composer, CSS px | Candidate Attach / Send, CSS px |
| --- | ---: | ---: | ---: | ---: |
| 390 × 430 | 57 → 55 | **257 → 309 (+52)** | **106 → 60 (−46)** | **44 × 44 / 67 × 46** |
| 1280 × 800 | 57 → 57 | 506 → 504 (−2) | 106 → 108 (+2) | 76.45 × 44 / 67 × 44 |

Baseline and candidate both keep focus in the empty **Message** input without page scrolling. Send is visible but natively disabled with an empty draft. With text, it is pointer-hit-tested and reachable by Tab; reverse Tab returns to **Attach images**, which opens the real file chooser by pointer and keyboard. The baseline file input itself was 42 px high inside its 44 px label; we measured the actual input. The wider desktop layout keeps the two-row composer; its extra 2 px makes the actual Attach input 44 px high.

| Evidence | Focused 390 × 430 | 1280 × 800 |
| --- | --- | --- |
| Matched idle Chat | [Baseline](evidence/390-baseline-focused-idle.png) · [Candidate](evidence/390-candidate-focused-idle.png) | [Baseline](evidence/1280-baseline-focused-idle.png) · [Candidate](evidence/1280-candidate-focused-idle.png) |
| Unread and keyboard return | [List](evidence/390-candidate-unread-list.png) · [Return](evidence/390-candidate-unread-return.png) | [List](evidence/1280-candidate-unread-list.png) · [Return](evidence/1280-candidate-unread-return.png) |
| Simultaneous arrivals | [Before](evidence/390-candidate-before-arrivals.png) · [After](evidence/390-candidate-after-arrivals.png) | [Before](evidence/1280-candidate-before-arrivals.png) · [After](evidence/1280-candidate-after-arrivals.png) |

The Chat and thread labels expose **Unread** without a new tab stop. Enter on **Trail guide** returns focus to the heading. **New since you last viewed** is a named separator immediately above the fixture’s first eligible unread entry (`entry-8`); both are visible on return. The real Chat polling and rendering code processes two new entries in one response while the reader is scrolled back. At both sizes the first visible entry, its exact viewport-relative offset, scrollTop (64 px), and Message focus are identical before and after; the named separator is not duplicated and the controls remain reachable. Later arrivals are below the fold, so the two arrival screenshots should look the same in the reading area. The existing **Jump to latest** action remains available inside Details in the preview.

## Reproduce

Baseline: exact #67 local release source `4fbc243def30fb755890c738ff2cdb243f265c4a` (offline integration checkout; intentionally not on GitHub). Use the existing offline Git checkout or obtain it from the authorized release owner. The [Engineering handoff is indexed under the Chat improvements initiative](https://github.com/plasne/ai-studio/issues/67). Do not reconstruct it from PR #42 or copy assets from the running portal. Candidate: the same index, styles, app and Chat modules, with [preview.css](preview.css) and [preview.js](preview.js) injected only into this replay, based on the design at `8cbc0bbf60b48e65467a5e86ee2a992e37e88039`. [Browser-served asset SHA-256 manifests and raw geometry](evidence/results.json) identify both variants, including the candidate’s modified index and injection modules. The production renderer and assets are otherwise byte-identical.

From the PR checkout root:

```sh
npm install --prefix .browser-tools --no-package-lock playwright@1.58.2
.browser-tools/node_modules/.bin/playwright install chromium
NODE_PATH="$PWD/.browser-tools/node_modules" node docs/chat/compact/shell/replay.cjs \
  /path/to/offline-67-git-checkout /tmp/compact-chat-shell
```

Chromium `145.0.7632.6` on macOS, 1× DPR and visual viewport scale, light mode, en-US, UTC, reduced motion; the same machine and browser context settings apply to both variants. [The replay](replay.cjs) fulfills only known static files and synthetic JSON on a browser-intercepted loopback origin. It binds **no listener**, rejects unknown routes and all mutations, and does not connect to port 4317. Both idle variants open the same synthetic direct conversation, same transcript and **Reply on completion** route, with no draft, images, reply work in flight, or errors. The unread fixture starts with two eligible rows, then the real poll renders two more.

The injected projection demonstrates unread presentation and reading position, not server-side eligibility or persistence. The [unchanged standalone replay](../evidence/results.json) covers per-viewer prototype acknowledgment/reload, no pre-join or routine worker entries, no notice or resurrection after personal deletion, verified agent-specific environment events, per-agent run attribution, and send/image/draft and reply recovery. Native IME, physical soft-keyboard resize, screen readers, authorization, real dispatch, server-enforced history and cross-device behavior remain implementation verification gates. The Product Owner reviews this design evidence before any implementation.
