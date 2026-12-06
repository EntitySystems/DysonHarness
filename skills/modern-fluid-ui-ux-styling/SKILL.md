---
name: modern-fluid-ui-ux-styling
description: >-
  Modern and fluid UI/UX styling skill. A short, verifiable workflow for
  responsive, accessible native and web UI: start from user tasks and existing
  semantic tokens/components, then hierarchy and scaled typography, adaptive
  layout, color/contrast, touch/keyboard/focus/semantics, feedback states,
  restrained motion with reduced-motion behavior, performance/stability, and
  verification across sizes, themes and accessibility settings. Use when
  designing, styling, restyling or reviewing UI (Compose/Material 3, SwiftUI,
  Blazor/CSS/web), or when asked for modern, fluid, polished or accessible UI.
---

# Modern and fluid UI/UX styling skill.

Use this when building or reviewing UI. It is a workflow plus checklist, not a design system: **reuse the project's existing tokens and components first** (in this repo, see [docs/ui/README.md](../../docs/ui/README.md) and [rules/rules_ui_css.md](../../rules/rules_ui_css.md); new CSS goes in `<Component>.razor.css`, tokens/keyframes stay in `app.css`).

Labels used below:

- **Requirement** = a platform or standard rule (cite it; WCAG levels as stated by W3C).
- **Heuristic** = good practice from the sources or experience; adjust to the product.
- Never write "WCAG AA compliant" (or similar) in code, docs or reports unless the checks in [Verify](#8-verify-evidence-not-claims) were actually run. Say what was checked and what was not.

## 0. Workflow

1. **Task first.** Write the 1–3 user tasks the screen serves and the single primary action. Remove or demote everything that does not serve them.
2. **Inventory what exists.** Find the existing color/type/spacing/shape tokens and shared components. Extend them; add a new token only when no semantic role fits. Do not hard-code hex, px or font sizes in feature code.
3. **Sketch states**, not just the happy path: empty, loading, error, disabled, selected, focused, offline/long-text.
4. **Build small-to-large** (narrow first, then widen), then run [Verify](#8-verify-evidence-not-claims).

## 1. Hierarchy and typography

- Express hierarchy with a few steps of size, weight and color from a type scale; keep the relative hierarchy intact when users change text size (Apple: [Typography](https://developer.apple.com/design/human-interface-guidelines/typography)). Minimize typefaces.
- Use the platform's text roles rather than raw sizes: Material 3 has 15 styles (display/headline/title/body/label × large/medium/small) and products rarely need all of them; the Compose sample picks a reduced set ([M3 in Compose](https://developer.android.com/develop/ui/compose/designsystems/material3)). Apple provides built-in text styles with Dynamic Type.
- **Match the role to the content.** Display/large-title styles are for hero or one-off moments. Do **not** apply display typography to routine content such as Markdown/prose headings (`#`–`####`) inside messages, docs or lists: map them to a compact title/headline-to-body ladder so a heading is distinguishable by weight and modest size steps, not by being huge. (Heuristic, derived from the above: display styles are 36–57 sp in M3 defaults; body is 14–16 sp.)
- **Scale text.** Requirement: text must be resizable to 200% without loss of content or function ([WCAG 1.4.4, AA](https://www.w3.org/WAI/WCAG22/Understanding/resize-text.html)); Apple asks for at least 200% enlargement (140% on watchOS) ([HIG Accessibility](https://developer.apple.com/design/human-interface-guidelines/accessibility)). Use `sp` / text styles on Android, Dynamic Type on Apple, `rem`/`em` on web. Never size text in fixed `px`/`dp` containers that clip; allow wrapping and growth.
- **Content must survive user text-spacing overrides**: line height 1.5×, paragraph spacing 2×, letter spacing 0.12×, word spacing 0.16× the font size, with no clipped or overlapping content ([WCAG 1.4.12, AA](https://www.w3.org/WAI/WCAG22/Understanding/text-spacing.html)). These are test values, not values you must author.
- **Measure.** Heuristic: keep running prose to roughly 45–80 characters per line, left-aligned (not justified), with line spacing around 1.5 for long text. The only normative figure read is an AAA option: width ≤ 80 characters (40 CJK), no justification, line spacing ≥ 1.5 ([WCAG 1.4.8, AAA](https://www.w3.org/WAI/WCAG22/Understanding/visual-presentation.html)). Cap prose containers with `max-width` in `ch`; let tables and code scroll in their own container.
- Apple heuristics worth keeping: avoid Ultralight/Thin/Light weights, avoid tight leading for 3+ lines, minimize truncation at large sizes and prefer a stacked layout at accessibility sizes ([Typography](https://developer.apple.com/design/human-interface-guidelines/typography)).

## 2. Adaptive, resizable layout

- Drive layout from the **available window/container size**, not device type or orientation. Android: do not use "is it a tablet" checks; the class can change at runtime with split-screen, desktop windows, rotation and folding ([window size classes](https://developer.android.com/develop/ui/compose/layouts/adaptive/use-window-size-classes), [support different display sizes](https://developer.android.com/develop/ui/compose/layouts/adaptive/support-different-display-sizes)).
- Android width classes (as published): compact < 600 dp, medium 600–<840 dp, expanded 840–<1200 dp, large 1200–<1600 dp, extra-large ≥ 1600 dp (large/extra-large require `supportLargeAndXLargeWidth = true`). Height classes: compact < 480 dp, medium 480–<900 dp, expanded ≥ 900 dp. Use them for **high-level** layout choices (single pane vs. list-detail), compute once and pass down as state; reusable composables should use modifiers/`BoxWithConstraints` rather than reading global window metrics. Hoist UI state so it survives resize and fold changes.
- Navigation by size (M3 guidance): `NavigationBar` for compact (≤ 5 destinations), `NavigationRail` for medium/phones in landscape, drawer for larger ([M3 in Compose](https://developer.android.com/develop/ui/compose/designsystems/material3)).
- Web: use fluid units, `min()/max()/clamp()`, intrinsic grid/flex and container queries over fixed breakpoints where possible (heuristic). Requirement: content reflows without two-dimensional scrolling at a 320 CSS px width, except content that needs 2D layout such as data tables and maps ([WCAG 1.4.10, AA](https://www.w3.org/WAI/WCAG22/Understanding/reflow.html)). Do not disable pinch-zoom.
- Reserve space for async content (images, embeds, skeletons) so nothing jumps; see [section 7](#7-performance-and-stability).
- Do not rely on sticky headers/footers/banners that can fully cover the focused element; use `scroll-padding` ([WCAG 2.4.11, AA](https://www.w3.org/WAI/WCAG22/Understanding/focus-not-obscured-minimum.html)).

## 3. Color, contrast and themes

- Use **semantic roles**, not literals: Material 3 `colorScheme` roles (`primary`/`onPrimary`, `surface`/`onSurface`, containers, etc.) and the project's CSS custom properties. Always pair a role with its `on*` counterpart; mismatched pairs such as `tertiaryContainer` with `primaryContainer` content give poor contrast ([M3 in Compose](https://developer.android.com/develop/ui/compose/designsystems/material3)).
- Support light and dark via the system setting. Dynamic color needs Android 12+ and needs a fallback scheme ([M3 in Compose](https://developer.android.com/develop/ui/compose/designsystems/material3)). Check contrast in **both** appearances (Apple: [HIG Accessibility](https://developer.apple.com/design/human-interface-guidelines/accessibility)).
- Requirement (WCAG): text contrast ≥ 4.5:1, or ≥ 3:1 for large text (≥ 18 pt, or ≥ 14 pt bold); thresholds are not rounded ([WCAG 1.4.3, AA](https://www.w3.org/WAI/WCAG22/Understanding/contrast-minimum.html)). Placeholder and hover/focus text count. Inactive (disabled) controls are exempt. Android guidance states the same ratios in sp: text under 18 sp, or bold under 14 sp, needs 4.5:1, other text 3:1 ([Android accessibility](https://developer.android.com/guide/topics/ui/accessibility/apps)).
- Requirement: UI component boundaries/states and meaningful graphics need ≥ 3:1 against adjacent colors, including custom focus indicators ([WCAG 1.4.11, AA](https://www.w3.org/WAI/WCAG22/Understanding/non-text-contrast.html)).
- Requirement: color is never the only signal; add an icon, shape, text or pattern for errors, status, selection and chart series ([WCAG 1.4.1, A](https://www.w3.org/WAI/WCAG22/Understanding/use-of-color.html); [Android principles](https://developer.android.com/guide/topics/ui/accessibility/principles); [Apple HIG](https://developer.apple.com/design/human-interface-guidelines/accessibility)).
- Apple: prefer system colors; they adapt to Increase Contrast and Dark Mode. Offer a higher-contrast variant when your custom colors fall short.
- Elevation and depth: M3 uses tonal color overlays plus shadow (`Surface` tonal/shadow elevation). Heuristic: prefer surface-tone steps and borders over heavy shadows or blur, and make sure translucent layers still meet contrast.

## 4. Touch, pointer, keyboard, focus and semantics

- **Target size.** Android guidance (not a W3C requirement): every interactive element should have a touch target of at least **48 × 48 dp**; keep a smaller visual with `minimumInteractiveComponentSize()` (place it before size modifiers) ([Android accessibility](https://developer.android.com/guide/topics/ui/accessibility/apps), [API defaults](https://developer.android.com/develop/ui/compose/accessibility/api-defaults)). Apple guidance (iOS/iPadOS): default 44 × 44 pt, minimum 28 × 28 pt, about 12 pt padding around bezeled and 24 pt around unbezeled elements ([HIG Accessibility](https://developer.apple.com/design/human-interface-guidelines/accessibility)). Web requirement: pointer targets ≥ 24 × 24 CSS px unless the spacing, equivalent, inline, user-agent or essential exception applies ([WCAG 2.5.8, AA](https://www.w3.org/WAI/WCAG22/Understanding/target-size-minimum.html)). Heuristic: use 44–48 px for touch-primary controls; 24 px is a floor, not a target.
- **Keyboard.** Requirement: all functionality operable by keyboard, with no timing-dependent keystrokes ([WCAG 2.1.1, A](https://www.w3.org/WAI/WCAG22/Understanding/keyboard.html)). Prefer native controls (`button`, `a`, `input`, `dialog`) over `div` + handlers. Keep DOM order equal to visual and logical order. Do not override system shortcuts (Apple HIG). Give every gesture (swipe, drag, long-press) a visible alternative button or an accessibility action ([Android principles](https://developer.android.com/guide/topics/ui/accessibility/principles)).
- **Focus.** Requirement: a visible keyboard focus indicator ([WCAG 2.4.7, AA](https://www.w3.org/WAI/WCAG22/Understanding/focus-visible.html)); never `outline: none` without a replacement, use `:focus-visible`, and give a custom indicator ≥ 3:1 contrast. The focused control must not be fully hidden by sticky or overlaid content (2.4.11). Move focus into dialogs, trap it while modal, and return it on close.
- **Semantics (Requirement: name, role, value exposed, WCAG 4.1.2, A).** Android Compose: label icons with `contentDescription` (null only for decorative), describe purpose not type ("Submit", not "Submit button"), make list item labels unique, mark headings with `semantics { heading() }`, merge related content, and set `Role`/`stateDescription` on custom components ([Android principles](https://developer.android.com/guide/topics/ui/accessibility/principles), [apps](https://developer.android.com/guide/topics/ui/accessibility/apps)). Web: native element first; ARIA only to fill gaps; labels via `<label>`/`aria-label`.
- **Status messages.** Requirement: results, progress and errors that appear without taking focus are exposed programmatically, e.g. `role="status"` for results and `role="alert"` for errors ([WCAG 4.1.3, AA](https://www.w3.org/WAI/WCAG22/Understanding/status-messages.html)). Do not over-announce; live regions that chatter make an app worse.
- Support pointer, touch, keyboard and assistive tech without separate code paths for correctness. Hover must never be the only way to reveal an action.

## 5. Feedback and state design

- Every interactive element has distinguishable **default, hover, focus-visible, pressed, selected, disabled** states built from tokens, and non-color cues for selected/error.
- Respond immediately (pressed state in the same frame), then show progress. For waits, prefer skeletons or inline progress that reserve the final size over spinners that shift layout. After an action that triggers a slow request, reserve space and show a loading indicator ([web.dev CLS](https://web.dev/articles/cls)).
- Errors say what happened and how to fix it, next to the field; keep user input. Confirm destructive or hard-to-recover actions, or offer undo (Apple Assistive Access guidance suggests confirming twice; undo is a heuristic alternative).
- Empty states explain the next action. Disabled controls remain readable and, where useful, explain why.
- Avoid time-boxed auto-dismissing UI for important messages; prefer explicit dismissal (Apple HIG Accessibility, Cognitive).

## 6. Motion: restrained, purposeful, optional

- Purpose: motion conveys status, feedback or spatial continuity. "Don't add motion for the sake of adding motion"; never make it the only way to communicate; keep feedback brief, make it cancelable (do not make users wait), and avoid animating frequent interactions ([Apple HIG Motion](https://developer.apple.com/design/human-interface-guidelines/motion)).
- Heuristic budget: short transitions (roughly 100–300 ms), ease-out for entering, nothing looping or auto-starting without need. These numbers are a team heuristic, not from the sources read.
- **Reduced motion.** WCAG 2.3.3 is Level AAA (beyond AA), but honoring the OS setting is cheap and Apple asks for it, so treat it as expected. Provide a way to turn off non-essential motion, or honor the OS setting ([WCAG 2.3.3, AAA](https://www.w3.org/WAI/WCAG22/Understanding/animation-from-interactions.html); technique C39 `prefers-reduced-motion`; [MDN](https://developer.mozilla.org/en-US/docs/Web/CSS/Reference/At-rules/@media/prefers-reduced-motion), page body not read in this research). Under reduce: replace slide/zoom/parallax with fades or instant changes, stop autoplay and looping, reduce bounce (Apple HIG Accessibility, Cognitive). Auto-starting motion lasting over 5 s needs pause/stop/hide (WCAG 2.2.2, A).
  ```css
  @media (prefers-reduced-motion: reduce) {
    *, *::before, *::after { animation-duration: 0.01ms !important; animation-iteration-count: 1 !important; transition-duration: 0.01ms !important; scroll-behavior: auto !important; }
  }
  ```
  (Heuristic blanket reset; prefer targeted rules per component and keep essential state changes visible. In this repo `app.css` already has the global reduced-motion rule, with spinner carve-outs, and `dysonUi.prefersReducedMotion` for JS-driven motion: reuse them, do not add another; see the Motion section of [docs/ui/README.md](../../docs/ui/README.md).)
- Android: Compose animation APIs (`AnimatedVisibility`, `animateContentSize`, `animate*AsState`, `Transition`) are listed in the [animation overview](https://developer.android.com/develop/ui/compose/animation/introduction); that page does not cover reduced-motion. Check the platform animation-scale/remove-animations setting yourself; no Android source on it was read here.
- Animate `transform` and `opacity`, not layout properties (`width`, `height`, `top`, `left`); this avoids layout shift ([web.dev CLS](https://web.dev/articles/cls)).
- Material 3 motion pages (m3.material.io) are JavaScript-rendered and were **not** read; do not cite specific M3 easing/duration tokens from this skill.

## 7. Performance and stability

- Stable layout: set `width`/`height` or `aspect-ratio` on media, reserve space for async and third-party content, never inject content above existing content unless the user triggered it. CLS "good" is ≤ 0.1 at the 75th percentile ([web.dev CLS](https://web.dev/articles/cls)). Measure with `web-vitals` (field) and Lighthouse/DevTools (lab; load only).
- Jetpack Compose: measure in **release** builds with R8, use Baseline Profiles, give lazy lists stable `key` and `contentType`, defer state reads (lambda modifiers), use `derivedStateOf` for fast-changing state, avoid backwards writes ([Compose performance](https://developer.android.com/develop/ui/compose/performance)).
- Blazor/web (repo): do not run or await blocking work on the circuit without a thread-pool hop ([rules/rules_blazor_circuit.md](../../rules/rules_blazor_circuit.md)); virtualize or cap long lists; avoid re-rendering large Markdown on every token if only the tail changed (heuristic).
- Keep frames smooth: no layout thrash in scroll/resize handlers; no animation of expensive properties. Apple notes aiming for consistent 30–60 fps for games ([HIG Motion](https://developer.apple.com/design/human-interface-guidelines/motion)); treat 60 fps as a UI heuristic.

## 8. Verify (evidence, not claims)

Run what applies and record **what was run, on what, and the result**. Anything not run is "not verified".

| Check | How |
| ----- | --- |
| Sizes | Narrow (≈ 320 CSS px / compact), medium, expanded/desktop; resize live; split-screen/fold on Android; web at 400% zoom for reflow (1.4.10). No clipped or overlapping content, no 2D scroll for prose. |
| Text scaling | Android font scale at largest; iOS Larger Text incl. Accessibility sizes; web 200% zoom and the text-spacing overrides in section 1. Check truncation and stacked layouts. |
| Themes | Light, dark, and high-contrast/Increase Contrast where supported; dynamic color on and off (Android 12+). |
| Contrast | Measure text (4.5:1 / 3:1) and non-text/focus (3:1) pairs with a checker or Accessibility Scanner/Accessibility Inspector; test disabled, hover, focus and placeholder states. |
| Keyboard/focus | Tab/Shift+Tab through every flow; visible focus everywhere; Esc closes overlays; focus returns; nothing hidden under sticky UI. Apple: Full Keyboard Access. |
| Screen reader | TalkBack, VoiceOver or NVDA/Narrator on the main task: names, roles, states, headings, announcements for status/errors. |
| Automated | Compose accessibility checks (`enableAccessibilityChecks()`, Compose 1.8+; checks labels, contrast, touch size, traversal order) ([testing](https://developer.android.com/develop/ui/compose/accessibility/testing)); axe/Lighthouse for web. Automated tools are partial; they do not replace manual passes. |
| Motion | Toggle OS reduce-motion; confirm no non-essential movement and no lost information. |
| Performance | Release build profile/jank check; web CLS/INP via field or lab tools; no layout shift on load or state change. |

Report format: list checks run, devices/browsers/themes, defects fixed, and explicit gaps (for example "Not verified: VoiceOver, high-contrast mode"). Do not state "accessible" or "WCAG 2.2 AA conformant" from this checklist alone; conformance needs a full assessment of the relevant pages or flows.

## Source status (research of 2026-12-06)

Read in the extracted relevant part, via the pages' plain-markdown alternates (`.md.txt` / `.md`) where the HTML was a JavaScript shell or truncated (primary, official; the links below are the canonical pages): [M3 in Compose](https://developer.android.com/develop/ui/compose/designsystems/material3); [window size classes](https://developer.android.com/develop/ui/compose/layouts/adaptive/use-window-size-classes); [support different display sizes](https://developer.android.com/develop/ui/compose/layouts/adaptive/support-different-display-sizes); Android accessibility [principles](https://developer.android.com/guide/topics/ui/accessibility/principles), [apps](https://developer.android.com/guide/topics/ui/accessibility/apps), [API defaults](https://developer.android.com/develop/ui/compose/accessibility/api-defaults), [testing](https://developer.android.com/develop/ui/compose/accessibility/testing); [Compose performance](https://developer.android.com/develop/ui/compose/performance); [animation overview](https://developer.android.com/develop/ui/compose/animation/introduction); Apple HIG [Accessibility](https://developer.apple.com/design/human-interface-guidelines/accessibility), [Motion](https://developer.apple.com/design/human-interface-guidelines/motion), [Typography](https://developer.apple.com/design/human-interface-guidelines/typography) (Markdown alternates); W3C WCAG 2.2 Understanding pages (WCAG 2.2.2 and 4.1.2 are cited from general knowledge of the spec, not from a page read here) for 1.4.1, 1.4.3, 1.4.4, 1.4.8, 1.4.10, 1.4.11, 1.4.12, 2.1.1, 2.3.3, 2.4.7, 2.4.11, 2.5.8, 4.1.3 ([spec](https://www.w3.org/TR/WCAG22/)); [web.dev CLS](https://web.dev/articles/cls).

Not usable / not read (do not treat as verified): m3.material.io motion and color-contrast pages (JavaScript shell); the W3C Media Queries 5 `prefers-reduced-motion` text and the MDN page body (truncated; only the feature's existence and the WCAG C39 technique were confirmed); web.dev INP; Apple HIG VoiceOver and Dynamic Type "Supporting" sections beyond the Typography page; any Android reduced-motion/animation-scale page. Numeric values in the "Heuristic" labels (motion durations, 45–80 characters, 44–48 px) are not from those sources.
