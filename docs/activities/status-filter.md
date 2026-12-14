# Persistent Status filter for the Activities log

Design for [issue #54](https://github.com/plasne/ai-studio/issues/54). Open **Activity** in the sidebar and use the **Activities** tab. The filter applies to the **Activity log** panel.

## Selection and results

| State | Status control | Activity log |
| --- | --- | --- |
| Fresh context, or after clearing | **All statuses** is selected. The clear button is hidden. | Show the existing default result set. |
| A specific status has matches | Show its existing label and the **Clear status filter** button. | Show only rows with that exact status value. |
| A specific status has zero matches in a nonempty log | Keep the selected label and the clear button visible. | Show **No activities with this status**. |
| The company has zero activity rows | Keep the saved status and clear button if a specific status is selected. Otherwise show **All statuses** alone. | Show **No activities recorded yet** and the existing description. |

Keep **All statuses** first and derive the other options from the returned rows in their current first-seen order. If the active status disappears from the response, append that value once as a selected option using its existing label. Keep the option selectable so the control still represents the active choice. When rows of that status return, use its normal position in the list of options.

The log is a single list. Each row displays its type, team or **Company-wide**, date, and status badge. Preserve that structure, row details, and server order. The server returns up to 150 rows for the selected company, sorted by creation time descending and ID descending. **All statuses** shows that entire response. A specific status shows a subsequence of those same rows in the same order. Compare raw status values by exact equality. Refreshes still pick up activity changes, including rows entering or leaving the selected status. [Current list and labels](https://github.com/plasne/ai-studio/blob/2f1ce166aa4195aec9650985fad053fce6aec0e1/public/app.js#L1923-L1934) · [List rendering](https://github.com/plasne/ai-studio/blob/2f1ce166aa4195aec9650985fad053fce6aec0e1/public/app.js#L1987-L1999) · [Server query](https://github.com/plasne/ai-studio/blob/2f1ce166aa4195aec9650985fad053fce6aec0e1/Studio/Activities/ActivityApi.cs#L38-L41)

## Remembering the selection

- Save the raw status value in browser-local storage per stable operator identity and company ID. The current app has one logical operator identity, `operator`, within the browser origin. Use that identity and the company's ID as the scope. Labels, company names, and access credentials do not enter the key or value. [Activity authorization](https://github.com/plasne/ai-studio/blob/2f1ce166aa4195aec9650985fad053fce6aec0e1/Studio/Program.cs#L198-L218) · [Existing operator identity](https://github.com/plasne/ai-studio/blob/2f1ce166aa4195aec9650985fad053fce6aec0e1/Studio/ChatApi.cs#L55-L61)
- Restore the scoped selection before the first results render for the confirmed company. Use **All statuses** when there is no saved value or the entry is malformed. A valid status with zero matches still restores. Company switches load the destination preference and results together. A late response from the previous company must never apply its status or results to the destination.
- Persist changes as soon as the operator chooses a status. **Clear status filter** and directly selecting **All statuses** both remove the current scope's saved preference. Reload and return navigation then use the default for that scope. Other company preferences stay intact.
- Keep the filter usable in the current page if storage is unavailable. A fresh load in that situation starts at **All statuses**.

## Control and focus

In the panel header, put a secondary button labeled **Clear status filter** immediately after the existing labeled **Status** select. Use the existing button and focus styles. Group the controls visually and let the button wrap below the select at narrow widths, preserving the reading and tab order. Keep the whole group above results and empty states.

```text
Activity log                Status [ Ready ▾ ] [ Clear status filter ]
─────────────────────────────────────────────────────────────────────
                         No activities with this status
```

- Use a native button with the same visible and accessible name. Click, tap, Enter, or Space immediately restores **All statuses**, shows the default results from the current data, and hides the button. The operation needs no confirmation or network response.
- After activating Clear, move focus to **Status** as the button disappears. Pressing Tab continues in normal DOM order. After changing **Status** directly, keep focus on the select. When a refresh redraws the log, preserve focus on either filter control if it held focus and is still present. If the operator has moved on, leave focus where they put it. Restoration on entry, reload, or company switch does not move focus to the filter.
- After the clear renders, announce the result once in a persistent polite status region. Use **1 activity shown** or **N activities shown**, including **0 activities shown**. Keep focus on **Status**, where its restored value is available. Background redraws do not repeat the clear announcement.

## Browser verification for implementation

Use one browser profile at one origin and two test companies. Give both companies Ready and Succeeded records with distinct titles, different kinds, and both scoped and company-wide rows. For company A, include two Ready rows and one Succeeded row, with the Succeeded row created between the Ready rows. For a repeatable fixture, a no-gate activity begins Ready and the existing `start` and `succeed` transitions produce Succeeded. Record row IDs and order from the Activities response before selecting a filter. Use a separate browser context for the fresh-state check. [Activity integration fixture](https://github.com/plasne/ai-studio/blob/2f1ce166aa4195aec9650985fad053fce6aec0e1/tests/AiStudio.Integration/ActivitiesScenario.cs#L74-L111)

| Criterion | Steps and expected result |
| --- | --- |
| Default and existing results | Open A in the fresh context. **All statuses** shows the full response in server order. Verify the single list, row metadata, and badges. Select **Ready**. Only the two Ready rows remain, in their original relative order. |
| Reload and return navigation | With **Ready** selected in A, reload. Verify that the first rendered list is already filtered to Ready. Navigate to **Work** and back to **Activity → Activities**. Open **Workflows** and return to **Activities**. The selection, rows, and available clear action persist. |
| Company isolation | Select **Ready** in A and **Succeeded** in B. Switch B → A → B and check the control and row IDs each time. Clear B, switch to A, then return to B. A still shows Ready, and B still shows All statuses. Repeat with a delayed A response during the A → B switch and confirm no A rows or preference appear in B. |
| Zero results | In A, select Ready. From a separate test client transition the last Ready rows to another status, leaving other rows in A. Wait for the normal refresh, then reload. **Ready** remains selected, **No activities with this status** is visible, and Clear is available both times. A company with no rows and no saved selection shows **No activities recorded yet**. |
| Clear, keyboard, and focus | In the zero-results state, Tab from Status to **Clear status filter**, check visible focus, then press Enter. Check immediate default results, the button's disappearance, visible focus on **Status**, and one polite count announcement with a screen reader. Move focus to the first row and check that a redraw leaves it there. Navigate away and back, then reload and confirm **All statuses** each time. Repeat with Space from a populated filtered view. At a 320 CSS pixel viewport, verify both controls remain visible and operable when wrapped. |

The source review establishes the current behavior. The browser scenarios above are acceptance checks for the implementation at its exact PR commit.
