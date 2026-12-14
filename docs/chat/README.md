# Chats · design review for [#1](https://github.com/plasne/ai-studio/issues/1)

Operators should know who will see a message, who is expected to answer and whether the message arrived. Keep the transcript central, with a compact activity line and a persistent composer. Use the existing Studio palette.

[Desktop frames](1280.pdf) · [Narrow frames](390.pdf) · [Responsive study](flows.html)

These annotated static examples include future states. Product agreed to **Hide for me** and the audience rules. Image delivery requires the capabilities described below. Product approval of the revised design is pending. [Product Owner review](https://github.com/plasne/ai-studio/pull/2#pullrequestreview-6322171638)

## Current behavior and required changes

Source inspection at `50c418c9bf6c087b124a1894732a4d6ea6149a66`. Line numbers refer to this revision.

| Area | Evidence | Required change |
|---|---|---|
| Start | [New form](../../public/app.js#L796) requires a name. [CreateAsync](../../Studio/ChatApi.cs#L130) inserts the first post only for an agent creator. | Extend human creation to commit thread, members, first post, attachment references and reply jobs together. Return thread and post IDs. Preserve existing clients. |
| History | [List and detail](../../Studio/ChatApi.cs#L79) return updated time and 140-character preview, with members only on detail. [Rows](../../public/app.js#L756) omit time. [CSS](../../public/styles.css#L73) stacks panes at 600px. | Return member summaries in the authorized list. Search locally while the list is complete. Preserve cursor paging and identify selections by ID. |
| Replies | [Routing](../../Studio/ChatApi.cs#L175) combines askAgents with name matches. [Scenario](../../tests/AiStudio.Integration/ChatScenario.cs#L58) covers targeted wakes, read-only wakes, paging and direct replies. | Expose effective reply IDs and validate typed mentions. Add stable identities for duplicate names. Preserve read-only delivery. |
| Delivery | [Selection](../../public/app.js#L730) clears the draft. [Submit](../../public/app.js#L2692) guards concurrent sends in memory. [Turn uniqueness](../../schema.sql#L381) applies per agent and post. | Persist drafts locally. Deduplicate creation and posts on the server across retries. Existing turn uniqueness cannot merge two distinct posts. |
| Activity | [Detail](../../Studio/ChatApi.cs#L114) reports latest status per agent by name without prompt correlation. [Finish](../../Studio/ConversationApi.cs#L182) can succeed silently or append final text. [Refresh](../../public/app.js#L703) reads snapshots and [render](../../public/app.js#L245) restores bottom distance. | Add authorized incremental answer events and replay, correlated turn state and a final post mapping. Retain snapshot fallback. |
| Media and hiding | [Chat routes](../../Studio/ChatApi.cs#L22) support GET and POST. [Storage](../../schema.sql#L350) has text posts, membership and turn references. | Add authorized media storage, agent image input and a per-member hide operation that preserves shared history. |

## Interaction contract

### 01 · Create on send

Keep **New chat** above search in every list, including zero results. Focus a searchable **Visible to** picker. Group active people and eligible agents, show type and unique identity, include self automatically, and require one other member. Selected chips have named remove buttons. Removing a participant also removes their reply request. With no candidates explain how to contact the operator. Keep Add person operator-only.

Allow a name up to 160 characters. Generate a fallback from other members within that limit. Send requires valid recipients and nonblank text up to 20,000 characters, or a ready image once media-only sends are supported. Show the unmet requirement beside Send. Back retains a local draft. Discard explicitly clears it. No server thread appears before successful send. Select the returned ID, clear any hiding filter and focus the composer unless the user has since navigated away.

**Visible to** lists all members with access to the transcript. **Ask to reply** lists available member agents only. A direct human-agent chat always requests that agent when available. Show this fixed rule inline. For groups default to None. A general message can wake agents to read without requesting answers. A human mention can narrow wakes without requesting an agent reply. Selecting or typing a recognized agent mention adds it to the effective ask summary. Explain that removing the mention is required to remove that request. Deduplicate with checked IDs. For unknown or ambiguous mentions, require the sender to pick an identity or convert the mention to plain text. Give agents with the same name a visible distinguishing identifier in both the picker and summary. Send structured mention IDs so the server can route without matching the ambiguous name again.

Revalidate reply availability before committing the post. If a requested agent becomes unavailable, pause the send, preserve the draft and show the affected identity as “Reply unavailable.” Keep that agent in **Visible to** while they remain a member. Update the effective reply list and require the sender to confirm it or return to editing. Apply this to checkbox, mention and direct-chat requests. Transcript access and runner delivery are separate. An unavailable agent may remain authorized to read the history when available again.

### 02 · Browse and resume

At 824px of available width use a 292px history rail and flexible detail. Below that show one pane. Keep Chats back navigation above detail. Restore query, scroll and originating row on return. New chat stays reachable from an empty list. Distinguish “Loading chats…”, “No chats yet”, “No results” with Clear search, and “Couldn’t load chats” with Retry. Preserve stale data with a visible last-updated warning on refresh errors.

Match case-insensitive title, participants and latest preview. Order by latest activity with stable ID ties. Include local time today, date otherwise and full localized timestamp on demand. Mark saved drafts separately from sent previews. Show title, people and agents in detail, with an expandable full list for long groups. Clear prior history immediately on switch, ignore stale fetches and show “No messages yet” for legacy empty threads. **Earlier messages** prepends the previous 40 with the first visible post anchored.

Save the first visible post ID, offset and whether the reader was following the bottom on scroll and before switching. Use the same identity and chat scope as drafts. On return, follow the latest if previously at the bottom. Otherwise load pages back to the saved post and restore the offset after layout. Offer Jump to latest during loading. If the post is unavailable, say “Saved position unavailable” and open the latest page. Keep new posts below the reader until they choose to jump.

Show an unfinished new chat as **Resume draft** beside New chat, with recipient names and a local-only label. Open it by draft UUID. Starting another draft never overwrites it. In existing threads show a Draft badge alongside the last sent preview. The draft excerpt in frame 02 is additional private information, excluded from search and shared list data.

### 03 · Compose and follow

The composer in frame 03 addresses the **next** message. Reset group asks after acknowledgment. Show “Asked Editor and Scout” on the submitted message so the activity line remains understandable after the reset. A pending row reads “You · Sending…” and reserves its place. On acknowledgment show “You · Sent · 10:43” with server time. On confirmed rejection remove the pending row and restore its text, images and asks in the composer with “Message wasn’t sent” and Retry as in frame 04. If newer edits exist, offer **Review failed message** separately and preserve both revisions.

Use one multiline field growing from one to eight lines, capped at 30% of the visual viewport, then scroll internally. Keep actions above the software keyboard. Enter sends once, Shift+Enter inserts a newline. Ignore repeat and composition events including the IME commit keystroke. In mention suggestions arrows move, Enter selects and Escape dismisses before composer shortcuts run. Keep a visible Send button.

In the image-enabled state, paste image data, drop into the composer or choose Image with the system picker. Preserve accompanying text. Show thumbnail, filename, accessible description, progress, Cancel, Ready and Remove per item. Reject invalid files individually with a reason. Retry failed uploads independently. Wait for all remaining files to be ready. Bind uploads to the sender and intended chat or draft. Validate type and size server-side, expire abandoned uploads and check membership on reads. Show sent previews with accessible full-size view and download. **Ready** means the upload is ready to send. Delivery to an agent requires separate capability confirmation.

Before sending, name each intended agent that cannot receive the attached images and explain “{Agent} can receive text only.” If capability changes during send, keep the draft and require a new choice. Offer **Keep editing** or **Send text only** when text is present. Text-only confirmation sends the text to the same audience with the same reply requests and leaves the images out of the shared post. For an image-only draft, keep Send disabled until the sender adds text for the text-only option or resolves the image capability issue and has a ready supported image. Removing the last image from a blank draft also disables Send.

#### Image capability and limits

The current AI Studio chat path accepts required text up to 20,000 characters per post and supports zero image attachments. No per-file or aggregate image payload limit is implemented. PNG, JPEG and WebP are all unavailable through this path across Codex, Claude Code and Local demo profiles. The proposed image-only send is unavailable. [Human and agent send routes](https://github.com/plasne/ai-studio/blob/50c418c9bf6c087b124a1894732a4d6ea6149a66/Studio/ChatApi.cs#L160-L166) · [Agent tool send](https://github.com/plasne/ai-studio/blob/50c418c9bf6c087b124a1894732a4d6ea6149a66/Studio/ChatApi.cs#L267-L276) · [Post schema](https://github.com/plasne/ai-studio/blob/50c418c9bf6c087b124a1894732a4d6ea6149a66/schema.sql#L364-L372)

The [turn claim](https://github.com/plasne/ai-studio/blob/50c418c9bf6c087b124a1894732a4d6ea6149a66/Studio/ConversationApi.cs#L83-L91) selects text fields. The [relay message record](https://github.com/plasne/ai-studio/blob/50c418c9bf6c087b124a1894732a4d6ea6149a66/Studio/Relay/ConversationHarness.cs#L7-L10) has no media field, and the [prompt builder](https://github.com/plasne/ai-studio/blob/50c418c9bf6c087b124a1894732a4d6ea6149a66/Studio/Relay/ConversationHarness.cs#L145-L173) serializes recent message bodies as text excerpts capped at 3,000 characters each. The [runner invocation](https://github.com/plasne/ai-studio/blob/50c418c9bf6c087b124a1894732a4d6ea6149a66/Studio/Relay/ConversationHarness.cs#L119-L141) configures no image inputs for Codex or Claude Code. [Local demo](https://github.com/plasne/ai-studio/blob/50c418c9bf6c087b124a1894732a4d6ea6149a66/Studio/Relay/ConversationHarness.cs#L41-L59) reads the message body. These limits describe AI Studio's integration.

Frame 01 illustrates the future image-enabled composer. Keep image entry points unavailable until chat upload, authorized history reads and per-profile delivery capability are implemented. The verification targets are PNG, JPEG and WebP and four files at 10 MB each (40 MB total). Before exposing an image-enabled composer, verify each advertised format and the combined payload through upload, reopen and runner input for each enabled profile. Enforce and show the confirmed limits, including any lower per-file or total cap. Text-only composing can proceed once the design is approved.

For each requested agent show Queued on accepted queue, Working on running turn and Responding on first public answer chunk. Use only server-confirmed states, never private reasoning, internal traces or raw errors. Read-only wakes get no reply indicator. On completion replace partial text with the canonical post once, or show “No reply” for a silent result. Show failed or canceled separately with sanitized detail. For a failed agent offer Retry reply only if the service can resume that agent against the original post without duplicating a completed answer.

Key streams by thread, prompt, agent ID and turn. Apply ordered sequence numbers once. Pause on gaps, mark partial text “Interrupted · Reconnecting” and resume from the last cursor. If replay expires fetch canonical detail and reconcile before resuming. Never repost the prompt on reconnect. With snapshots only show “Waiting for updates” and poll. Anchor by visible post ID and pixel offset during updates, media loads and prepends. Follow while within 48px of bottom. Otherwise show Jump to latest with a count of new posts, excluding token increments.

### 04 · Recover a draft

Save on change in same-browser storage scoped by company, authenticated identity and thread or new-draft UUID. Restore body, title, recipients, asks, local image blobs and pending operation ID after navigation or reload. Revalidate membership and staged uploads. Flag missing files for reattachment. Never store credentials in drafts. If storage fails show “Draft only available in this tab”. Clear on explicit discard, successful **Hide for me** or sign-out. On send acknowledgment clear only the submitted revision.

Persist a client operation ID before dispatch. Enforce one result per actor, company and operation in the transaction. Bind it to payload and destination. Replays return the same IDs, mismatched payloads fail. Merge pending and confirmed rows by operation then post ID. On timeout show Checking delivery, query by operation and retry unchanged with the same key. Preserve draft on rejection. An edited retry after confirmed rejection gets a fresh key. Keep failures attached to their original destination even after switching.

### 05 · Hide for me

**Hide for me** removes the chat from the signed-in member’s list across sessions. Membership and shared history remain accessible to other members. When another member posts, the same chat returns to the signed-in member’s list with its history.

More → **Hide for me** opens the named dialog in frame 05. Show the participants and latest activity so the sender can distinguish duplicate titles. Explain that hiding clears their unsent draft and that a new post from another member restores the chat. Resolve pending sends first. Trap focus, initially on Cancel. Escape and Cancel restore More and preserve the chat and draft. Confirm once against the captured chat ID and last seen post. Disable repeat while pending. Store a per-member hidden-through cursor. A newer post from another member keeps or makes the chat visible, even if it arrives while hide is pending. Clear the draft on acknowledgment and propagate invalidation to other sessions. If the chat is hidden, select the next visible row, then the previous row, or show the appropriate empty state. On narrow screens return to the list and focus the successor or New chat. On failure keep the history and draft accessible, announce “Couldn’t hide this chat” and offer Retry or Cancel.

## Review checks

Use 16/24px body, 14/20px metadata, 8px spacing increments, 44px minimum targets and a 3px focus ring offset 2px. Require 4.5:1 text and 3:1 control and focus contrast. Wrap long identifiers anywhere, scroll code locally and constrain media. Use named landmarks, native buttons and labeled fields. Mark the selected row with aria-current and a visible stripe. Focus the heading on opening detail. Keep keyboard focus stable through polling. Announce concise changes politely and failures once as alerts. Keep partial chunks outside live regions and announce completed sender and message once. Avoid replaying history.

Frames 01–05 are separate examples. At 1280px keep history visible behind changes in detail. At 390px use Chats to return to history, then reopen a row to reach detail. Tab moves through visible controls in reading order. Enter or Space activates buttons. In the recipient picker, type to filter, use arrows to highlight, Enter to toggle and Escape to close. Announce the selection count. The pointer equivalent is to click or tap the same options. On opening a new draft move focus to the picker, and on returning to history restore the triggering control.

### Control border contrast

The outlined controls, search and text fields, and composer share the border color `#71877d`. Ratios use sRGB relative luminance and are rounded to two decimals. The search field also borders the off-white history rail. [Product Owner review](https://github.com/plasne/ai-studio/pull/2#pullrequestreview-6322137686)

| Boundary | Adjacent color | Before | After |
|---|---|---|---|
| Outlined control | White `#ffffff` | `#a2b6ae` · 2.13:1 | 3.84:1 |
| Search and text fields | White `#ffffff` | `#9caea5` · 2.33:1 | 3.84:1 |
| Search field | History rail `#fbfcfa` | `#9caea5` · 2.26:1 | 3.73:1 |
| Composer | White `#ffffff` | `#889e93` · 2.85:1 | 3.84:1 |

### Verification checklist

- **Static study and previews.** Review the visible control boundaries, text and layout at 1280 and 390px. Use the frames to review the selected row stripe, example focus ring on Cancel, and visible states alongside the interaction contract below.
- **Keyboard in the implementation.** Verify tab order, visible focus on each control, picker and dialog navigation, focus restoration and the composer shortcuts, including IME confirmation.
- **Pointer in the implementation.** Verify click and tap targets, navigation and actions, image selection and drop, and confirmation, cancellation and retry.
- **Assistive technology in the implementation.** With VoiceOver and Safari, verify names, roles, selection and dialog focus, then confirm that delivery, errors and completed replies are announced once. Check that streaming chunks and restored history stay out of live announcements.

Run each scenario with pointer and keyboard at 1280 and 390px, then check 320px reflow and 200% zoom. Capture screen, focus and request evidence against each row.

| #1 criterion and evidence | Exercise | Pass condition |
|---|---|---|
| 1 · Create · §01, frames 01–02 | From empty and populated lists choose New chat, add Jo and Editor, request Editor, reload, send twice quickly | Draft resumes. No thread before send. One selected chat and first post, both members visible, only Editor asked. |
| 1 and 3 · Duplicate agent names · §01 | Add Jo and two agents named Editor with distinct identities. Type `@Editor`, try Send, then resolve to one Editor and select that same agent in Ask to reply. Inspect the summary and delivery by ID. | Ambiguity blocks send until resolved. Jo and both Editors retain transcript access. The summary identifies the chosen Editor. Only that ID is asked, once. The other Editor receives no reply request. |
| 1 and 3 · Availability changes before send · §01 | Request Editor alongside Scout, then make Editor unavailable before Send. Repeat with an Editor mention and in a direct chat with Editor. Review the change and confirm the revised send. | No post or turn is committed before confirmation. The draft survives. Editor stays in the audience with “Reply unavailable.” Only still-available requested IDs receive reply requests in the group. Confirming the direct chat sends with no reply request. |
| 2 · Browse · §02, frame 02 | Search Jo, compare Launch brief rows, page back twice, draft, switch, reload and return | Title, time and preview distinguish rows. Same post and offset restored. Draft appears only in its own chat. |
| 3 · Reply · §§03–04, frames 03–04 | Try direct, group and human mention. Reject a send with an image, retry, lose acknowledgment and switch threads | Sender, time and delivery state are clear. Text and image survive. Reconciliation yields one post in the original chat. |
| 4 · Live response · §03, frame 03 | Ask two agents, scroll up, interrupt and replay a chunk, then complete one and cancel the other | Only requested turns announce progress. One growing answer per turn. Partial text and recovery remain on disconnect. Terminal states clear activity without moving the reader. |
| 5 · Composer · §03, frame 03 | Enter nine lines with Shift+Enter, confirm an IME candidate, then press and hold Enter | Field scrolls at eight lines or 30% viewport, whichever comes first. Actions stay visible. Only the final Enter sends once. |
| 6 · Images after capability is enabled · §§03–04, frame 01 | Paste, drop and pick. Remove one preview, add an oversized file, fail another upload, retry and reopen. For each enabled profile, exercise PNG, JPEG and WebP and a four-file batch at the proposed 40 MB total, or the lower verified caps. | File-specific errors preserve text and valid files. The authorized chat shows only the intended images after reopen. Runner evidence shows receipt of each accepted image. The composer shows and enforces the verified caps. |
| 6 · Unsupported recipient and image-only draft · §03 | Request an agent that can receive text only. Try a text-and-image draft, then an image-only draft. Remove the final image from a blank draft. Repeat after the profile loses image capability before send. | The named agent’s limitation is visible. Keep editing preserves the draft. Explicit Send text only sends one text post and preserves the audience and requests. With no text and no deliverable image, Send stays disabled. A ready supported image enables an image-only send when delivery is available. |
| 7 · Hide for me · §05, frame 05 | Compare duplicate titles. Cancel via Escape and button, deny, retry, hide middle and last rows, open a second session, then post as another member. Repeat with a concurrent post. | The dialog identifies the target by title, participants and time. Cancel and failure preserve access and draft. Success hides only for the acting member across sessions and picks a valid successor or empty state. Other members keep their history. A newer post restores the same chat and its shared history, including when it arrives during hide. |
| 8 · Access · §§02–05, all frames | Tab through each pane and modal. Test long URLs, offline reload, empty results and loading with a screen reader | Focus visible and restored, controls named, actions reachable, state changes announced once, no page overflow. |

The PDFs are static print renders with layout adjustments for the renderer. Implementation checks and product approval are pending.
