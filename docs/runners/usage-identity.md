# Machine and account identity across Runners and Usage

Design proposal for [issue #3](https://github.com/plasne/ai-studio/issues/3). Scope covers identity, detail states, and how to read quota against a profile entry’s reserve.

## One machine, two accounts

The names, models, quota readings, and resets below are illustrative. Both views use **Studio Mac** as the machine heading and **This computer** as a secondary label when the machine is local.

**Runners › Studio Mac** · This computer · Online

**Profiles**

**Design review** · Workspace sandbox · Default effort medium

1. `gpt-5.2` · **Studio Codex** · Codex · 20% reserve

   **At reserve** · 20% left in the 5-hour limit.
2. `sonnet` · **Studio Claude** · Claude Code · 10% reserve

   **Above reserve** · 15% left in the 7-day Sonnet limit.

**Accounts**

- **Studio Codex** · Codex — Design review, entry 1 · **View Studio Codex usage**
- **Studio Claude** · Claude Code — Design review, entry 2 · **View Studio Claude usage**

**Usage › Studio Mac** · This computer · Provider readings checked at 10:30 AM

| Account | Provider windows and reset times | In Design review |
| --- | --- | --- |
| **Studio Codex** · Codex | 5-hour limit **20% left**, resets noon. 7-day limit **55% left**, resets Friday. Both count. | **Entry 1 · gpt-5.2** · 20% reserve · **At reserve**. The 5-hour limit is limiting. |
| **Studio Claude** · Claude Code | 5-hour limit **40% left**, resets 1 PM. 7-day limit **31% left**, resets Thursday. 7-day Sonnet limit **15% left**, resets Friday. All three count. A 7-day Opus limit at **0% left** is outside this entry’s live comparison. | **Entry 2 · sonnet** · 10% reserve · **Above reserve**. The 7-day Sonnet limit is limiting. |

The account links land on the matching Usage row. Each Usage entry link returns to that numbered profile entry. If an account appears more than once, show each profile and position, since model-specific limits can differ by entry. Use the current account display name and provider everywhere. Resolve links and rows by runner ID and account/profile ID so a rename follows the same account. On the local Usage view, resolve the built-in runner by the current owner node in the selected company. While identity is unresolved, show “Identifying this computer…” and leave cross-links pending. If no matching runner is registered, show “This computer · Runner not identified” with its local account usage. Never link by display name.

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

For live provider data, the runner uses the lowest remaining percentage among reported windows that have yet to reset (including windows with no reset time) and apply to the entry’s model. It compares `100 − ceiling(% used)` with the reserve and requires remaining capacity **strictly above** it. Claude’s live model-scoped windows apply when the entry model contains the provider’s model label, ignoring case. The inspected Codex reader leaves its window model field unset even for named buckets, so the current comparison includes them all. Provider rejection can also block an entry, including an unexpired rejection observed by the runner.

With no saved preference changing the evaluation order, this example skips entry 1 at equality and entry 2 passes the quota check, assuming no active rejection. “Above reserve” describes the observed quota, since availability can change before dispatch.

| What the operator sees | How to read it |
| --- | --- |
| **0% left · Exhausted** | A provider window at 100% used reports zero left. An applicable zero fails even a 0% reserve. Show the window and reset time when available. |
| **Usage unavailable** | The percentage is missing for this window. A missing window percentage stays unknown. If the runner has no comparable reading or fallback, positive reserves skip the entry. With a 0% reserve, an unknown percentage alone does not block it. |
| **Provider limit reached** | A rejection can block the entry without a numeric percentage. Retain the provider status as text. |

Mark provider reports and recent-run readings with their source and timestamp. When the live lookup returns no result, dispatch can use its own unexpired observations, which currently lack the live model filter. Usage can instead show a heartbeat report or recent-run data. When the display has only those readings, show “Reserve status unavailable here” alongside the readings until the app can establish which inputs routing would use. An expired reading may be shown as history if clearly dated.

## Evidence and implementation dependencies

- [Committed baseline](https://github.com/plasne/ai-studio/blob/50c418c9bf6c087b124a1894732a4d6ea6149a66/public/app.js#L1878-L1891) opens a runner dialog with status, advertised harness/account profiles, and repository aliases. It predates the Usage view and the split detail screen.
- The local app’s served `app.js` matched the newer checkout byte-for-byte (SHA-256 `cdd0d2c4fb7be12b870d29e4c3e1719331fd4bff75f7bba0c3a953e33d8ea52f`). Its `openLocalAccounts` and `renderRunner` show a loading message alongside empty text derived from initially empty arrays. Its `renderUsagePage` groups local accounts under “This computer” and uses names for other runners. This agrees with the [operator’s observations](https://github.com/plasne/ai-studio/issues/3).
- The newer checkout’s `Studio/Relay/ModelRouting.cs` (`ExecuteAsync`), `Studio/LocalAccountUsage.cs` (`UsageAsync`, `ReadCodexUsageAsync`), and `Studio/ClaudeAccountUsage.cs` (`ProbeClaudeUsageAsync`) were inspected locally. Local Usage exposes account IDs and window values. Runner reports expose account IDs on ordered choices. Confirm the local runner join during startup and company switches. Before implementing quota outcomes, confirm how the UI can receive comparable per-entry inputs or a runner-derived result with timestamp, including observed rejections, partial data, and provider bucket coverage. The running backend build’s provenance and the two-account decision were not verified through a live dispatch.
