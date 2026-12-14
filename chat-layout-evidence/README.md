# Chat layout verification for #20

Implementation head [e65bfa255b479a38cca4ea02e4b3a32a4d5c7589](https://github.com/plasne/ai-studio/commit/e65bfa255b479a38cca4ea02e4b3a32a4d5c7589). The browser ran against the built .NET app with an isolated PostgreSQL schema. The page, JavaScript and CSS returned by the server matched the corresponding checkout files byte for byte. Screenshots show fixture data.

| #1 criterion | Checks | Evidence |
| --- | --- | --- |
| 1 and 2 · Layout entry and navigation | New chat visible in an empty guest list and the populated history rail. History rail spans 292px when at least 824px is available. Narrow navigation hides the inactive pane and returns focus to the selected row. | [Wide detail](screenshots/1280-detail.png), [narrow history](screenshots/390-history.png), [narrow detail](screenshots/390-detail.png), [empty list](screenshots/390-empty-list.png) |
| 3 · Read and send a reply | Active title, expandable participants, sender and server time. Confirmed rejection retained text. Pending and acknowledged messages had distinct states. Retry produced one stored post in the selected conversation and zero in the other. | [Pending](screenshots/390-send-pending.png), [rejection and Retry](screenshots/390-send-rejected.png), [browser results](browser-results.txt) |
| 5 · Multiline composer | Shift+Enter added a newline. Eleven lines enlarged the field then scrolled internally within the eight-line cap. Send stayed visible. Synthetic composition, key code 229, and repeat events each left the post count unchanged. | [Composer at cap](screenshots/390-composer-cap.png), [browser results](browser-results.txt) |
| 8 · Use across widths and states | At 1280 and 390px, keyboard and pointer reached history and detail. Focus moved to the heading and returned to the initiating row. Long URLs wrapped. At 320px there was no page overflow. Guest loading, empty and error were distinguishable and Retry recovered. | [320px empty thread](screenshots/320-empty-thread.png), [list error](screenshots/390-list-error.png), [browser results](browser-results.txt) |

The browser checks used Chromium and a fixture rejection at the HTTP boundary. They did not exercise native IME selection, a physical software keyboard, VoiceOver/Safari, or browser zoom. The app still uses its existing creation and reply snapshot APIs. The feature tracks cover create-on-send, discovery, persisted drafts and positions, personal hiding, attachments, and the live reply event contract. The fixture covers the immediate reject/retry path and leaves acknowledgment loss and durable operation reconciliation to the integration tracks.

## Reproduce

1. Check out the implementation head above, provision an empty PostgreSQL database or schema, and set `DATABASE_URL` for that test database. Use an isolated instance with loopback access, without a server access token. The script creates fixture companies, people and chats.
2. Run `dotnet build Studio/Studio.csproj` and `PORT=44320 dotnet Studio/bin/Debug/net10.0/ai-studio.dll --headless` in the implementation checkout.
3. In this evidence directory, run `npm install --no-save playwright@1.61.0`, then `npx playwright install chromium` and `node layout-check.cjs`. Set `STUDIO_ORIGIN` to override the app URL, `STUDIO_CHROMIUM` to use a local compatible Chromium executable, or `STUDIO_SCREENSHOTS` to change the capture directory.
4. Run `dotnet run --project tests/AiStudio.Integration -- --chats-only` from the implementation checkout with the isolated test database configured.

The .NET build passed with zero warnings and errors. The chat integration suite passed group membership, wake and mention routing, durable history, agent chat tools, and durable issue operations. JavaScript syntax and Git diff checks passed.
