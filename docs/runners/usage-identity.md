# Machine and account identity across Runners and Usage

Design proposal for [issue #3](https://github.com/plasne/ai-studio/issues/3). Scope covers identity, detail states, and how to read quota against a profile entry’s reserve.

## One machine, two accounts

The names, models, quota readings, and resets below are illustrative. Both views use **Studio Mac** as the machine heading and **This computer** as a secondary label when the machine is local. In this example, current rejection evidence confirms that neither account has an active rejection.

**Runners › Studio Mac** · This computer · Online

**Profiles**

**Design review** · Workspace sandbox · Default effort medium

1. `gpt-5.2` · **Studio Codex** · Codex · 20% reserve

   **Not eligible** · At reserve in the 5-hour limit (20% left).
2. `sonnet` · **Studio Claude** · Claude Code · 10% reserve

   **Above reserve** · 15% left in the 7-day Sonnet limit.

**Accounts**

- **Studio Codex** · Codex — Design review, entry 1 · **View Studio Codex usage**
- **Studio Claude** · Claude Code — Design review, entry 2 · **View Studio Claude usage**

**Usage › Studio Mac** · This computer · Provider readings checked at 10:30 AM

| Account | Provider windows and reset times | In Design review |
| --- | --- | --- |
| **Studio Codex** · Codex | 5-hour limit **20% left**, resets noon. 7-day limit **55% left**, resets Friday. Both count. | **Entry 1 · gpt-5.2** · 20% reserve · **Not eligible** · At reserve in the 5-hour limit. |
| **Studio Claude** · Claude Code | 5-hour limit **40% left**, resets 1 PM. 7-day limit **31% left**, resets Thursday. 7-day Sonnet limit **15% left**, resets Friday. All three count. A 7-day Opus limit at **0% left** is outside this entry’s live comparison. | **Entry 2 · sonnet** · 10% reserve · **Above reserve**. The 7-day Sonnet limit is limiting. |

The account links land on the matching Usage row. Each Usage entry link returns to that numbered profile entry. If an account appears more than once, show each profile and position, since model-specific limits can differ by entry. Use the current account display name and provider everywhere. Resolve links and rows by company, runner ID, and account/profile ID so a rename follows the same account.

On local Usage, resolve the built-in runner by the current owner node in the selected company. While its identity is pending, show “Identifying this computer…”. Once the selected company’s stable machine ID is known, keep it visible if its label lookup fails. For example, show **Machine B-42** · This computer · Couldn’t load machine name · **Retry**. Offer Retry when supported and keep the ID visible while retrying. If a successful lookup finds no registered runner, show “This computer · Runner not identified” with its local account usage.

On company switch, immediately clear the previous company’s label, ID, and cross-links. Ignore late results for prior selections, including after switching away and back, by scoping responses to the selected company and current lookup. Only enable a link after its exact destination resolves in the selected company. Keep non-link labels visible while resolving destinations and announce lookup status in text.

## Runner detail states

Keep the machine heading and both panel headings visible. Resolve the panels independently, or move both out of loading together if responses are still applied as a pair.

| Data state | Profiles | Accounts |
| --- | --- | --- |
| Initial request pending | Loading routing profiles… | Loading accounts… |
| Successful response with zero rows | No routing profiles yet. | No accounts yet. |
| Successful response with rows | Show Design review and its numbered entries. | Show Studio Codex and Studio Claude. |
| Request failed | Couldn’t load routing profiles. **Retry** | Couldn’t load accounts. **Retry** |

A request for another runner starts from that runner’s own state. Keep confirmed rows visible during a same-runner refresh and show “Refreshing…” beside the section heading. If profiles arrive first, show their ordering and model names while account labels resolve. Use a polite status for loading and completion, and keep errors and retry controls in the affected section. Keep keyboard focus stable on refresh and move focus to the destination heading or row on cross-view navigation. Use text for every status, including when bars and color are present.

## Reading reserve eligibility

For live provider data, the runner uses the lowest known remaining percentage among reported windows that have yet to reset (including windows with no reset time) and apply to the entry’s model. It compares `100 − ceiling(% used)` with the reserve and requires remaining capacity **strictly above** it. Claude’s live model-scoped windows apply when the entry model contains the provider’s model label, ignoring case. The inspected Codex reader leaves its window model field unset even for named buckets, so the current comparison includes them all. A rejection in an applicable live window or an unexpired rejection in the runner’s account observations can also block an entry.

With no saved preference changing the evaluation order, this example skips entry 1 at equality and entry 2 clears the reserve check. Apply the same status and reason on the numbered Runners entry and its Usage counterpart. Show **Above reserve** only when current live evidence covers every applicable window, every window strictly clears the reserve, and current rejection evidence confirms there is no active rejection. At least one comparable live window is required. Show **Not eligible** with the specific reason when current evidence establishes a block, even if other inputs are missing. Otherwise show **Reserve eligibility unknown**, keep known percentages visible, name each missing input, and show **Retry** when its failed lookup can be retried. These statuses describe the current evidence, which can change before dispatch.

| Evidence for Studio Claude, entry 2 (10% reserve) | What the operator sees |
| --- | --- |
| 5-hour 40% left, 7-day 31% left, and 7-day Sonnet 15% left. Current rejection evidence is clear. | **Above reserve** · 7-day Sonnet limit is lowest at 15% left. |
| 5-hour 40% left and 7-day 31% left. The 7-day Sonnet percentage is missing. Rejection evidence is clear. | **Reserve eligibility unknown** · 7-day Sonnet usage unavailable. Keep 40% and 31% visible. **Retry** if the failed quota lookup can be retried. |
| All three percentages clear reserve. Current rejection status could not be established. | **Reserve eligibility unknown** · Rejection status unavailable. Keep all three percentages visible. **Retry** if the failed rejection lookup can be retried. |
| All three percentages clear reserve. The runner confirms an active rejection. | **Not eligible** · Active provider rejection. Keep all three percentages and any available rejection expiry visible. |
| The 7-day Sonnet window reports 10% left. | **Not eligible** · At reserve in the 7-day Sonnet limit. |
| The 7-day Sonnet window reports 0% left. | **Not eligible** · 7-day Sonnet limit exhausted (0% left). Show its reset time when available. An applicable 0% also fails a 0% reserve. |

Mark readings with their source and timestamp. When the live lookup returns no result, dispatch can use its own unexpired observations, which currently lack the live model filter. If dispatch has no comparable reading after applying those rules, it skips a positive-reserve entry. For a 0% reserve, unavailability alone does not block dispatch. The UI can report **Not eligible** · Remaining capacity unavailable only if the runner confirms that positive-reserve skip. When Usage has only heartbeat or recent-run readings and cannot establish what dispatch would use, show **Reserve eligibility unknown** and name the missing live quota or rejection evidence alongside the available readings. Date expired readings if displayed as history.

## Design verification

- Walked through the quota examples against the local rules for applicable windows, remaining percentage, strict comparison, and active rejections. A missing Sonnet percentage and an unknown rejection status each keep the known values visible with **Reserve eligibility unknown**. A confirmed rejection with sufficient quota, equality, and a reported zero each give **Not eligible** with their own reason. The affirmative display requires stronger evidence than a dispatch comparison of the reported values alone.
- Traced the identity sequence. In company A, the link is available after its destination resolves. A failed label lookup leaves **Machine A-17** visible with Retry. Retry starts another lookup and retains A-17. Switch to company B before that lookup completes. The label, ID, and link from A clear immediately. A’s late success cannot restore them. B’s failed label lookup leaves **Machine B-42** visible once its ID is known. A successful B retry can restore B’s name while the link stays pending until B’s destination resolves.
- Checked the original acceptance cases against the annotated views and detail table. Both views show the same machine and accounts with their entry positions. Profiles and Accounts each show loading, confirmed empty, populated, and failure with Retry.

## Evidence and implementation dependencies

- [Committed baseline](https://github.com/plasne/ai-studio/blob/50c418c9bf6c087b124a1894732a4d6ea6149a66/public/app.js#L1878-L1891) opens a runner dialog with status, advertised harness/account profiles, and repository aliases. It predates the Usage view and the split detail screen.
- At the initial review, served `app.js` matched the newer checkout byte-for-byte (SHA-256 `cdd0d2c4fb7be12b870d29e4c3e1719331fd4bff75f7bba0c3a953e33d8ea52f`). Its `openLocalAccounts` and `renderRunner` show loading alongside empty text derived from initially empty arrays. Its `renderUsagePage` groups local accounts under “This computer” and uses names for other runners. The local checkout at revision review had a different checksum and still showed those behaviors in source. The served-file comparison belongs to the initial review. [Operator observations](https://github.com/plasne/ai-studio/issues/3)
- The newer checkout’s `Studio/Relay/ModelRouting.cs` (`ExecuteAsync`), `Studio/LocalAccountUsage.cs` (`UsageAsync`, `ReadCodexUsageAsync`), and `Studio/ClaudeAccountUsage.cs` (`ProbeClaudeUsageAsync`) were inspected locally. The provider readers omit windows without numeric values, so a list of returned windows alone cannot establish full coverage. Local Usage exposes account IDs and window values. Runner reports expose account IDs on ordered choices. Verify at runtime that the selected company supplies a machine ID independently of its label, that its links resolve and retries work, and that a late response cannot change the current view. Confirm how the UI can receive comparable per-entry inputs or a runner-derived result with timestamps, explicit rejection status, applicable window coverage, and retryable failures. Running backend build provenance, the runtime identity and quota join, and the illustrated outcome in live dispatch remain unverified.
