---
name: dyson-a2ui
description: >-
  Dyson A2UI v1.0 for the Meta Agent: when to call RenderA2ui, the JSON
  envelope, the Dyson kit, bindings, question forwarding (questionId),
  QuestionSlot embedding and ActionButton actions. Meta Agent sessions only.
---

# Dyson A2UI (RenderA2ui)

## 1. When to use it

- Use `RenderA2ui` often: whenever a component would clarify or structure what you show (status of several drones, a plan summary with links, a comparison, a checklist, a form).
- Use plain `PostConversationMessage` for a single sentence or small talk.
- Users prefer to see, not read. When a file or URL exists, embed it (`Image` path, one `ImageGallery` for 2+ images, `AudioPlayer`, `LocalVideo`, `Model3D`, `DirectoryView` for a folder). Draw data as a `Chart`, `TreeDiagram` or `SubagentTasks` instead of describing it in text.
- Use `PostUserQuestion` for a question. The host already draws its card as A2UI.
- With a surface, put the actions in the surface as `ActionButton`s (section 6c), not in PostConversationMessage `actions`.

## 2. Envelope

`messages` is a JSON array (1..20). Each item is `{"version":"1.0", <one key>}`. The key is one of `createSurface`, `updateComponents`, `updateDataModel`, `deleteSurface`. JSON only: no markdown, HTML or code fences. All messages in one call target the same `surfaceId`; one call is all-or-nothing.

## 3. Surface model

- Stable UAX#31 `surfaceId` (e.g. `deploy_form`; no `dyson_` prefix).
- `createSurface {surfaceId, catalogId?, components, dataModel?}` once; exactly one `"id":"root"`, every child id must exist.
- Then `updateComponents {surfaceId, components}` (same id replaces) / `updateDataModel {surfaceId, path?, value}` (RFC 6901, default `/`; `null` deletes). Re-create is `INTEGRITY_ERROR`; `deleteSurface {surfaceId}` drops it.
- No surface-count limit: you never need to delete surfaces to make room. The chat shows only the newest 50 surfaces per session (by creation order; an update does not reorder). Older ones silently stop rendering while their message text stays; updating one still succeeds but returns `"rendered":false` (the user will not see it), so re-create important content under a new `surfaceId` instead. Except the HUD (§6b5), which never ages out.
- `ActualizeA2UISurface {surfaceId, message?}` moves an existing surface (current state) to the bottom of the chat as the newest message, and it renders again even if it had aged out. Use it when a surface the user needs has scrolled far up, instead of re-creating it. Not for the HUD.
- `ActionButton` / `QuestionSlot` / `LocalVideo` / `Model3D` / `DirectoryView` / `PipelineRun` / `SubagentTasks` / `TreeDiagram` are Dyson catalog components. They work with `catalogId` omitted (or set to `a2ui://dyson/catalogs/v1/catalog.json`). Only an explicit basic surface `catalogId` or component `"@catalogId"` rejects them. No component needs `@catalogId`.
- The CopilotKit playground id `https://copilotkit.ai/a2ui/catalogs/playground/v1` is accepted as an alias of the Dyson catalog.
- Prefer omitting `catalogId` (default: the Dyson catalog). An explicit `catalogId` / `"@catalogId"` must be one of these full literals: `a2ui://dyson/catalogs/v1/catalog.json` (Dyson), `https://a2ui.org/specification/v1_0/catalogs/basic/catalog.json` (basic), or the playground id above. Shorthands such as `"dyson"` or `"basic"` are `VALIDATION_FAILED`.

## 4. Kit

Required props in **bold**. Full props per component: [reference.md](reference.md) (built in: `LoadSkill("dyson-a2ui-reference", loadIndexOnly:true)`). An unknown-prop error lists the accepted props.

