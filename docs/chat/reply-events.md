# Chat reply events

Backend contract for [#19](https://github.com/plasne/ai-studio/issues/19) and the live-reply criterion in [#1](https://github.com/plasne/ai-studio/issues/1). The [approved design](README.md) describes the interaction. The [visible Chat issue](https://github.com/plasne/ai-studio/issues/20#issuecomment-7685206828) has the early contract handoff.

## Read and reconcile

Use the same bearer credential as chat detail. The service checks company and human thread membership for every request, including operator requests. A missing or inaccessible thread or turn returns 404. All paths below start with `/api/chats/{companyId}/{threadId}`.

| Method and path | Response |
| --- | --- |
| `GET /replies` | `{ replies: ReplySnapshot[] }` with active turns and the most recent 50 terminal turns by latest finish time, with creation time for legacy turns. |
| `GET /replies?promptPostId={id}` | All tracked replies to a specific post in this thread, including when the UI opens earlier history. An unknown post yields an empty list. |
| `GET /replies/{turnId}/events?after={sequence}` | `{ snapshot, events, resetRequired, stale }`. The cursor is exclusive and defaults to zero. |
| `GET /` (chat detail) | Canonical transcript, membership, the legacy per-agent activity summary and `replySnapshots`. The latest page includes discovery snapshots. Each page also includes replies to its displayed prompts. |

The shipped Chat view polls chat detail and replaces provisional text from its latest snapshot. Transcript posts and reply snapshots use the same database snapshot. A retry keeps its original turn ID and gets a new finish time when it ends, so reconnect or reload can recover an older retry that completed or stopped while the browser was offline. Opening earlier history also loads snapshots scoped to those prompts. Clients that consume events can use short HTTP polling through the gateway. For a known active or otherwise visible turn, request events after the last applied sequence. Poll discovery periodically to find new turns. Cancel pending reads on chat switch or discard results whose thread ID no longer matches the selection. Servers without the reply endpoints can use chat detail polling and the design's “Waiting for updates” status.

A reply snapshot has `threadId`, `promptPostId`, `agentId`, `agentName`, `turnId`, `createdAt`, optional `originTurnId`, `attempt`, `sequence`, `state`, `partialText`, optional `finalPostId`, optional `failureCode`, `canCancel`, `canRetry`, and `legacyCompletion`. IDs are UUIDs. Use the thread, prompt, agent and turn IDs as the identity. Use the display name as a label. Initial attempt is 1 and initial sequence is 0. Sequence increases per turn even across attempts.

| State | Meaning |
| --- | --- |
| `queued` | Accepted by routing and waiting for the selected runner. |
| `working` | The runner holds the lease and has yet to publish answer text. |
| `responding` | Public provisional text is available. |
| `completed` | A canonical reply was saved, with `finalPostId` committed in the same transaction. Older completed turns may have `legacyCompletion: true` and no final mapping. Render their transcript as received. |
| `no_reply` | The agent passed. Remove the provisional display and show “No reply.” |
| `failed` | Generation failed or the runner lease expired. `failureCode` is `generation_failed` or `runner_disconnected` on new turns. Older failures may have a null code. |
| `canceled` | The sender or operator stopped the reply, or the runner reported cancellation. |

Events contain `sequence`, `attempt`, `state`, optional `textMode`, optional `text`, optional `finalPostId`, and optional `failureCode`. Their identity comes from the enclosing snapshot. `textMode: "append"` adds `text` to the provisional reply. `textMode: "replace"` overwrites it, including with an empty string. A null mode preserves it. State and text updates are atomic per event. Initialize from a snapshot, or apply only contiguous events in ascending sequence and discard duplicates. The snapshot also reports current control capabilities. Ignore responses whose snapshot is below the locally applied sequence, including `stale: true` from a peer that is behind.

Keep the last applied sequence and partial text on a browser disconnect. Show “Interrupted · Reconnecting” locally until a read succeeds. The runner can continue during this browser state. On a gap or `resetRequired: true`, reconcile the canonical transcript and use the returned snapshot as the new cursor. Replay retains the latest 32 events per turn in PostgreSQL. The snapshot survives eviction of an event. Reconnect only reads. When a canonical post appears, replace the provisional row once by `finalPostId`. Retain the partial on failure or cancellation with the terminal status. Keep partials outside the live region. In the open conversation, the completion status announces the sender and canonical message once when a new post arrives and matches a completed turn’s `finalPostId`. Opening or reloading history does not announce its existing posts.

## Stop and retry

`POST /replies/{turnId}/cancel` or `POST /replies/{turnId}/retry` takes `{ "attempt": 1 }` with the observed attempt and returns `{ attempt, state }`. The operator or original human sender can control a reply when they are a member. Other members can observe it. Cross-thread turn IDs return 404. An unauthorized control returns 403. An obsolete attempt or invalid transition returns 409. After a conflict or unknown outcome, reconcile with a read before offering another action.

Cancel commits a terminal state and invalidates the runner lease immediately. Retrying a cancel on the same canceled attempt is harmless. The runner will stop when its next publication or renewal is rejected. If completion committed first, cancel returns 409 and the answer remains canonical.

Retry is available for failed or canceled replies with a registered route and when rerunning the prompt is supported. An accepted retry clears the provisional text, increments the attempt, and requeues the same turn with its original prompt. A new lease fences out old runner writes. The original human post and any completed agent reply stay singular. A lost cancel or retry acknowledgement can be checked from the turn state and attempt. A turn that already performed a synchronous `chat_start` or `chat_send` cannot be retried because those writes do not have an operation key.

## Routing and tool results

Only explicitly requested replies and background tool-result turns appear in the reply feed. Existing read-only wakes and voluntary canonical agent posts retain their current routing. The original Chat list and detail payloads remain available, with generic failure text in the legacy detail summary.

Background jobs keep their existing request-and-result path. The follow-up has its own `turnId`, the original `promptPostId`, and `originTurnId`. The runner receives the stored result and can stream its public answer into that chat. A replay or retry of the follow-up uses that stored result. Raw tool payloads, internal output, and provider errors stay out of the public reply feed. A tool job accepted before the original reply was canceled can still finish and publish its outcome in a follow-up turn. A failed Chat follow-up uses the same explicit retry policy as other Chat replies. This avoids silently restarting a reply with visible partial text. Direct operator inbox turns keep their existing background retry behavior.

Runner publication is `POST /api/relay/conversations/{turnId}/reply` with the runner bearer credential and `{ leaseToken, revision, text }`. Text is the latest complete provisional answer, up to 16,000 UTF-16 code units. Runner revisions increase within a lease. An identical duplicate of the current revision succeeds without emitting another event. An older revision, conflicting duplicate, stale lease, or expired turn returns 409. A higher revision may skip unacknowledged revisions because every update is a complete checkpoint. The server emits an append when the text extends the previous checkpoint and a replacement otherwise.

Local demo emits a deterministic partial. Claude Code uses top-level assistant text deltas from [headless stream JSON](https://code.claude.com/docs/en/headless#stream-responses) and takes canonical content from the completed `result`. Its reader ignores nested-agent text, tool input and reasoning blocks.

Add the fallback Claude account after the primary account in the same routing profile. For requested replies and public tool-result follow-ups, a structured login rejection or account usage limit can switch to that profile once, under the original turn, lease, and attempt. The rejected account’s diagnostic stays private. Fallback is suppressed after any public text or tool use, on cancellation, and for other failures. The relay records Studio tool dispatch before sending the scoped request so a lost tool result does not permit the prompt to run twice. The conversation route and its displayed agent remain unchanged.

For a Codex profile with compatible credentials, requested replies and public tool-result follow-ups start an ephemeral, read-only [Codex app-server stdio session](https://developers.openai.com/codex/app-server). The runner checks the returned approval and sandbox settings before sending the prompt. It correlates thread, turn and item IDs, forwards deltas only for an item explicitly marked `partial_answer` or `final_answer`, and uses the completed message for canonical text. Commentary and reasoning remain private. When an item has no known phase its completed text can still be used as the canonical answer. It has no provisional delivery.

Studio starts app-server with a private Codex home to isolate user config, rules, and skills. Studio’s scoped MCP and queue tool approvals remain in force, with a no-network read-only sandbox, execution tools disabled, and no interactive approvals. Managed Codex requirements can still apply.

- For a profile with `CODEX_API_KEY`, Studio provides the key to the app-server login RPC over stdio with an ephemeral credential store. The child process starts without the key in its environment. A profile with `CODEX_ACCESS_TOKEN` uses Codex’s native token loading in the private home.
- For a file-backed login, Studio links the selected profile’s `auth.json` and credential locks into the private home so refreshes use the same credential store. The relay looks in the explicit `CODEX_HOME`, then the platform default when unset, using `$HOME/.codex` on macOS and Linux or `%USERPROFILE%\.codex` on Windows. Windows file-backed profiles require the relay service account to be able to create file symlinks in its temporary directory.
- Normal Codex Chat requires an isolated credential source. Keyring-only or wrapper-only logins without one, and Windows file-backed logins without the required symlink access, are unavailable for normal Chat.
- To enable completion-only compatibility, set `"chatCompletionOnly": true` on the Codex account in the relay JSON and select a routing profile without incremental Chat accounts. That route uses restricted exec and both composers disclose its completion-only behavior before Send. A route with incremental accounts uses only those accounts for Chat, even if they fail a reserve or image requirement.

The runner heartbeat advertises `chatReplyMode` as `incremental`, `final_only`, or `unsupported`. Legacy heartbeats report `unknown`. The value reports the selected transport’s capability. A valid login and a public answer phase are still required for app-server deltas.

## Comparison and verification

- GitHub main baseline [`2f1ce166aa4195aec9650985fad053fce6aec0e1`](https://github.com/plasne/ai-studio/commit/2f1ce166aa4195aec9650985fad053fce6aec0e1) uses snapshot polling. At this revision, browser `refreshChats` reads chat detail. `ConversationApi.UpdateAsync` writes the final post after a runner finishes. `ConversationJobs.QueueResultsAsync` queues a follow-up turn through the agent's route.
- The running local service at `127.0.0.1:4317` returned healthy. The listening process's working directory identified its published assembly. The assembly informational version was `1.0.0+50c418c9bf6c087b124a1894732a4d6ea6149a66`. A read-only probe showed the served detail fields `chat`, `members`, `older`, `posts`, `replies`. The discovery route returned 404. The live `app.js` Git blob was `b0ff03ba82edd1c79ac6ee8a4337e0336a8ecb2f` vs. `0b7f0d1ab186ee63abfacef85b20eb5cb501fa84` on main. The version identifies the served backend assembly and the asset fingerprint identifies the served JavaScript independently.
- With PostgreSQL available via `DATABASE_URL`, run `dotnet build Studio/Studio.csproj` and `dotnet run --project tests/AiStudio.Integration -- --chats-only`. The scenario starts fresh isolated schemas, runs live HTTP calls and a real built-in demo relay, and uses a fixture for GitHub results. [Chat integration scenario](../../tests/AiStudio.Integration/ChatScenario.cs)

### Served browser verification

Use an isolated server and PostgreSQL schema. Configure `STUDIO_LOCAL_RUNNER=1` and `STUDIO_LOCAL_PROFILES` with an authenticated Codex file-backed profile and an authenticated Claude profile. Preserve each account’s directory settings from the operator’s runner configuration. Run at the PR commit with an admin token in a local file, and make Playwright and its Chromium available.

```sh
export STUDIO_TEST_ORIGIN=http://127.0.0.1:4326
export STUDIO_TEST_ADMIN_TOKEN_FILE=/path/to/local-test-token
export STUDIO_TEST_CHAT_PROFILES=codex-profile-id,claude-profile-id
node tests/browser/chat-live-providers.cjs
node tests/browser/chat-live-providers.cjs --older-retry
node tests/browser/chat-live-providers.cjs --announcements
STUDIO_TEST_CHAT_PROFILES=claude-primary-profile node tests/browser/chat-live-providers.cjs --fallback
STUDIO_TEST_CHAT_PROFILES=codex-compatibility-profile node tests/browser/chat-live-providers.cjs --final-only
```

The live check sends concurrent Chat messages, observes growing text in the DOM before completion, verifies the partial survives a disconnect and reconnect on the same page, checks for one canonical post after reloading, stops a second response after its first partial, retries while offline, and checks the terminal replay cursor. It also asks each provider to fetch its chat UUID from the scoped `chat_list` tool. The older-retry mode uses a relay fixture with 51 newer terminal turns and checks canonical completion and the retained canceled partial with a Retry reply button. The browser test provisions its own company and disposable context checkout in the isolated environment.

For the default Codex check, omit `CODEX_HOME` from the relay profile’s `env` and `copyEnv` and use a working default file-backed login. For the Claude fallback check, put a Claude account that returns an auth error ahead of a working Claude account in the selected routing profile. In an isolated test profile, setting `ANTHROPIC_AUTH_TOKEN` to a deliberately invalid value exercises the CLI’s structured 401 handling. The fallback probe requests a fixed final sentence without tool calls. It checks attempt 1 and the same unique canonical post after reload. Confirm the primary rejection and the selected fallback account in the relay trace for the printed turn ID. The browser result alone cannot establish that both accounts ran. The Chat integration fixture also covers auth rejection after public output or a tool start, and verifies that restricted Codex exec reports final-only delivery.
