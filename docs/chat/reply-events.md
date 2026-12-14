# Chat reply events

Backend contract for [#19](https://github.com/plasne/ai-studio/issues/19) and the live-reply criterion in [#1](https://github.com/plasne/ai-studio/issues/1). The [approved design](README.md) describes the interaction. The [visible Chat issue](https://github.com/plasne/ai-studio/issues/20#issuecomment-7685206828) has the early contract handoff.

## Read and reconcile

Use the same bearer credential as chat detail. The service checks company and human thread membership for every request, including operator requests. A missing or inaccessible thread or turn returns 404. All paths below start with `/api/chats/{companyId}/{threadId}`.

| Method and path | Response |
| --- | --- |
| `GET /replies` | `{ replies: ReplySnapshot[] }` with active turns and the most recent 50 terminal turns by creation time. |
| `GET /replies?promptPostId={id}` | All tracked replies to a specific post in this thread, including when the UI opens earlier history. An unknown post yields an empty list. |
| `GET /replies/{turnId}/events?after={sequence}` | `{ snapshot, events, resetRequired, stale }`. The cursor is exclusive and defaults to zero. |
| `GET /` (chat detail) | Canonical transcript, membership and the existing per-agent activity summary. |

The browser can use ordinary short HTTP polling through the gateway. Open or reload the thread by loading detail and reply discovery. For a known active or otherwise visible turn, request events after the last applied sequence. Poll discovery periodically to find new turns. Cancel pending reads on chat switch or discard results whose thread ID no longer matches the selection. Servers without the reply endpoints can use chat detail polling and the design's “Waiting for updates” status.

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

Keep the last applied sequence and partial text on a browser disconnect. Show “Interrupted · Reconnecting” locally until a read succeeds. The runner can continue during this browser state. On a gap or `resetRequired: true`, reconcile the canonical transcript and use the returned snapshot as the new cursor. Replay retains the latest 32 events per turn in PostgreSQL. The snapshot survives eviction of an event. Reconnect only reads. When a canonical post appears, replace the provisional row once by `finalPostId`. Retain the partial on failure or cancellation with the terminal status. Keep partials outside the live region and announce a completed canonical post once.

## Stop and retry

`POST /replies/{turnId}/cancel` or `POST /replies/{turnId}/retry` takes `{ "attempt": 1 }` with the observed attempt and returns `{ attempt, state }`. The operator or original human sender can control a reply when they are a member. Other members can observe it. Cross-thread turn IDs return 404. An unauthorized control returns 403. An obsolete attempt or invalid transition returns 409. After a conflict or unknown outcome, reconcile with a read before offering another action.

Cancel commits a terminal state and invalidates the runner lease immediately. Retrying a cancel on the same canceled attempt is harmless. The runner will stop when its next publication or renewal is rejected. If completion committed first, cancel returns 409 and the answer remains canonical.

Retry is available for failed or canceled replies with a registered route and when rerunning the prompt is supported. An accepted retry clears the provisional text, increments the attempt, and requeues the same turn with its original prompt. A new lease fences out old runner writes. The original human post and any completed agent reply stay singular. A lost cancel or retry acknowledgement can be checked from the turn state and attempt. A turn that already performed a synchronous `chat_start` or `chat_send` cannot be retried because those writes do not have an operation key.

## Routing and tool results

Only explicitly requested replies and background tool-result turns appear in the reply feed. Existing read-only wakes and voluntary canonical agent posts retain their current routing. The original Chat list and detail payloads remain available, with generic failure text in the legacy detail summary.

Background jobs keep their existing request-and-result path. The follow-up has its own `turnId`, the original `promptPostId`, and `originTurnId`. The runner receives the stored result and can stream its public answer into that chat. A replay or retry of the follow-up uses that stored result. Raw tool payloads, internal output, and provider errors stay out of the public reply feed. A tool job accepted before the original reply was canceled can still finish and publish its outcome in a follow-up turn. A failed Chat follow-up uses the same explicit retry policy as other Chat replies. This avoids silently restarting a reply with visible partial text. Direct operator inbox turns keep their existing background retry behavior.

Runner publication is `POST /api/relay/conversations/{turnId}/reply` with the runner bearer credential and `{ leaseToken, revision, text }`. Text is the latest complete provisional answer, up to 16,000 UTF-16 code units. Runner revisions increase within a lease. An identical duplicate of the current revision succeeds without emitting another event. An older revision, conflicting duplicate, stale lease, or expired turn returns 409. A higher revision may skip unacknowledged revisions because every update is a complete checkpoint. The server emits an append when the text extends the previous checkpoint and a replacement otherwise.

Local demo emits a deterministic partial before completion. Claude Code uses top-level assistant text deltas from [headless stream JSON](https://code.claude.com/docs/en/headless#stream-responses). The Codex exec adapter keeps existing account isolation and MCP settings and uses phase-marked public answer items at the granularity emitted by [Codex exec 0.177.4](https://github.com/openai/codex/blob/rust-v0.177.4/codex-rs/exec/src/event_processor_with_jsonl_output.rs). A Codex turn with a single final item may proceed straight from working to completed. Token-level Codex deltas remain a follow-up. They are available on the [Codex app-server protocol](https://developers.openai.com/codex/app-server), which requires validating equivalent account configuration and tool isolation before replacing the exec path.

## Comparison and verification

- GitHub main baseline [`2f1ce166aa4195aec9650985fad053fce6aec0e1`](https://github.com/plasne/ai-studio/commit/2f1ce166aa4195aec9650985fad053fce6aec0e1) uses snapshot polling. At this revision, browser `refreshChats` reads chat detail. `ConversationApi.UpdateAsync` writes the final post after a runner finishes. `ConversationJobs.QueueResultsAsync` queues a follow-up turn through the agent's route.
- The running local service at `127.0.0.1:4317` returned healthy. The listening process's working directory identified its published assembly. The assembly informational version was `1.0.0+50c418c9bf6c087b124a1894732a4d6ea6149a66`. A read-only probe showed the served detail fields `chat`, `members`, `older`, `posts`, `replies`. The discovery route returned 404. The live `app.js` Git blob was `b0ff03ba82edd1c79ac6ee8a4337e0336a8ecb2f` vs. `0b7f0d1ab186ee63abfacef85b20eb5cb501fa84` on main. The version identifies the served backend assembly and the asset fingerprint identifies the served JavaScript independently.
- With PostgreSQL available via `DATABASE_URL`, run `dotnet build Studio/Studio.csproj` and `dotnet run --project tests/AiStudio.Integration -- --chats-only`. The scenario starts fresh isolated schemas, runs live HTTP calls and a real built-in demo relay, and uses a fixture for GitHub results. [Chat integration scenario](../../tests/AiStudio.Integration/ChatScenario.cs)
