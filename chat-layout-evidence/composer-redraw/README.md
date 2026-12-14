# Focused Chat composer redraw

Engineering verification of [PR #34](https://github.com/plasne/ai-studio/pull/34) at commit `006437f84782608fbd687a81e69acdcb86645fef` against baseline `421d8e893e5b66c7d259c1df59b323a0a5eca96a`. Chromium 156 on macOS used the running .NET app and an isolated loopback PostgreSQL 17 instance. The served HTML, CSS and JavaScript matched the candidate checkout byte for byte.

| Check | Result |
| --- | --- |
| Focused composer across incoming-post redraw | The browser filled a 30-line draft, set a backward selection, scrolled with the mouse wheel, posted from another participant, then waited for the new post and for the original textarea to detach. Baseline scroll fell from 408 to 0 CSS px. Candidate preserved 408 CSS px, the whole draft, focus, and the backward selection at offsets 173–186. [Baseline](baseline-results.txt) · [Candidate](candidate-results.txt) · [Before](screenshots/multiline-before-poll.png) · [After](screenshots/multiline-after-poll.png) |
| Exact compact layout transition | At 823 CSS px of available Chat width, only detail and its Back control were visible with a thread open. At 824 CSS px, history and detail were visible together and Back was hidden. The fixture set the query container's content-box width in the running app to hit both integers despite fractional workspace padding. [Results](responsive-results.txt) · [823](screenshots/823-single-pane.png) · [824](screenshots/824-two-pane.png) · [Approved design](https://github.com/plasne/ai-studio/blob/971a603ac83a7659f84efd6c14d512d6b7860c56/docs/chat/flows.html#L34) |
| Incoming posts while reading and following | At 100% zoom the same visible post stayed at −234 CSS px. At actual 200% Chromium page zoom it stayed at −242 CSS px. Both positions followed subsequent incoming messages when already at bottom, with zero remaining distance. [Measurements](candidate-results.txt) |
| Send at actual 200% Chromium zoom | Chrome's extension reported zoom factor 2 and a 640 × 406 CSS px viewport. With the participant disclosure open and an 11-line draft focused, Send had a bottom edge of 380.5 CSS px. The center and lower edge hit Send before focus. A direct pointer click created exactly one post. [Measurements](candidate-results.txt) · [Screenshot](screenshots/actual-200-percent-multiline.png) |
| Existing Chat layout and build | The responsive checks passed at 1280, 390 and 320 CSS px, including focus return, multiline cap, confirmed rejection and guest Retry. The .NET build passed with zero warnings and errors, the Chat integration suite passed, and JavaScript syntax and Git diff checks passed. [Responsive results](responsive-results.txt) · [1280](screenshots/1280-detail.png) · [390](screenshots/390-detail.png) · [320](screenshots/320-empty-thread.png) |

## Reproduce

1. Check out the candidate commit and start the local app with an isolated loopback PostgreSQL database, following [the served-app setup](../README.md#reproduce).
2. In this evidence directory install Playwright with `npm install --no-save playwright@1.61.0` and `npx playwright install chromium`. Set `STUDIO_CHROMIUM` to the full Chrome for Testing executable to load the included zoom extension. Set `STUDIO_ORIGIN` if using another loopback port.
3. Run `STUDIO_SCREENSHOTS=revision-screenshots node revision-check.cjs` and `STUDIO_SCREENSHOTS=responsive-screenshots node layout-check.cjs`. Repeat the revision script at the baseline to see the composer scroll assertion fail.
4. In the implementation checkout, run `dotnet build Studio/Studio.csproj`, `dotnet run --project tests/AiStudio.Integration -- --chats-only`, `node --check public/app.js`, and `git diff --check HEAD^ HEAD` with the test database configured.

Safari with VoiceOver, native IME, and a physical software keyboard remain unverified. The stacked PR #39 and shared PR #42 need their own checks once they include this revision.
