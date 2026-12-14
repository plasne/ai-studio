# Clear Work issue filters

Design for [issue #10](https://github.com/plasne/ai-studio/issues/10). Scope is the Repository issues panel in Work.

## Control and defaults

Use one native **Clear filters** button with the secondary button style and a visible focus indicator. Place it immediately after Label in the **Filter issues** group. Keep it alongside the selectors when space allows and let it wrap within the group on narrow screens. Keep the group above the results, including when the results say **No matching issues**.

Show the button whenever any filter differs from its default. Hide it and remove it from the tab order when all three are at their defaults. Tab order within the group is Repository → Status → Label → Clear filters when shown.

| Filter | Default |
| --- | --- |
| Repository | **All repositories**. |
| Status | **Open**. |
| Label | No selected labels. Remove every selected label chip and return the selector to its normal placeholder for the available labels. |

## Reset and results

- Activate with a click or tap, Enter, or Space. In one update, restore all three defaults and request the first page in place, using the restored values. Show **Loading issues…** while that request is pending.
- As the button disappears, immediately move focus to **Repository**, including while the request is pending. Preserve the operator's current focus when the results render. If the operator tabs away during loading, leave focus where they moved it.
- Render the refreshed rows when the response arrives. For a successful empty response, show **No open issues**. With active filters, a successful empty response still shows **No matching issues**. Continue to show the existing request and source error states when applicable.
- Announce the number of issues on the refreshed page once, through a persistent polite status region. Use **1 issue shown** or **N issues shown**, including **0 issues shown** for a successful empty response. Announce after the reset response renders and avoid repeating the count on later renders. Keep request failures on the existing error path.

## Review scenarios

| Issue criterion | Scenario and expected result |
| --- | --- |
| One action with or without matches | Vary Repository, Status, and Label individually and together. On both a populated list and a filtered zero-result view, find one **Clear filters** button by the controls. Check the same placement and order on a narrow screen. |
| Defaults and refresh | From a specific repository, Closed, and multiple labels, click once. All repositories, Open, and zero selected labels appear together. The first refreshed page uses those defaults. A successful empty response shows **No open issues**. |
| Keyboard and focus | From filtered zero results, Tab through the selectors to **Clear filters** and press Enter. Delay the response and verify visible focus on Repository immediately, with the button absent from the tab order. Repeat with Space. On one run, keep focus on Repository as results arrive. On another, Tab to Status while waiting and verify focus stays there. |
| Result announcement | With a screen reader and a delayed response, verify one count announcement when the refreshed results arrive. Repeat with zero results and check that a subsequent render does not repeat the count. |

The defaults, filter order, and current empty states were checked against the Work source. The scenarios above are for design review and future UI verification. [Work source](https://github.com/plasne/ai-studio/blob/90e563f6ed17c451e2e9af6174b1f7504f857c95/public/app.js#L285-L315) · [Defaults](https://github.com/plasne/ai-studio/blob/90e563f6ed17c451e2e9af6174b1f7504f857c95/public/app.js#L8) · [Issue response](https://github.com/plasne/ai-studio/blob/90e563f6ed17c451e2e9af6174b1f7504f857c95/Studio/IssueBrowser.cs#L85-L120)
