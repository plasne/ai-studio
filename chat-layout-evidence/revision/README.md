# Chat layout revision for #34

Implementation head [421d8e893e5b66c7d259c1df59b323a0a5eca96a](https://github.com/plasne/ai-studio/commit/421d8e893e5b66c7d259c1df59b323a0a5eca96a). Compared with the [independent failure](https://github.com/plasne/ai-studio/issues/38#issuecomment-7686657521) at `e65bfa255b479a38cca4ea02e4b3a32a4d5c7589` and the [approved Chat design](https://github.com/plasne/ai-studio/blob/971a603ac83a7659f84efd6c14d512d6b7860c56/docs/chat/README.md). The served HTML, CSS and JavaScript matched the candidate files byte for byte.

| Check | Evidence |
| --- | --- |
| Incoming post while reading | Baseline moved from `scrollTop` 380 to 709 and changed the first visible post. The revision preserved the same post and its offset of −234 CSS px. Bottom-follow, transcript focus, draft focus and selection, and the open participant disclosure passed. [Baseline](baseline-results.txt) · [Revision](candidate-results.txt) |
| Send at actual 200% page zoom | Chromium reported zoom 2 and changed the viewport from 1280 × 813 to 640 × 406 CSS px. With six participants, the disclosure open, and an eleven-line draft, the field scrolled internally. Send was entirely in view and passed center and lower-edge hit tests while the draft still had focus. A direct pointer click submitted exactly one post. [Results](candidate-results.txt) · [Multiline screenshot](screenshots/actual-200-percent-multiline.png) · [History screenshot](screenshots/actual-200-percent-history.png) |
| Responsive and delivery regressions | 1280, 390, and 320 CSS px, both sides of the 824px available-width breakpoint, keyboard and pointer navigation, multiline behavior, Retry and confirmed send passed. [Results](responsive-results.txt) · [1280](screenshots/1280-detail.png) · [390](screenshots/390-detail.png) · [320](screenshots/320-empty-thread.png) |
| Build and integration | `dotnet build Studio/Studio.csproj` completed with zero warnings and errors. Chat and durable operations integration passed. `node --check public/app.js` and `git diff --check HEAD^ HEAD` passed. [Integration results](chat-integration.txt) |

## Reproduce

1. Check out the implementation SHA. Provision an isolated loopback PostgreSQL database and supply its connection string via `DATABASE_URL`. Follow the [local served-app setup](../README.md#reproduce), including the build. Start the local server on port 44320 without an access token.
2. In this evidence directory, run `npm install --no-save playwright@1.61.0` and `npx playwright install chromium`. Set `STUDIO_CHROMIUM` to Playwright's full Chrome for Testing executable for both scripts. The macOS ARM run used Chromium 156. The full executable supports the included test extension, which calls Chromium's `tabs.setZoom`. Set `STUDIO_ORIGIN` if the app uses another loopback port.
3. Run `node revision-check.cjs` and `node ../layout-check.cjs` (choose separate output directories via `STUDIO_SCREENSHOTS` if desired). Repeat the revision check at the old SHA to reproduce the two failures. The scripts create fixture companies and messages.
4. From the implementation checkout, run `dotnet run --project tests/AiStudio.Integration -- --chats-only` against the isolated test database.

Safari with VoiceOver, native IME, and physical-device software keyboards remain unverified. First-message integration is tracked on #21. The merged running-build check remains on #1.