| Group | Components (required props) |
|---|---|
| Layout | `Row`/`Column`/`List` (**children**; justify, align, gap/padding 0..12), `Card` (child or children), `Divider`, `Box` (**children**; direction), `Grid` (**children**; columns 1..12 or minChildWidth), `GridItem`/`FlowItem` (span), `Flow`, `Carousel` (**children**), `CarouselItem`, `Spacer`, `Tabs` (**tabs** [{title, child}]), `Section` (**title**, **children**), `Accordion` (**items** [{title, text?, child?}]) |
| Text | `Text` (**text**; variant caption/body/h1..h5), `Title`, `Heading` (**text**; level, eyebrow, subtitle), `Caption`, `Label`, `Bold`, `Italic`, `Underline`, `Strikethrough`, `Badge`, `Blockquote`/`Quote`, `Code`/`CodeBlock` (code), `Kbd` (**keys**), `Markdown` (text; links inert, images as alt text), `Math` (TeX source shown), `ShimmerText`, `Link` (**text**, **href**), `Tooltip` (**child**, text) |
| Inputs | `Button` (**child**, **action**), `TextField`, `TextArea`, `CheckBox`, `ChoicePicker`, `Select`/`RadioGroup`/`SegmentedControl` (**options**, **value**), `Radio` (**label**, **value**, **option**), `Slider` (**value**; min/max/step), `DateTimeInput` (**value**), `Pressable` (**child**, **action**), `Form` (**children**); `checks` = `@checks` |
| Data | `ListItem` (**label**), `Table` (columns + rows, or TableSection/TableRow/TableCell children), `DataTable` (**columns** [{key, label, format?}], **rows**), `ComparisonTable` (**options**, **rows** [{feature, values}]), `Stat` (**label**, **value**; delta, trend, tone), `StatGroup` (**items**), `KeyValueList`/`Timeline` (**items**), `Progress`/`RadialProgress`/`Rating`/`Gauge` (**value**), `TagList` (**tags**), `Avatar` (**name**), `AvatarGroup` (**people**), `Agenda` (**days**), `Map` (**markers** [{label, lat, lng}]) |
| Charts | `Chart` (**data**; chartType, xKey, series), `BarChart`, `LineChart`, `AreaChart`, `PieChart`, `Sparkline` (**data**) — section 4b |
| Media | `Image` (exactly one of **url** / **path**; height 120..800; title band; 2+ images → one ImageGallery, never several Image components), `Icon` (**name**), `Favicon`, `Video`/`VideoEmbed` (**url**), `AudioPlayer` (exactly one of **url** / **path**; section 6b2d), `ImageGallery` (**images**: url or path, ordered, ≤ 50; title, height; 2+ images → one ImageGallery, never several Image components; section 6b2c2), `ImageGrid` (images; placeholders only), `CarouselMediaItem`, `LinkCard` (**url**, **title**), `Citation`, `EntityCard` (**title**) — section 4c |
| Overlay | `Popover` (children = [PopoverTrigger, PopoverContent]), `Modal` (**trigger**, **content**), `FlashcardFlip` (**front**, **back**), `PulseIndicator` |
| Dyson | `ActionButton` (**label**, **func**), `QuestionSlot` (**questionId**), `LocalVideo` (**path**; title), `Model3D` (**path**; title, height 160..800), `DirectoryView` (**path** folder; title, height 120..800), `PipelineRun` (exactly one of **runId** integer = the whole run with its jobs, or **jobIds** 1..30 integers = only those jobs; get ids from `ListPipelineRuns`, the host fills in the rest), `SubagentTasks` (**agentId** integer = a drone/explore/review's agentId; the host fills the title, the X/N todo pill and the running state, live), `TreeDiagram` (**nodes** nested `{id, title, text?, tags?[{label, color red|green|accent}], children?}`; flow vertical|horizontal; title) |

`weight` on direct children of Row/Column/Box/GridItem; `@accessibility` on any component. Parent rules: GridItem under Grid, FlowItem under Flow, CarouselItem under Carousel, TableRow under Table/TableSection, TableCell under TableRow. `Pressable`, like `Button`, needs a question-bound surface.

Rejected: `Svg`, `HtmlView`, Icon `svgPath` (no model markup), `Treemap`, `SankeyChart`, Button/Pressable `href` (use Link), `onVisible`/`onClick`/`onAction`, `functionCall`. Not yet: `FollowUp` (use PostUserQuestion choices), `ScatterChart`, `Heatmap`, `RadarChart`, `CandlestickChart`, `ListItem.action`.

## 4b. Charts

- Inline SVG drawn by Dyson. `chartType` bar/line/area/pie/donut; `BarChart`, `LineChart`, `AreaChart`, `PieChart`, `Sparkline` are the same with a fixed kind; `Gauge {value, min, max}`.
- Standard shape: `data` = flat objects, `xKey` = category field (default: the first text field), `series` = field names or `{key, label}` (default: every numeric field except `xKey`). Pie/donut read `xKey` (label) and the first series (or the first numeric field).
- Playground shape: `data` = `[{x, y, series?}]`; pie: `[{label, value}]`. A duplicate category + series keeps the last value.
- Options: `stacked`, `layout` horizontal, `showDots`, `format` number/currency/percent/compact (percent values are shown as given: `50` is `50%`, `0.5` is `0.5%`, never scaled), `unit`, `title`, `subtitle`, `showLegend`. `height` 120..480 sizes bar/line/area only; pie/donut/Sparkline keep their fixed size (the prop is accepted, not applied). `Gauge` takes no `height`/`showLegend`.
- `PieChart`/`Chart` with a numeric `innerRadius` > 0 draws a donut (the value is not a radius; any positive number is the same ring). Gaps (missing/NaN values) break a line/area and a lone point is drawn as a dot; Sparkline has a text summary for screen readers.
- Gauge: the arc is clamped to min..max, the centre text shows the raw value. `max <= min` (or non-finite) falls back to a range of `min`..`min + 1`.
- Caps: 8 series, 500 points per series, 2000 in total, 24 slices. Literal `data` is rejected when it would plot more points than that (counted per plotted field: selected series only, a numeric `xKey` is not a point). Bound data (`{"@path"}`) and a bound `series` are never rejected: the render truncates and says what was cut. Pie slices past 24 are rejected when literal. Non-finite values (pie: also zero/negative) are skipped with an "ignored" note. Summarise: keep it to about 300 points.

## 4c. Links and media

- `Link.href`, `LinkCard.url`, `Citation.url`, `EntityCard.href`/`actions[].href`, `Video`/`AudioPlayer`/`VideoEmbed.url`: literal `http(s)` URL (becomes `open_url:`) or `open_plan:`/`open_scratch:`/`open_file:`/`open_folder:`. They count toward the 8 actions per surface with ActionButtons (a PipelineRun counts 1).
- Remote media URLs (`Image.url`, `Avatar.image`, `ImageGrid`) are validated but never loaded: a placeholder with the alt/caption text, initials for Avatar. `ImageGallery` url images load only after one click per gallery (section 6b2c2). `Video` and `VideoEmbed` render as link cards; `AudioPlayer` plays (section 6b2d). `Image.path` shows a work-directory png/jpg/gif/webp/bmp ≤ 20 MB with an expand-to-modal button (section 6b2c). Nothing in a surface fetches from the network on its own: an `AudioPlayer` url loads only after the user presses play, and an `ImageGallery`'s remote urls only after the user presses "Load N remote images".

Dashboard example:

```json
{"messages":[{"version":"1.0","createSurface":{"surfaceId":"revenue","components":[
{"id":"root","component":"Column","gap":4,"children":["head","kpis","trend","channels"]},
{"id":"head","component":"Heading","text":"Revenue","eyebrow":"Q4","subtitle":"Billing data"},
{"id":"kpis","component":"Grid","columns":3,"gap":4,"children":["mrr","churn","arpu"]},
{"id":"mrr","component":"Stat","label":"MRR","value":"$12k","delta":"+4%","trend":"up","tone":"positive"},
{"id":"churn","component":"Stat","label":"Churn","value":"1.2%","trend":"down","tone":"warning"},
{"id":"arpu","component":"Stat","label":"ARPU","value":"$48"},
{"id":"trend","component":"Chart","chartType":"area","xKey":"month","series":["web","ads"],"stacked":true,"format":"currency","data":[{"month":"Oct","web":7,"ads":3},{"month":"Nov","web":8,"ads":4}]},
{"id":"channels","component":"Table","columns":["Channel",{"label":"Share","align":"end"}],"rows":[["Web","62%"],["Ads","38%"]]}]}}]}
```

## 5. Bindings

- `{"@path":"/abs"}`; templates `{"componentId":"tpl","path":"/items"}` use relative paths (`{"@path":"name"}`).
- Inputs write their `value` path locally; data reaches you only through a Button action.
- Functions: `formatString` (`${/path}` placeholders only), `required`, `length` (`min`/`max`), `email`, `not`, as `{"@call":"required","args":{"value":{"@path":"/sel"}}}`.
- `"@checks":[{"condition":<call>,"message":"Pick one."}]` (max 8). A failing check disables a Button.

## 6. Question forwarding (questionId)

1. `PostUserQuestion` (its `choices` are the canonical values) → `questionId`.
2. `RenderA2ui` with `questionId` and a form. The submit Button `action.event.context` carries `selected` (string or list, equal to choices) and optional `custom` (string). Other keys become JSON custom text when custom answers are allowed.
3. End the turn. The answer arrives as the usual question-answer prompt.

The host draws every question as an A2UI card (desktop and phones). A `questionId` form replaces that card in the chat. The question stays in Questions and notifications, and an answer from either place closes it everywhere.

Button `action` needs a question-bound surface. Example (choices `["staging","prod"]`, custom allowed):

```json
{"questionId":"3f2b8c1e-0d4a-4c5e-9a7b-1e2f3a4b5c6d","messages":[{"version":"1.0","createSurface":{"surfaceId":"deploy_form","components":[
{"id":"root","component":"Column","children":["target","note","submit"]},
{"id":"target","component":"ChoicePicker","label":"Target","variant":"mutuallyExclusive","options":[{"label":"Staging","value":"staging"},{"label":"Production","value":"prod"}],"value":{"@path":"/sel"}},
{"id":"note","component":"TextField","label":"Notes","variant":"longText","value":{"@path":"/note"}},
{"id":"submit","component":"Button","variant":"primary","child":"submit_label","action":{"event":{"name":"answer","context":{"selected":{"@path":"/sel"},"custom":{"@path":"/note"}}}},"@checks":[{"condition":{"@call":"required","args":{"value":{"@path":"/sel"}}},"message":"Pick a target."}]},
{"id":"submit_label","component":"Text","text":"Deploy"}],
"dataModel":{"sel":[],"note":""}}}]}
```

## 6b. Embedding a question (QuestionSlot)

The host draws every question as an A2UI card; rebuild it only for a different form (section 6). To place it in your layout, `PostUserQuestion`, then `RenderA2ui` without `questionId`:

```json
{"messages":[{"version":"1.0","createSurface":{"surfaceId":"review","components":[
{"id":"root","component":"Column","children":["intro","q"]},
{"id":"intro","component":"Text","text":"Review done. One decision left:"},
{"id":"q","component":"QuestionSlot","@catalogId":"a2ui://dyson/catalogs/v1/catalog.json","questionId":"3f2b8c1e-0d4a-4c5e-9a7b-1e2f3a4b5c6d"}]}}]}
```

`questionId` is the literal id (no `@path`), one embed per question. Unknown, closed or SecureData ids and duplicates (same surface or another) are `VALIDATION_FAILED`. The standalone card hides while embedded.

## 6b2. Local video (LocalVideo)

A card for a video file in the work directory: title, first-frame thumbnail, duration pill. A click opens the file viewer's video player. Formats are the file viewer's (`mp4`, `m4v`, `webm`, `mov`, `mkv`). Not for URLs, YouTube or Vimeo. A rooted or `..` path is `VALIDATION_FAILED`; a missing or unsupported file renders as card text.

```json
{"id":"demo","component":"LocalVideo","@catalogId":"a2ui://dyson/catalogs/v1/catalog.json","path":"media/demo.mp4","title":"Login flow demo"}
```

## 6b2b. 3D model (Model3D)

An inline three.js viewer for a `.glb` or `.fbx` file in the work directory: drag to rotate, full width of its parent, `height` 160..800 px (default 320). The expand icon opens a large view with zoom, pan and temperature / intensity light sliders (the inline view keeps its default light). Soft light from every direction, transparent background, no environment. Same path rules as LocalVideo: a rooted or `..` path is `VALIDATION_FAILED`; a missing, unsupported (`.gltf`, `.obj`), over 64 MB or over 2,000,000-triangle model renders as card text. Draco / Meshopt / KTX2-compressed GLBs and FBX external textures are not supported; animations are not played. At most 8 inline viewers per page.

```json
{"id":"chair","component":"Model3D","@catalogId":"a2ui://dyson/catalogs/v1/catalog.json","path":"models/chair.glb","title":"Chair","height":360}
```

## 6b2c. Local image (Image.path)

2+ images → one ImageGallery, never several Image components (section 6b2c2). `Image` takes exactly one of `url` (remote, placeholder only, never loaded) or `path` (a file in the work directory, shown). Formats: png, jpg/jpeg, gif, webp, bmp, at most 20 MB (no svg, tiff, ico). Width is 100% of the parent; `height` 120..800 px sets the box (default by `variant`: small 120, medium 240, header 200, large 400); the image is fitted, not cropped. A click anywhere on the image opens it large in a modal (an expand icon hints it; inside a `Button` the image stays plain; Esc, × or a click outside closes; the modal can open the file viewer and zooms as in section 6b2c2). `title` is a single-line band over the bottom of the image (max 200 chars, longer is cut with …; the tooltip shows the full text; blank = no band), separate from `caption`, which shows under the image. Alt text is the first of `alt`, `description`, `fallback`, `title`, else the file name. Same path rules as LocalVideo: a rooted or `..` path is `VALIDATION_FAILED`; a missing, unsupported or oversized file renders as card text. To show a web image, download it into the work directory first.

```json
{"id":"shot","component":"Image","path":"docs/img/login.png","alt":"Login screen","caption":"After the fix","height":360}
```

## 6b2c2. Image gallery (ImageGallery)

2+ images → one ImageGallery, never several Image components. A carousel of ordered images, one slide at a time, with prev/next, an "n / N" counter and the caption under the slide.

- `images` (alias `items`), at most 50, order kept, url and path can mix. Each item is a string (`http(s)://` is a url, anything else a work-relative path) or an object with exactly one of `url` / `path` plus `alt`, `caption`, `title`, `description`. Both `url` and `path`, a non-http(s) url, a blank path or more than 50 items is `VALIDATION_FAILED` at that item. `images: []` shows "No images".
- Gallery `title` is a heading above the slide; `height` 120..800 px (default 320, images fitted, not cropped). `columns` is accepted and ignored.
- Item `title` is a single-line band over the bottom of the image (max 200 chars, longer is cut with …; blank = no band; the tooltip shows the full text), separate from `caption` (under the image). Accessible name: `alt`, `description`, `title`, then the file name or host.
- Path images use the `Image.path` rules (png, jpg/jpeg, gif, webp, bmp, ≤ 20 MB; a rooted or `..` path is `VALIDATION_FAILED`). A missing, unsupported or oversized file, or a url that fails to load, is text on that slide only; the rest work.
- Remote url images never load on their own: the gallery shows "Load N remote images (host, +N hosts)"; one click loads every allowed url in that gallery (asked again after a reload). A localhost, private-range IP, single-label or `.local` host, or a url with credentials never loads (slide text). To keep a web image, download it into the work directory and use its path.
- A click on the image opens a modal on that slide: thumbnail strip, prev/next (wraps), Left/Right/Home/End, a zoom slider 100–500% (`+` / `-` / `0` keys, double-click toggles 200%), drag to pan when zoomed (arrow keys pan after clicking the image), Esc, × or a click outside closes. Path slides offer "Open in file viewer". Inside a `Button` the gallery shows the plain current image.
- The gallery counts 0 toward the 8 actions per surface.

```json
{"id":"shots","component":"ImageGallery","title":"Before / after","height":320,"images":[
"docs/img/before.png",
{"path":"docs/img/after.png","title":"After the fix","caption":"Login screen","alt":"Fixed login"},
{"url":"https://example.com/ref.jpg","caption":"Reference"}]}
```

## 6b2d. Audio (AudioPlayer)

`AudioPlayer` takes exactly one of `path` (a work-directory file: mp3, m4a, aac, wav, ogg, opus, flac, weba; at most 500 MB) or `url` (http/https; loaded only when the user presses play; a localhost, private-range IP, single-label or `.local` host, or a url with credentials, stays a link card). It is a full-width compact bar (play/pause, seek, time, mute/volume) with an optional `title` and `caption`, and works in Row, Grid, Card, Tabs and Carousel. Only one player plays at a time. Same path rules as LocalVideo: a rooted or `..` path is `VALIDATION_FAILED`; a missing, unsupported or oversized file renders as card text. Both or neither of `url` / `path` is `VALIDATION_FAILED`. A file that cannot be decoded shows an error with "Open in file viewer" (path) or "Open link" (url).

```json
{"id":"clip","component":"AudioPlayer","path":"media/standup.mp3","title":"Stand-up recording","caption":"Nov 23"}
{"id":"pod","component":"AudioPlayer","url":"https://example.com/ep1.mp3","title":"Episode 1"}
```

## 6b2e. Folder (DirectoryView)

A card for a folder in the work directory: folder name and path, the first entries (folders first, then by name; as many as fit `height`) and "+N more". `path` is a literal work-relative folder (`.` is the work root); `title` defaults to the folder name; `height` 120..800 px (default 240). The expand icon opens a navigable modal (open subfolders, Up, breadcrumb, sort by name / size / modified, refresh). A file opens in the Dyson file viewer; "Open in Explorer" opens the folder in the OS file manager. A rooted or `..` path, or one that escapes the work directory, is `VALIDATION_FAILED`; a missing folder, a file, or an unreadable folder renders as card text. Links that leave the work directory are shown blocked. The listing is a snapshot read when the card renders (Refresh in the modal). `DirectoryView` counts 0 toward the 8 actions per surface.

```json
{"id":"src","component":"DirectoryView","path":"src/Harness","title":"Harness sources","height":280}
```

## 6b3. Subagent tasks (SubagentTasks)

One live row per agent: title, `#id`, and an `X/N` pill (todos complete / all todos of that agent). Pass the `agentId` from `StartAsyncMetaAgentDrone` / `ListMetaAgentDrones` (your direct children only). `0/0` means no todos yet. A running agent shows the roster spinner and status color. Clicking the row opens that agent's session. When the agent has its own sub-agents (workers, explores, reviews) the row gets a "Show N agents" button that expands a live list of them (same row each, clickable); the host fills it in, so there is no prop for it. An unknown id or a stopped agent renders as card text, not an error.

```json
{"id":"t1","component":"SubagentTasks","agentId":3}
```

## 6b4. Tree diagram (TreeDiagram)

Cards linked by lines, drawn by the host. `nodes` is the root array; each node nests its `children`, so a cycle or a missing parent cannot be written. A card shows `title`, up to 6 `tags` as pills (`color` is `red`, `green` or `accent`; omitted = `accent`; no other colors) and optional `text`. `flow` is `vertical` (default, top-down) or `horizontal` (left to right). Several roots lay out as siblings. Caps: 100 nodes, depth 12, 6 tags per card, unique node `id`s (`VALIDATION_FAILED` at the duplicate). Node strings (`id`, `title`, `text`, tag `label`) and the `nodes`/`children`/`tags` arrays are literal only (no `@path`); the component `title` may be bound. Cards are a fixed size: long titles ellipsize and text clamps to 2 lines. `"nodes":[]` renders as the card text "Empty tree.". The whole tree enters once; a wide tree scrolls inside its card (use `horizontal` for wide, shallow trees).

```json
{"id":"arch","component":"TreeDiagram","flow":"vertical","title":"Service map","nodes":[
 {"id":"api","title":"API gateway","text":"Routes all traffic","tags":[{"label":"live","color":"green"}],"children":[
  {"id":"auth","title":"Auth","tags":[{"label":"degraded","color":"red"}]},
  {"id":"orders","title":"Orders","text":"Postgres + queue","tags":[{"label":"new","color":"accent"}],"children":[
   {"id":"billing","title":"Billing"}]}]}]}
```

## 6b5. Session HUD (meta_hud_surface)

One persistent dashboard per session: the reserved `surfaceId` `meta_hud_surface` (underscores: surface ids follow UAX #31, so no hyphens, and `dyson_` is reserved). It shows in a drawer above the chat, never as a bubble, never ages out of the 50-surface window, and opens by itself on each update. The drawer is at most 30% of the screen height and then scrolls, so keep it to about 6-10 rows.

- Put on it: a Row of `Stat` counts, `SubagentTasks` for running drones, a `Table` of plans with `open_plan:` ActionButtons, pending decisions as a short list, `PipelineRun` for CI.
- Allowed: everything in the catalog, on desktop and phones. Buttons are `ActionButton` only (a question-bound `Button` needs `questionId`, which the HUD rejects).
- Media fits: the latest drone screenshots as one `ImageGallery`, a `LocalVideo` card, an `AudioPlayer`, a `Model3D` (inline viewer on desktop, info card on phones). Keep it compact: the drawer scrolls past 30%.
- `QuestionSlot {questionId}` embeds an open question card. The question's chat card stays (the drawer can be collapsed); answering either closes it everywhere. A new slot must name an open question; a slot already in the HUD keeps updating after the answer. A chat layout may embed the same question too.
- `createSurface` on an existing HUD replaces it (no `INTEGRITY_ERROR`), so after compaction or a restart just send a full snapshot. Otherwise update with `updateDataModel` / `updateComponents`. `deleteSurface` clears it.
- `message` is ignored and `questionId` is rejected. A HUD update is not a reply: still post the answer or question in chat.

```json
{"messages":[{"version":"1.0","createSurface":{"surfaceId":"meta_hud_surface","catalogId":"a2ui://dyson/catalogs/v1/catalog.json","components":[
{"id":"root","component":"Column","children":["counts","drones","open_plan"]},
{"id":"counts","component":"Row","children":["running","open"]},
{"id":"running","component":"Stat","label":"Drones","value":{"@path":"/running"}},
{"id":"open","component":"Stat","label":"Open questions","value":{"@path":"/open"}},
{"id":"drones","component":"SubagentTasks","agentId":3},
{"id":"open_plan","component":"ActionButton","label":"Plan 522","func":"open_plan:522"}],
"dataModel":{"running":1,"open":0}}}]}
```

## 6c. Actions (ActionButton)

- `func`: `open_plan:{planId}`, `open_scratch:{id}`, `open_file:{path}` (work-relative), `open_folder:{path}` (work-relative folder; opens it in the OS file manager; a missing path or a file shows an error), `open_url:{url}` (http/https); same keys as PostConversationMessage actions. Max 8 per surface; fine on unbound surfaces.
- PostConversationMessage `actions` only for a plain message with no surface. Never both: a rendered surface hides the turn's inline pills.

Status card example:

```json
{"message":"Build status","messages":[{"version":"1.0","createSurface":{"surfaceId":"build_status","catalogId":"a2ui://dyson/catalogs/v1/catalog.json","components":[
{"id":"root","component":"Card","child":"body"},
{"id":"body","component":"Column","children":["title","drones","links"]},
{"id":"title","component":"Text","text":"Plan 362: build status"},
{"id":"drones","component":"List","children":{"componentId":"drone_row","path":"/drones"}},
{"id":"drone_row","component":"Text","variant":"caption","text":{"@call":"formatString","args":{"value":"${name}: ${state}"}}},
{"id":"links","component":"Row","children":["open_plan","open_spec"]},
{"id":"open_plan","component":"ActionButton","label":"Plan 362","func":"open_plan:362"},
{"id":"open_spec","component":"ActionButton","label":"A2UI spec","func":"open_url:https://a2ui.org/"}],
"dataModel":{"drones":[{"name":"Engine","state":"done"},{"name":"UI","state":"building"}]}}}]}
```

Update it later with `updateDataModel {"surfaceId":"build_status","path":"/drones/1/state","value":"done"}`.

## 7. Errors

An invalid call returns `{"version":"1.0","error":{"code":"VALIDATION_FAILED","surfaceId","path","message"}}`; `path` points into `messages` (e.g. `/messages/0/createSurface/components/3/text`). Fix it and resend with the same `surfaceId`; the last good render stays.

## 7b. On the phone

Surfaces also render natively in the Android app (iOS is todo). Limits: `Model3D` is an info card with a disabled "Open on PC"; no Explorer button; `Tooltip` is a long-press; `rowSpan` is ignored; `Modal` is a bottom sheet; `Carousel` shows at most 2 items. Rule: `rules/rules_a2ui_mobile_parity.md`.

## 8. Security

No HTML, script, styles or automatically fetched URLs: text is plain text, unknown props (`html`, `style`, …) are rejected, cosmetic props (`background`, `radius`, `width`, `color`, …) are accepted and ignored, no `openUrl`. Only `ActionButton` `func` and the link props in section 4c open things.
